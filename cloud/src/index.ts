import { Hono } from 'hono';
import { getCookie, setCookie, deleteCookie } from 'hono/cookie';
import { z } from 'zod';
import type { AppVariables, AuthUser, Env, MeetingRole } from './types.ts';
import {
  randomToken,
  sha256Base64Url,
  sha256Hex,
  timingSafeEqual,
  verifyGoogleIdToken,
} from './lib/crypto.ts';
import { CloudflareR2Storage } from './lib/r2Storage.ts';
import { buildFtsMatchQuery, normalizeViSearch } from './lib/viSearch.ts';
import {
  TranscriptSegmentSchema,
  validateAndEnrichAnalysis,
} from './validators/analysis.ts';

const SESSION_COOKIE = 'rtm_session';
const SESSION_DAYS = 30;
const MAX_UPLOAD_SINGLE_BYTES = 500 * 1024 * 1024; // 500 MB safety guard
const WORKERS_AI_WHISPER_NEURONS_PER_MIN = 46.63;

const app = new Hono<{ Bindings: Env; Variables: AppVariables }>();

function nowIso(): string {
  return new Date().toISOString();
}

function addDaysIso(days: number): string {
  return new Date(Date.now() + days * 86_400_000).toISOString();
}

function todayUtc(): string {
  return new Date().toISOString().slice(0, 10);
}

function extractSessionToken(c: { req: { header: (k: string) => string | undefined } }): string | null {
  const auth = c.req.header('Authorization');
  if (auth?.startsWith('Bearer ')) {
    const token = auth.slice(7).trim();
    if (token.length >= 24) return token;
  }
  return null;
}

async function createSession(
  env: Env,
  userId: string,
  clientType: 'web' | 'desktop'
): Promise<string> {
  const rawToken = randomToken(32);
  const idHash = await sha256Hex(rawToken);
  const now = nowIso();
  const expiresAt = addDaysIso(SESSION_DAYS);
  await env.DB.prepare(
    `INSERT INTO sessions (id_hash, user_id, client_type, expires_at, created_at, last_used_at)
     VALUES (?, ?, ?, ?, ?, ?)`
  )
    .bind(idHash, userId, clientType, expiresAt, now, now)
    .run();
  return rawToken;
}

async function upsertUser(
  env: Env,
  identity: { sub: string; email: string; name: string; picture: string | null }
): Promise<AuthUser> {
  const existing = await env.DB.prepare(
    `SELECT id, email, display_name, avatar_url, role FROM users WHERE google_sub = ?`
  )
    .bind(identity.sub)
    .first<AuthUser>();

  if (existing) {
    return existing;
  }

  const countRow = await env.DB.prepare(`SELECT COUNT(*) AS cnt FROM users`).first<{ cnt: number }>();
  const isAdmin =
    (env.ADMIN_EMAIL && env.ADMIN_EMAIL.toLowerCase() === identity.email.toLowerCase()) ||
    (!env.ADMIN_EMAIL && (countRow?.cnt ?? 0) === 0);

  const id = crypto.randomUUID();
  const role: 'admin' | 'user' = isAdmin ? 'admin' : 'user';
  await env.DB.prepare(
    `INSERT INTO users (id, google_sub, email, display_name, avatar_url, role, created_at)
     VALUES (?, ?, ?, ?, ?, ?, ?)`
  )
    .bind(id, identity.sub, identity.email.toLowerCase(), identity.name, identity.picture, role, nowIso())
    .run();

  return { id, email: identity.email.toLowerCase(), display_name: identity.name, avatar_url: identity.picture, role };
}

async function logAccess(
  env: Env,
  actorUserId: string | null,
  meetingId: string | null,
  action: string,
  detail?: Record<string, unknown>
): Promise<void> {
  await env.DB.prepare(
    `INSERT INTO access_logs (actor_user_id, meeting_id, action, detail_json, created_at)
     VALUES (?, ?, ?, ?, ?)`
  )
    .bind(actorUserId, meetingId, action, detail ? JSON.stringify(detail) : null, nowIso())
    .run();
}

async function getMeetingRole(env: Env, meetingId: string, userId: string): Promise<MeetingRole | null> {
  const meeting = await env.DB.prepare(`SELECT owner_id FROM meetings WHERE id = ?`)
    .bind(meetingId)
    .first<{ owner_id: string }>();
  if (!meeting) return null;
  if (meeting.owner_id === userId) return 'owner';

  const direct = await env.DB.prepare(
    `SELECT role FROM meeting_permissions
     WHERE meeting_id = ? AND principal_type = 'user' AND principal_id = ?`
  )
    .bind(meetingId, userId)
    .first<{ role: 'editor' | 'viewer' }>();

  const groupPerm = await env.DB.prepare(
    `SELECT mp.role FROM meeting_permissions mp
     INNER JOIN group_members gm ON gm.group_id = mp.principal_id
     WHERE mp.meeting_id = ? AND mp.principal_type = 'group' AND gm.user_id = ?`
  )
    .bind(meetingId, userId)
    .all<{ role: 'editor' | 'viewer' }>();

  const roles = [direct?.role, ...groupPerm.results.map((r) => r.role)].filter(Boolean);
  if (roles.includes('editor')) return 'editor';
  if (roles.includes('viewer')) return 'viewer';
  return null;
}

function canEdit(role: MeetingRole | null): boolean {
  return role === 'owner' || role === 'editor';
}

async function getStorageUsage(env: Env): Promise<{
  maxBytes: number;
  usedBytes: number;
  reservedBytes: number;
  percentUsed: number;
  blockPercent: number;
}> {
  const maxBytes = Number(env.R2_MAX_FREE_BYTES || '10000000000');
  const blockPercent = Number(env.R2_BLOCK_PERCENT || '95');
  const now = nowIso();

  const assets = await env.DB.prepare(
    `SELECT COALESCE(SUM(size_bytes), 0) AS total FROM meeting_assets`
  ).first<{ total: number }>();

  const reservations = await env.DB.prepare(
    `SELECT COALESCE(SUM(reserved_bytes), 0) AS total
     FROM storage_reservations
     WHERE committed = 0 AND expires_at > ?`
  )
    .bind(now)
    .first<{ total: number }>();

  const usedBytes = Number(assets?.total ?? 0);
  const reservedBytes = Number(reservations?.total ?? 0);
  const percentUsed = maxBytes > 0 ? ((usedBytes + reservedBytes) / maxBytes) * 100 : 100;

  return { maxBytes, usedBytes, reservedBytes, percentUsed, blockPercent };
}

async function refreshMeetingFts(env: Env, meetingId: string): Promise<void> {
  const meeting = await env.DB.prepare(
    `SELECT title, summary_short, deleted_at FROM meetings WHERE id = ?`
  )
    .bind(meetingId)
    .first<{ title: string; summary_short: string | null; deleted_at: string | null }>();

  await env.DB.prepare(`DELETE FROM meetings_fts WHERE meeting_id = ?`).bind(meetingId).run();
  if (!meeting || meeting.deleted_at) return;

  // Reuse already-normalized transcript_segments.search_text to keep 2-4h meetings (< 2ms Worker CPU)
  const segs = await env.DB.prepare(
    `SELECT search_text FROM transcript_segments WHERE meeting_id = ? ORDER BY seq ASC`
  )
    .bind(meetingId)
    .all<{ search_text: string | null }>();

  const actions = await env.DB.prepare(
    `SELECT title, assignee_name FROM action_items WHERE meeting_id = ?`
  )
    .bind(meetingId)
    .all<{ title: string; assignee_name: string }>();

  const titleNorm = normalizeViSearch(meeting.title);
  const metaNorm = normalizeViSearch(
    [
      meeting.summary_short ?? '',
      ...actions.results.map((a) => `${a.title} ${a.assignee_name}`),
    ].join(' ')
  );
  const segNorm = segs.results
    .map((s) => s.search_text ?? '')
    .filter(Boolean)
    .join(' ');
  const bodyNorm = `${metaNorm} ${segNorm}`.trim().slice(0, 250_000);

  await env.DB.batch([
    env.DB.prepare(`UPDATE meetings SET search_text = ?, updated_at = ? WHERE id = ?`).bind(
      `${titleNorm} ${bodyNorm}`.trim().slice(0, 250_000),
      nowIso(),
      meetingId
    ),
    env.DB.prepare(
      `INSERT INTO meetings_fts (meeting_id, title_norm, body_norm) VALUES (?, ?, ?)`
    ).bind(meetingId, titleNorm, bodyNorm),
  ]);
}

async function checkAndConsumeNeurons(
  env: Env,
  estimatedNeurons: number
): Promise<{ allowed: boolean; used: number; cap: number }> {
  const cap = Number(env.WORKERS_AI_SAFE_NEURONS_PER_DAY || '9500');
  const key = `cf_neurons:${todayUtc()}`;
  const add = Math.max(1, Math.ceil(estimatedNeurons));

  const row = await env.DB.prepare(`SELECT used_value FROM quota_usage WHERE bucket_key = ?`)
    .bind(key)
    .first<{ used_value: number }>();

  const current = row?.used_value ?? 0;
  if (current + add > cap) {
    return { allowed: false, used: current, cap };
  }

  await env.DB.prepare(
    `INSERT INTO quota_usage (bucket_key, used_value, updated_at)
     VALUES (?, ?, ?)
     ON CONFLICT(bucket_key) DO UPDATE SET
       used_value = used_value + excluded.used_value,
       updated_at = excluded.updated_at`
  )
    .bind(key, add, nowIso())
    .run();

  return { allowed: true, used: current + add, cap };
}

function isAllowedDesktopRedirect(uri: string): boolean {
  try {
    const parsed = new URL(uri);
    return parsed.protocol === 'http:' && parsed.hostname === '127.0.0.1' && parsed.pathname === '/callback';
  } catch {
    return false;
  }
}

// Security headers on all API responses
app.use('/api/*', async (c, next) => {
  await next();
  c.header('X-Content-Type-Options', 'nosniff');
  c.header('X-Frame-Options', 'DENY');
  c.header('Referrer-Policy', 'strict-origin-when-cross-origin');
});

app.get('/api/health', (c) =>
  c.json({
    ok: true,
    timestamp: nowIso(),
    google_oauth_configured: Boolean(c.env.GOOGLE_CLIENT_ID && c.env.GOOGLE_CLIENT_SECRET),
    r2_storage_ready: Boolean(c.env.AUDIO_BUCKET),
    r2_presign_configured: Boolean(
      c.env.CF_ACCOUNT_ID && c.env.R2_ACCESS_KEY_ID && c.env.R2_SECRET_ACCESS_KEY
    ),
  })
);

// --- Auth Routes ---

app.get('/api/auth/google/start', async (c) => {
  if (!c.env.GOOGLE_CLIENT_ID || !c.env.GOOGLE_CLIENT_SECRET) {
    return c.json({ error: 'Chưa cấu hình đăng nhập Google trên máy chủ.' }, 503);
  }

  const clientType = c.req.query('client') === 'desktop' ? 'desktop' : 'web';
  const desktopRedirect = c.req.query('redirect_uri') ?? null;
  const desktopChallenge = c.req.query('code_challenge') ?? null;

  if (clientType === 'desktop') {
    if (!desktopRedirect || !isAllowedDesktopRedirect(desktopRedirect) || !desktopChallenge) {
      return c.json({ error: 'Tham số đăng nhập ứng dụng không hợp lệ.' }, 400);
    }
  }

  const state = randomToken(24);
  const codeVerifier = randomToken(32);
  const codeChallenge = await sha256Base64Url(codeVerifier);
  const stateHash = await sha256Hex(state);

  await c.env.DB.prepare(
    `INSERT INTO oauth_states (state_hash, client_type, code_verifier, desktop_redirect_uri, desktop_code_challenge, expires_at)
     VALUES (?, ?, ?, ?, ?, ?)`
  )
    .bind(
      stateHash,
      clientType,
      codeVerifier,
      desktopRedirect,
      desktopChallenge,
      new Date(Date.now() + 10 * 60_000).toISOString()
    )
    .run();

  const callbackUrl = `${c.env.APP_BASE_URL.replace(/\/$/, '')}/api/auth/google/callback`;
  const googleUrl = new URL('https://accounts.google.com/o/oauth2/v2/auth');
  googleUrl.searchParams.set('client_id', c.env.GOOGLE_CLIENT_ID);
  googleUrl.searchParams.set('redirect_uri', callbackUrl);
  googleUrl.searchParams.set('response_type', 'code');
  googleUrl.searchParams.set('scope', 'openid email profile');
  googleUrl.searchParams.set('state', state);
  googleUrl.searchParams.set('code_challenge', codeChallenge);
  googleUrl.searchParams.set('code_challenge_method', 'S256');
  googleUrl.searchParams.set('prompt', 'select_account');

  return c.redirect(googleUrl.toString(), 302);
});

app.get('/api/auth/google/callback', async (c) => {
  const code = c.req.query('code');
  const state = c.req.query('state');
  if (!code || !state || !c.env.GOOGLE_CLIENT_ID || !c.env.GOOGLE_CLIENT_SECRET) {
    return c.json({ error: 'Phiên đăng nhập không hợp lệ.' }, 400);
  }

  const stateHash = await sha256Hex(state);
  const stored = await c.env.DB.prepare(
    `SELECT client_type, code_verifier, desktop_redirect_uri, desktop_code_challenge, expires_at
     FROM oauth_states WHERE state_hash = ?`
  )
    .bind(stateHash)
    .first<{
      client_type: 'web' | 'desktop';
      code_verifier: string;
      desktop_redirect_uri: string | null;
      desktop_code_challenge: string | null;
      expires_at: string;
    }>();

  await c.env.DB.prepare(`DELETE FROM oauth_states WHERE state_hash = ?`).bind(stateHash).run();
  if (!stored || stored.expires_at < nowIso()) {
    return c.json({ error: 'Phiên đăng nhập đã hết hạn, vui lòng thử lại.' }, 400);
  }

  const callbackUrl = `${c.env.APP_BASE_URL.replace(/\/$/, '')}/api/auth/google/callback`;
  const tokenResp = await fetch('https://oauth2.googleapis.com/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({
      client_id: c.env.GOOGLE_CLIENT_ID,
      client_secret: c.env.GOOGLE_CLIENT_SECRET,
      code,
      code_verifier: stored.code_verifier,
      grant_type: 'authorization_code',
      redirect_uri: callbackUrl,
    }),
  });

  if (!tokenResp.ok) {
    console.error('Google token exchange failed:', tokenResp.status);
    return c.json({ error: 'Không thể xác thực tài khoản Google.' }, 401);
  }

  const tokenData = (await tokenResp.json()) as { id_token?: string };
  if (!tokenData.id_token) {
    return c.json({ error: 'Thiếu thông tin xác thực từ Google.' }, 401);
  }

  const identity = await verifyGoogleIdToken(tokenData.id_token, c.env.GOOGLE_CLIENT_ID);
  const user = await upsertUser(c.env, identity);

  if (stored.client_type === 'desktop' && stored.desktop_redirect_uri && stored.desktop_code_challenge) {
    const oneTimeCode = randomToken(32);
    const codeHash = await sha256Hex(oneTimeCode);
    await c.env.DB.prepare(
      `INSERT INTO desktop_auth_codes (code_hash, user_id, code_challenge, expires_at)
       VALUES (?, ?, ?, ?)`
    )
      .bind(codeHash, user.id, stored.desktop_code_challenge, new Date(Date.now() + 2 * 60_000).toISOString())
      .run();

    const redirect = new URL(stored.desktop_redirect_uri);
    redirect.searchParams.set('code', oneTimeCode);
    return c.redirect(redirect.toString(), 302);
  }

  const sessionToken = await createSession(c.env, user.id, 'web');
  const isSecure = c.env.APP_BASE_URL.startsWith('https://');
  setCookie(c, SESSION_COOKIE, sessionToken, {
    httpOnly: true,
    secure: isSecure,
    sameSite: 'Lax',
    path: '/',
    maxAge: SESSION_DAYS * 86_400,
  });

  return c.redirect('/', 302);
});

app.post('/api/auth/desktop/exchange', async (c) => {
  const schema = z.object({ code: z.string().min(16), code_verifier: z.string().min(32) });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Yêu cầu không hợp lệ.' }, 400);

  const codeHash = await sha256Hex(parsed.data.code);
  const row = await c.env.DB.prepare(
    `SELECT user_id, code_challenge, expires_at FROM desktop_auth_codes WHERE code_hash = ?`
  )
    .bind(codeHash)
    .first<{ user_id: string; code_challenge: string; expires_at: string }>();

  await c.env.DB.prepare(`DELETE FROM desktop_auth_codes WHERE code_hash = ?`).bind(codeHash).run();
  if (!row || row.expires_at < nowIso()) {
    return c.json({ error: 'Mã đăng nhập đã hết hạn.' }, 401);
  }

  const challenge = await sha256Base64Url(parsed.data.code_verifier);
  if (!timingSafeEqual(challenge, row.code_challenge)) {
    return c.json({ error: 'Xác thực ứng dụng thất bại.' }, 401);
  }

  const token = await createSession(c.env, row.user_id, 'desktop');
  const user = await c.env.DB.prepare(
    `SELECT id, email, display_name, avatar_url, role FROM users WHERE id = ?`
  )
    .bind(row.user_id)
    .first<AuthUser>();

  return c.json({ access_token: token, expires_in: SESSION_DAYS * 86_400, user });
});

// Local dev-only auth endpoint (disabled unless ALLOW_DEV_AUTH === "true")
app.post('/api/auth/dev-login', async (c) => {
  if (c.env.ALLOW_DEV_AUTH !== 'true') {
    return c.json({ error: 'Not Found' }, 404);
  }
  const schema = z.object({ email: z.string().email(), display_name: z.string().min(1).max(80) });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Invalid input' }, 400);

  const user = await upsertUser(c.env, {
    sub: `dev:${parsed.data.email.toLowerCase()}`,
    email: parsed.data.email.toLowerCase(),
    name: parsed.data.display_name,
    picture: null,
  });
  const token = await createSession(c.env, user.id, 'web');
  setCookie(c, SESSION_COOKIE, token, {
    httpOnly: true,
    secure: c.env.APP_BASE_URL.startsWith('https://'),
    sameSite: 'Lax',
    path: '/',
    maxAge: SESSION_DAYS * 86_400,
  });
  return c.json({ user, access_token: token });
});

// Auth middleware for all protected /api/* routes
app.use('/api/*', async (c, next) => {
  const path = c.req.path;
  if (
    path === '/api/health' ||
    path === '/api/auth/me' ||
    path.startsWith('/api/auth/google/') ||
    path === '/api/auth/desktop/exchange' ||
    path === '/api/auth/web-ticket' && c.req.method === 'GET' ||
    path === '/api/auth/dev-login'
  ) {
    return next();
  }

  const rawToken = extractSessionToken(c) ?? getCookie(c, SESSION_COOKIE) ?? null;
  if (!rawToken) {
    return c.json({ error: 'Bạn cần đăng nhập để tiếp tục.' }, 401);
  }

  const idHash = await sha256Hex(rawToken);
  const row = await c.env.DB.prepare(
    `SELECT u.id, u.email, u.display_name, u.avatar_url, u.role, s.expires_at
     FROM sessions s
     INNER JOIN users u ON u.id = s.user_id
     WHERE s.id_hash = ?`
  )
    .bind(idHash)
    .first<AuthUser & { expires_at: string }>();

  if (!row || row.expires_at < nowIso()) {
    return c.json({ error: 'Phiên đăng nhập đã hết hạn.' }, 401);
  }

  c.set('user', {
    id: row.id,
    email: row.email,
    display_name: row.display_name,
    avatar_url: row.avatar_url,
    role: row.role,
  });
  c.set('sessionHash', idHash);
  return next();
});

// Mint a 2-minute single-use web sign-in ticket from an authenticated desktop Bearer session
app.post('/api/auth/web-ticket', async (c) => {
  const user = c.get('user');
  const ticket = randomToken(32);
  const ticketHash = await sha256Hex(ticket);
  await c.env.DB.prepare(
    `INSERT INTO desktop_auth_codes (code_hash, user_id, code_challenge, expires_at)
     VALUES (?, ?, 'web_ticket', ?)`
  )
    .bind(ticketHash, user.id, new Date(Date.now() + 2 * 60_000).toISOString())
    .run();
  const base = c.env.APP_BASE_URL.replace(/\/$/, '');
  return c.json({ url: `${base}/api/auth/web-ticket?t=${encodeURIComponent(ticket)}` });
});

app.get('/api/auth/web-ticket', async (c) => {
  const ticket = c.req.query('t');
  if (!ticket || ticket.length < 24) {
    return c.json({ error: 'Liên kết đăng nhập không hợp lệ.' }, 400);
  }
  const ticketHash = await sha256Hex(ticket);
  const row = await c.env.DB.prepare(
    `SELECT user_id, code_challenge, expires_at FROM desktop_auth_codes WHERE code_hash = ?`
  )
    .bind(ticketHash)
    .first<{ user_id: string; code_challenge: string; expires_at: string }>();

  await c.env.DB.prepare(`DELETE FROM desktop_auth_codes WHERE code_hash = ?`).bind(ticketHash).run();
  if (!row || row.code_challenge !== 'web_ticket' || row.expires_at < nowIso()) {
    return c.json({ error: 'Liên kết đăng nhập đã hết hạn.' }, 401);
  }

  const webToken = await createSession(c.env, row.user_id, 'web');
  const isSecure = c.env.APP_BASE_URL.startsWith('https://');
  setCookie(c, SESSION_COOKIE, webToken, {
    httpOnly: true,
    secure: isSecure,
    sameSite: 'Lax',
    path: '/',
    maxAge: SESSION_DAYS * 86_400,
  });
  return c.redirect('/', 302);
});

app.get('/api/auth/me', async (c) => {
  const googleOauthConfigured = Boolean(c.env.GOOGLE_CLIENT_ID && c.env.GOOGLE_CLIENT_SECRET);
  const rawToken = extractSessionToken(c) ?? getCookie(c, SESSION_COOKIE) ?? null;
  if (!rawToken) {
    return c.json({
      authenticated: false,
      user: null,
      storage_summary: null,
      google_oauth_configured: googleOauthConfigured,
    });
  }
  const idHash = await sha256Hex(rawToken);
  const row = await c.env.DB.prepare(
    `SELECT u.id, u.email, u.display_name, u.avatar_url, u.role, s.expires_at
     FROM sessions s
     INNER JOIN users u ON u.id = s.user_id
     WHERE s.id_hash = ?`
  )
    .bind(idHash)
    .first<AuthUser & { expires_at: string }>();

  if (!row || row.expires_at < nowIso()) {
    return c.json({
      authenticated: false,
      user: null,
      storage_summary: null,
      google_oauth_configured: googleOauthConfigured,
    });
  }
  const storage = await getStorageUsage(c.env);
  return c.json({
    authenticated: true,
    user: { id: row.id, email: row.email, display_name: row.display_name, avatar_url: row.avatar_url, role: row.role },
    storage_summary: storage,
    google_oauth_configured: googleOauthConfigured,
  });
});

app.post('/api/auth/logout', async (c) => {
  await c.env.DB.prepare(`DELETE FROM sessions WHERE id_hash = ?`).bind(c.get('sessionHash')).run();
  deleteCookie(c, SESSION_COOKIE, { path: '/' });
  return c.json({ ok: true });
});

// --- Meetings ---

app.get('/api/meetings', async (c) => {
  const user = c.get('user');
  const q = c.req.query('q') ?? '';
  const showTrash = c.req.query('trash') === '1';
  const meetingType = c.req.query('type');
  const limit = Math.min(Math.max(Number(c.req.query('limit') ?? 50), 1), 100);

  const ftsQuery = buildFtsMatchQuery(q);
  const params: unknown[] = [user.id, user.id, user.id];

  let sql = `
    SELECT DISTINCT m.id, m.owner_id, m.title, m.meeting_date, m.started_at, m.duration_ms,
      m.meeting_type, m.is_confidential, m.status, m.summary_short, m.audio_format,
      m.audio_delete_after, m.deleted_at, m.created_at, m.updated_at,
      CASE
        WHEN m.owner_id = ? THEN 'owner'
        WHEN mp.role = 'editor' THEN 'editor'
        ELSE 'viewer'
      END AS my_role,
      (SELECT COALESCE(SUM(ma.size_bytes), 0) FROM meeting_assets ma WHERE ma.meeting_id = m.id) AS total_bytes,
      (SELECT COUNT(*) FROM meeting_assets ma WHERE ma.meeting_id = m.id AND ma.kind IN ('audio_mic','audio_system')) AS audio_count
    FROM meetings m
    LEFT JOIN meeting_permissions mp ON mp.meeting_id = m.id
      AND ((mp.principal_type = 'user' AND mp.principal_id = ?)
        OR (mp.principal_type = 'group' AND mp.principal_id IN (SELECT group_id FROM group_members WHERE user_id = ?)))
    WHERE (m.owner_id = ? OR mp.id IS NOT NULL)
  `;
  params.push(user.id);

  if (showTrash) {
    sql += ` AND m.deleted_at IS NOT NULL`;
  } else {
    sql += ` AND m.deleted_at IS NULL`;
  }

  if (meetingType && ['general', 'standup', 'project', 'client', 'one_on_one', 'brainstorm'].includes(meetingType)) {
    sql += ` AND m.meeting_type = ?`;
    params.push(meetingType);
  }

  if (ftsQuery) {
    sql += ` AND m.id IN (SELECT meeting_id FROM meetings_fts WHERE meetings_fts MATCH ?)`;
    params.push(ftsQuery);
  }

  sql += ` ORDER BY m.meeting_date DESC, m.started_at DESC LIMIT ?`;
  params.push(limit);

  const result = await c.env.DB.prepare(sql).bind(...params).all();
  return c.json({ items: result.results });
});

app.post('/api/meetings', async (c) => {
  const user = c.get('user');
  const schema = z.object({
    id: z.string().uuid().optional(),
    title: z.string().min(1).max(200),
    meeting_date: z.string().regex(/^\d{4}-\d{2}-\d{2}$/),
    started_at: z.string().min(10),
    duration_ms: z.number().int().min(0).default(0),
    meeting_type: z
      .enum(['general', 'standup', 'project', 'client', 'one_on_one', 'brainstorm'])
      .default('general'),
    is_confidential: z.boolean().default(false),
    consent_confirmed_at: z.string().nullable().optional(),
    consent_channel: z.string().max(40).nullable().optional(),
    mic_enabled_any: z.boolean().default(true),
    audio_format: z.enum(['ogg_opus', 'm4a_aac']).default('ogg_opus'),
    audio_retention_days: z.number().int().min(1).max(3650).nullable().optional(),
  });

  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Dữ liệu cuộc họp không hợp lệ.' }, 400);

  const d = parsed.data;
  const id = d.id ?? crypto.randomUUID();
  const existing = await c.env.DB.prepare(`SELECT owner_id, status, audio_delete_after FROM meetings WHERE id = ?`)
    .bind(id)
    .first<{ owner_id: string; status: string; audio_delete_after: string | null }>();
  if (existing) {
    if (existing.owner_id !== user.id) {
      return c.json({ error: 'Mã cuộc họp đã tồn tại.' }, 409);
    }
    return c.json({ id, status: existing.status, audio_delete_after: existing.audio_delete_after }, 200);
  }

  const defaultRet = Number(c.env.DEFAULT_AUDIO_RETENTION_DAYS || '30');
  const retentionDays = d.audio_retention_days === undefined ? defaultRet : d.audio_retention_days;
  const audioDeleteAfter = retentionDays ? addDaysIso(retentionDays) : null;
  const now = nowIso();

  await c.env.DB.prepare(
    `INSERT INTO meetings (
      id, owner_id, title, meeting_date, started_at, duration_ms, meeting_type,
      is_confidential, consent_confirmed_at, consent_channel, mic_enabled_any,
      audio_format, audio_retention_days, audio_delete_after, status, search_text,
      created_at, updated_at
    ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'uploading', ?, ?, ?)`
  )
    .bind(
      id,
      user.id,
      d.title,
      d.meeting_date,
      d.started_at,
      d.duration_ms,
      d.meeting_type,
      d.is_confidential ? 1 : 0,
      d.consent_confirmed_at ?? null,
      d.consent_channel ?? null,
      d.mic_enabled_any ? 1 : 0,
      d.audio_format,
      retentionDays,
      audioDeleteAfter,
      normalizeViSearch(d.title),
      now,
      now
    )
    .run();

  await refreshMeetingFts(c.env, id);
  await logAccess(c.env, user.id, id, 'create');
  return c.json({ id, audio_delete_after: audioDeleteAfter }, 201);
});

app.post('/api/meetings/:id/upload-url', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền tải lên cuộc họp này.' }, 403);

  const schema = z.object({
    kind: z.enum(['audio_mic', 'audio_system', 'transcript_json', 'analysis_json']),
    size_bytes: z.number().int().min(1).max(MAX_UPLOAD_SINGLE_BYTES),
    content_type: z.string().min(3).max(80),
    sha256: z.string().regex(/^[0-9a-f]{64}$/i),
    ext: z.enum(['opus', 'm4a', 'json']).default('opus'),
  });

  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Thông tin tệp tải lên không hợp lệ.' }, 400);

  const { kind, size_bytes, content_type, ext } = parsed.data;
  const usage = await getStorageUsage(c.env);
  const projectedPercent = ((usage.usedBytes + usage.reservedBytes + size_bytes) / usage.maxBytes) * 100;

  if (projectedPercent > usage.blockPercent) {
    return c.json(
      {
        error: 'Dung lượng lưu trữ đã đạt ngưỡng an toàn. Vui lòng xóa bớt bản ghi cũ trước khi tải lên.',
        percent_used: Number(usage.percentUsed.toFixed(1)),
      },
      507
    );
  }

  const keyMap: Record<typeof kind, string> = {
    audio_mic: `meetings/${meetingId}/audio/mic.${ext}`,
    audio_system: `meetings/${meetingId}/audio/system.${ext}`,
    transcript_json: `meetings/${meetingId}/transcript.json`,
    analysis_json: `meetings/${meetingId}/analysis.json`,
  };
  const r2Key = keyMap[kind];
  const reservationId = crypto.randomUUID();
  const expiresAt = new Date(Date.now() + 10 * 60_000).toISOString();

  await c.env.DB.prepare(
    `INSERT INTO storage_reservations (id, user_id, meeting_id, r2_key, reserved_bytes, expires_at, committed)
     VALUES (?, ?, ?, ?, ?, ?, 0)`
  )
    .bind(reservationId, user.id, meetingId, r2Key, size_bytes, expiresAt)
    .run();

  const storage = new CloudflareR2Storage(c.env);
  try {
    const signed = await storage.createUploadUrl(r2Key, size_bytes, content_type, 600);
    return c.json({
      reservation_id: reservationId,
      r2_key: r2Key,
      upload: signed,
      warning_level: projectedPercent >= 90 ? 'critical' : projectedPercent >= 70 ? 'warn' : 'ok',
    });
  } catch (err) {
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ?`).bind(reservationId).run();
    console.error('Presign PUT failed:', err);
    return c.json({ error: 'Dịch vụ lưu trữ chưa sẵn sàng.' }, 503);
  }
});

// Paginated D1 segment ingestion (<= 250 segments/call) so 1-3+ hour meetings stay well under
// Cloudflare Workers Free 10 ms CPU and 50 subrequest limits.
app.post('/api/meetings/:id/segments', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền cập nhật cuộc họp này.' }, 403);

  const schema = z.object({
    replace: z.boolean().default(false),
    speakers: z
      .array(
        z.object({
          label_raw: z.string().min(1),
          display_name: z.string().min(1),
          is_me: z.boolean().default(false),
        })
      )
      .nullable()
      .optional(),
    segments: z.array(TranscriptSegmentSchema).max(250),
  });

  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Dữ liệu đoạn ghi chép không hợp lệ.' }, 400);

  if (parsed.data.speakers && parsed.data.speakers.length > 0) {
    const existingRows = await c.env.DB.prepare(
      `SELECT id, label_raw FROM speakers WHERE meeting_id = ?`
    )
      .bind(meetingId)
      .all<{ id: string; label_raw: string }>();
    const existingMap = new Map(existingRows.results.map((r) => [r.label_raw, r.id]));
    const spkBatch = parsed.data.speakers.map((s) =>
      c.env.DB.prepare(
        `INSERT INTO speakers (id, meeting_id, label_raw, display_name, is_me)
         VALUES (?, ?, ?, ?, ?)
         ON CONFLICT(meeting_id, label_raw) DO UPDATE SET
           display_name = excluded.display_name,
           is_me = excluded.is_me`
      ).bind(
        existingMap.get(s.label_raw) ?? crypto.randomUUID(),
        meetingId,
        s.label_raw,
        s.display_name,
        s.is_me ? 1 : 0
      )
    );
    await c.env.DB.batch(spkBatch);
  }

  const allSpeakers = await c.env.DB.prepare(
    `SELECT id, label_raw FROM speakers WHERE meeting_id = ?`
  )
    .bind(meetingId)
    .all<{ id: string; label_raw: string }>();
  const speakerIdByLabel = new Map(allSpeakers.results.map((r) => [r.label_raw, r.id]));

  if (parsed.data.replace) {
    await c.env.DB.prepare(`DELETE FROM transcript_segments WHERE meeting_id = ?`)
      .bind(meetingId)
      .run();
  }

  if (parsed.data.segments.length > 0) {
    const chunkSize = 50;
    for (let i = 0; i < parsed.data.segments.length; i += chunkSize) {
      const slice = parsed.data.segments.slice(i, i + chunkSize);
      await c.env.DB.batch(
        slice.map((seg) =>
          c.env.DB.prepare(
            `INSERT INTO transcript_segments (
              id, meeting_id, seq, channel, speaker_id, start_ms, end_ms,
              text, search_text, is_uncertain, is_bookmarked
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(meeting_id, seq) DO UPDATE SET
              channel = excluded.channel,
              speaker_id = excluded.speaker_id,
              start_ms = excluded.start_ms,
              end_ms = excluded.end_ms,
              text = excluded.text,
              search_text = excluded.search_text,
              is_uncertain = excluded.is_uncertain,
              is_bookmarked = excluded.is_bookmarked`
          ).bind(
            crypto.randomUUID(),
            meetingId,
            seg.seq,
            seg.channel,
            speakerIdByLabel.get(seg.speaker_id) ?? null,
            seg.start_ms,
            seg.end_ms,
            seg.text,
            normalizeViSearch(seg.text),
            seg.is_uncertain ? 1 : 0,
            seg.is_bookmarked ? 1 : 0
          )
        )
      );
    }
  }

  return c.json({ ok: true, inserted: parsed.data.segments.length });
});

app.post('/api/meetings/:id/complete', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền cập nhật cuộc họp này.' }, 403);

  const schema = z.object({
    duration_ms: z.number().int().min(0).optional(),
    assets: z
      .array(
        z.object({
          reservation_id: z.string().uuid(),
          kind: z.enum(['audio_mic', 'audio_system', 'transcript_json', 'analysis_json']),
          r2_key: z.string().min(5),
          content_type: z.string().min(3),
          sha256: z.string().regex(/^[0-9a-f]{64}$/i),
        })
      )
      .min(1),
    speakers: z
      .array(
        z.object({
          label_raw: z.string().min(1),
          display_name: z.string().min(1),
          is_me: z.boolean().default(false),
        })
      )
      .nullable()
      .optional(),
    segments: z.array(TranscriptSegmentSchema).nullable().optional(),
    analysis: z.unknown().nullable().optional(),
  });

  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Dữ liệu hoàn tất không hợp lệ.' }, 400);

  const meeting = await c.env.DB.prepare(
    `SELECT meeting_date, duration_ms FROM meetings WHERE id = ?`
  )
    .bind(meetingId)
    .first<{ meeting_date: string; duration_ms: number }>();
  if (!meeting) return c.json({ error: 'Không tìm thấy cuộc họp.' }, 404);

  const storage = new CloudflareR2Storage(c.env);
  const now = nowIso();
  const assetStatements: D1PreparedStatement[] = [];

  for (const asset of parsed.data.assets) {
    if (!asset.r2_key.startsWith(`meetings/${meetingId}/`)) {
      return c.json({ error: 'Đường dẫn tệp không hợp lệ.' }, 400);
    }
    const res = await c.env.DB.prepare(
      `SELECT reserved_bytes, r2_key, committed FROM storage_reservations
       WHERE id = ? AND meeting_id = ? AND user_id = ?`
    )
      .bind(asset.reservation_id, meetingId, user.id)
      .first<{ reserved_bytes: number; r2_key: string; committed: number }>();

    if (!res || res.r2_key !== asset.r2_key) {
      return c.json({ error: 'Phiếu giữ chỗ tệp không hợp lệ.' }, 400);
    }

    const head = await storage.head(asset.r2_key);
    if (!head || head.size !== res.reserved_bytes) {
      return c.json({ error: 'Tệp tải lên chưa đầy đủ hoặc sai kích thước.' }, 409);
    }

    assetStatements.push(
      c.env.DB.prepare(
        `INSERT INTO meeting_assets (id, meeting_id, kind, r2_key, content_type, size_bytes, sha256, uploaded_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(r2_key) DO UPDATE SET
           size_bytes = excluded.size_bytes,
           sha256 = excluded.sha256,
           uploaded_at = excluded.uploaded_at`
      ).bind(
        crypto.randomUUID(),
        meetingId,
        asset.kind,
        asset.r2_key,
        asset.content_type,
        head.size,
        asset.sha256.toLowerCase(),
        now
      ),
      c.env.DB.prepare(`UPDATE storage_reservations SET committed = 1 WHERE id = ?`).bind(
        asset.reservation_id
      )
    );
  }

  await c.env.DB.batch(assetStatements);

  const speakerIdByLabel = new Map<string, string>();
  if (parsed.data.speakers && parsed.data.speakers.length > 0) {
    const spkBatch: D1PreparedStatement[] = [];
    for (const s of parsed.data.speakers) {
      const existingSpk = await c.env.DB.prepare(
        `SELECT id FROM speakers WHERE meeting_id = ? AND label_raw = ?`
      )
        .bind(meetingId, s.label_raw)
        .first<{ id: string }>();
      const spkId = existingSpk?.id ?? crypto.randomUUID();
      speakerIdByLabel.set(s.label_raw, spkId);
      spkBatch.push(
        c.env.DB.prepare(
          `INSERT INTO speakers (id, meeting_id, label_raw, display_name, is_me)
           VALUES (?, ?, ?, ?, ?)
           ON CONFLICT(meeting_id, label_raw) DO UPDATE SET
             display_name = excluded.display_name,
             is_me = excluded.is_me`
        ).bind(spkId, meetingId, s.label_raw, s.display_name, s.is_me ? 1 : 0)
      );
    }
    await c.env.DB.batch(spkBatch);
  }

  const finalDuration = parsed.data.duration_ms ?? meeting.duration_ms;

  if (parsed.data.segments) {
    await c.env.DB.prepare(`DELETE FROM transcript_segments WHERE meeting_id = ?`).bind(meetingId).run();
    const chunkSize = 50;
    for (let i = 0; i < parsed.data.segments.length; i += chunkSize) {
      const slice = parsed.data.segments.slice(i, i + chunkSize);
      await c.env.DB.batch(
        slice.map((seg) =>
          c.env.DB.prepare(
            `INSERT INTO transcript_segments (
              id, meeting_id, seq, channel, speaker_id, start_ms, end_ms,
              text, search_text, is_uncertain, is_bookmarked
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
          ).bind(
            crypto.randomUUID(),
            meetingId,
            seg.seq,
            seg.channel,
            speakerIdByLabel.get(seg.speaker_id) ?? null,
            seg.start_ms,
            seg.end_ms,
            seg.text,
            normalizeViSearch(seg.text),
            seg.is_uncertain ? 1 : 0,
            seg.is_bookmarked ? 1 : 0
          )
        )
      );
    }
  }

  let validationTelemetry: Record<string, unknown> | null = null;
  let summaryShort: string | null = null;
  let analysisJsonStr: string | null = null;

  if (parsed.data.analysis) {
    let segInput = parsed.data.segments ?? [];
    if (segInput.length === 0) {
      const storedSegs = await c.env.DB.prepare(
        `SELECT seq, channel, speaker_id, start_ms, end_ms, text, is_uncertain, is_bookmarked
         FROM transcript_segments WHERE meeting_id = ? ORDER BY seq ASC`
      )
        .bind(meetingId)
        .all<{
          seq: number;
          channel: 'mic' | 'system';
          speaker_id: string | null;
          start_ms: number;
          end_ms: number;
          text: string;
          is_uncertain: number;
          is_bookmarked: number;
        }>();
      segInput = storedSegs.results.map((s) => ({
        seq: s.seq,
        channel: s.channel,
        speaker_id: s.speaker_id ?? (s.channel === 'mic' ? 'ME' : 'SPK_1'),
        start_ms: s.start_ms,
        end_ms: s.end_ms,
        text: s.text,
        is_uncertain: s.is_uncertain === 1,
        is_bookmarked: s.is_bookmarked === 1,
      }));
    }
    try {
      const report = validateAndEnrichAnalysis(
        parsed.data.analysis,
        segInput,
        finalDuration,
        meeting.meeting_date
      );
      validationTelemetry = {
        droppedConclusions: report.droppedConclusions,
        droppedDecisions: report.droppedDecisions,
        droppedActions: report.droppedActions,
        adjustedDates: report.adjustedDates,
      };
      summaryShort = report.analysis.purpose;
      analysisJsonStr = JSON.stringify(report.analysis);

      await c.env.DB.prepare(`DELETE FROM action_items WHERE meeting_id = ?`).bind(meetingId).run();
      if (report.analysis.action_items.length > 0) {
        await c.env.DB.batch(
          report.analysis.action_items.map((a) =>
            c.env.DB.prepare(
              `INSERT INTO action_items (
                id, meeting_id, title, assignee_name, due_date_iso, due_text_raw,
                priority, dependency, evidence_start_ms, evidence_end_ms,
                evidence_quote, status, created_at
              ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'open', ?)`
            ).bind(
              crypto.randomUUID(),
              meetingId,
              a.title,
              a.assignee_name,
              a.due_date_iso ?? null,
              a.due_text_raw,
              a.priority,
              a.dependency ?? null,
              a.evidence_start_ms,
              a.evidence_end_ms,
              a.evidence_quote,
              now
            )
          )
        );
      }
    } catch (err) {
      // Never fail the whole meeting commit with HTTP 500 due to an LLM schema variation
      console.error('Analysis validation skipped on complete:', err);
      validationTelemetry = { analysis_validation_error: (err as Error).message };
    }
  }

  await c.env.DB.prepare(
    `UPDATE meetings
     SET status = 'ready', duration_ms = ?, summary_short = COALESCE(?, summary_short),
         analysis_json = COALESCE(?, analysis_json), updated_at = ?
     WHERE id = ?`
  )
    .bind(finalDuration, summaryShort, analysisJsonStr, now, meetingId)
    .run();

  await refreshMeetingFts(c.env, meetingId);
  await logAccess(c.env, user.id, meetingId, 'upload', validationTelemetry ?? undefined);
  return c.json({ ok: true, status: 'ready', validation: validationTelemetry });
});

app.get('/api/meetings/:id', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!role) return c.json({ error: 'Không tìm thấy hoặc không có quyền xem cuộc họp.' }, 404);

  const meeting = await c.env.DB.prepare(`SELECT * FROM meetings WHERE id = ?`)
    .bind(meetingId)
    .first<Record<string, unknown>>();
  if (!meeting) return c.json({ error: 'Không tìm thấy cuộc họp.' }, 404);

  const [speakers, segments, actions, assets, perms] = await Promise.all([
    c.env.DB.prepare(`SELECT id, label_raw, display_name, is_me FROM speakers WHERE meeting_id = ?`)
      .bind(meetingId)
      .all(),
    c.env.DB.prepare(
      `SELECT id, seq, channel, speaker_id, start_ms, end_ms, text, is_uncertain, is_bookmarked
       FROM transcript_segments WHERE meeting_id = ? ORDER BY seq ASC`
    )
      .bind(meetingId)
      .all(),
    c.env.DB.prepare(
      `SELECT id, title, assignee_name, due_date_iso, due_text_raw, priority, dependency,
              evidence_start_ms, evidence_end_ms, evidence_quote, status
       FROM action_items WHERE meeting_id = ? ORDER BY evidence_start_ms ASC`
    )
      .bind(meetingId)
      .all(),
    c.env.DB.prepare(
      `SELECT kind, content_type, size_bytes, sha256, uploaded_at
       FROM meeting_assets WHERE meeting_id = ?`
    )
      .bind(meetingId)
      .all(),
    role === 'owner'
      ? c.env.DB.prepare(
          `SELECT mp.id, mp.principal_type, mp.principal_id, mp.role,
                  COALESCE(u.email, g.name) AS label
           FROM meeting_permissions mp
           LEFT JOIN users u ON mp.principal_type = 'user' AND u.id = mp.principal_id
           LEFT JOIN groups g ON mp.principal_type = 'group' AND g.id = mp.principal_id
           WHERE mp.meeting_id = ?`
        )
          .bind(meetingId)
          .all()
      : Promise.resolve({ results: [] }),
  ]);

  await logAccess(c.env, user.id, meetingId, 'view');
  return c.json({
    meeting: {
      ...meeting,
      analysis: meeting.analysis_json ? JSON.parse(String(meeting.analysis_json)) : null,
      my_role: role,
    },
    speakers: speakers.results,
    segments: segments.results,
    action_items: actions.results,
    assets: assets.results,
    permissions: perms.results,
  });
});

// Zero-token direct R2 upload via native Worker binding (no R2_ACCESS_KEY_ID/SECRET needed!)
app.put('/api/meetings/:id/assets/:kind', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const kind = c.req.param('kind');
  if (!['audio_mic', 'audio_system', 'transcript_json', 'analysis_json'].includes(kind)) {
    return c.json({ error: 'Loại tệp không hợp lệ.' }, 400);
  }
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền tải lên cuộc họp này.' }, 403);

  const ext = c.req.query('ext') ?? (kind.endsWith('_json') ? 'json' : 'opus');
  if (!['opus', 'm4a', 'json'].includes(ext)) return c.json({ error: 'Định dạng không hợp lệ.' }, 400);
  const sha256 = (c.req.header('X-Content-SHA256') ?? '').toLowerCase();
  const contentType = c.req.header('Content-Type') ?? (ext === 'json' ? 'application/json' : ext === 'm4a' ? 'audio/mp4' : 'audio/ogg');
  const declaredLen = Number(c.req.header('Content-Length') ?? '0');

  if (declaredLen <= 0 || declaredLen > 100 * 1024 * 1024) {
    return c.json({ error: 'Kích thước tệp vượt giới hạn tải trực tiếp (100 MB).' }, 413);
  }
  const usage = await getStorageUsage(c.env);
  if (((usage.usedBytes + usage.reservedBytes + declaredLen) / usage.maxBytes) * 100 > usage.blockPercent) {
    return c.json({ error: 'Dung lượng lưu trữ đã đạt ngưỡng an toàn 95%.' }, 507);
  }

  const keyMap: Record<string, string> = {
    audio_mic: `meetings/${meetingId}/audio/mic.${ext}`,
    audio_system: `meetings/${meetingId}/audio/system.${ext}`,
    transcript_json: `meetings/${meetingId}/transcript.json`,
    analysis_json: `meetings/${meetingId}/analysis.json`,
  };
  const r2Key = keyMap[kind];
  const resId = crypto.randomUUID();
  await c.env.DB.prepare(
    `INSERT INTO storage_reservations (id, user_id, meeting_id, r2_key, reserved_bytes, expires_at, committed)
     VALUES (?, ?, ?, ?, ?, ?, 0)`
  )
    .bind(resId, user.id, meetingId, r2Key, declaredLen, new Date(Date.now() + 10 * 60_000).toISOString())
    .run();

  const rawBody = c.req.raw.body;
  if (!rawBody) {
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ?`).bind(resId).run();
    return c.json({ error: 'Tệp rỗng.' }, 400);
  }

  const validShaHeader = /^[0-9a-f]{64}$/.test(sha256) ? sha256 : undefined;
  let storedObj: R2Object | null = null;
  try {
    // Zero-copy stream directly into R2 with native SHA-256 verification (0 MB Worker RAM, 0 ms SHA CPU; supports 2-5+ hour meetings)
    storedObj = await c.env.AUDIO_BUCKET.put(r2Key, rawBody, {
      httpMetadata: { contentType },
      sha256: validShaHeader,
      customMetadata: validShaHeader ? { sha256: validShaHeader } : undefined,
    });
  } catch (err) {
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ?`).bind(resId).run();
    const msg = (err as Error).message || '';
    if (msg.toLowerCase().includes('checksum') || msg.toLowerCase().includes('sha256') || msg.toLowerCase().includes('10037')) {
      return c.json({ error: 'Mã kiểm tra tệp không khớp.' }, 409);
    }
    console.error('R2 stream put error:', err);
    return c.json({ error: 'Tải tệp lên lưu trữ thất bại.' }, 502);
  }

  if (!storedObj || storedObj.size <= 0) {
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ?`).bind(resId).run();
    return c.json({ error: 'Tệp rỗng.' }, 400);
  }

  if (storedObj.size !== declaredLen) {
    await c.env.DB.prepare(`UPDATE storage_reservations SET reserved_bytes = ? WHERE id = ?`)
      .bind(storedObj.size, resId)
      .run();
  }

  const finalSha =
    validShaHeader ??
    (storedObj.checksums.sha256
      ? [...new Uint8Array(storedObj.checksums.sha256)].map((b) => b.toString(16).padStart(2, '0')).join('')
      : '');

  // Optional immediate commit (commit=1) so early-uploaded audio is playable on all devices while transcription runs
  const commitNow = c.req.query('commit') === '1';
  if (commitNow) {
    const now = nowIso();
    await c.env.DB.batch([
      c.env.DB.prepare(
        `INSERT INTO meeting_assets (id, meeting_id, kind, r2_key, content_type, size_bytes, sha256, uploaded_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(r2_key) DO UPDATE SET
           size_bytes = excluded.size_bytes,
           sha256 = excluded.sha256,
           uploaded_at = excluded.uploaded_at`
      ).bind(crypto.randomUUID(), meetingId, kind, r2Key, contentType, storedObj.size, finalSha, now),
      c.env.DB.prepare(`UPDATE storage_reservations SET committed = 1 WHERE id = ?`).bind(resId),
    ]);
  }

  return c.json({
    reservation_id: resId,
    r2_key: r2Key,
    content_type: contentType,
    size_bytes: storedObj.size,
    sha256: finalSha,
    committed: commitNow,
  });
});

// Zero-copy R2 Multipart Upload via native AUDIO_BUCKET binding (no R2 S3 API token required).
// Breaks 20-150 MB audio files into resumable 5 MB parts so slow *.workers.dev routes never time out.
app.post('/api/meetings/:id/assets/:kind/multipart/start', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const kind = c.req.param('kind');
  if (!['audio_mic', 'audio_system', 'transcript_json', 'analysis_json'].includes(kind)) {
    return c.json({ error: 'Loại tệp không hợp lệ.' }, 400);
  }
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền tải lên cuộc họp này.' }, 403);

  const schema = z.object({
    total_bytes: z.number().int().min(1).max(150 * 1024 * 1024),
    content_type: z.string().min(3).max(80).optional(),
    ext: z.enum(['opus', 'm4a', 'json']).optional(),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Thông tin tải lên nhiều phần không hợp lệ.' }, 400);

  const ext = parsed.data.ext ?? (kind.endsWith('_json') ? 'json' : 'opus');
  const contentType =
    parsed.data.content_type ??
    (ext === 'json' ? 'application/json' : ext === 'm4a' ? 'audio/mp4' : 'audio/ogg');

  const usage = await getStorageUsage(c.env);
  if (((usage.usedBytes + usage.reservedBytes + parsed.data.total_bytes) / usage.maxBytes) * 100 > usage.blockPercent) {
    return c.json({ error: 'Dung lượng lưu trữ đã đạt ngưỡng an toàn 95%.' }, 507);
  }

  const keyMap: Record<string, string> = {
    audio_mic: `meetings/${meetingId}/audio/mic.${ext}`,
    audio_system: `meetings/${meetingId}/audio/system.${ext}`,
    transcript_json: `meetings/${meetingId}/transcript.json`,
    analysis_json: `meetings/${meetingId}/analysis.json`,
  };
  const r2Key = keyMap[kind];
  const resId = crypto.randomUUID();
  const expiresAt = new Date(Date.now() + 120 * 60_000).toISOString();

  await c.env.DB.prepare(
    `INSERT INTO storage_reservations (id, user_id, meeting_id, r2_key, reserved_bytes, expires_at, committed)
     VALUES (?, ?, ?, ?, ?, ?, 0)`
  )
    .bind(resId, user.id, meetingId, r2Key, parsed.data.total_bytes, expiresAt)
    .run();

  try {
    const mpu = await c.env.AUDIO_BUCKET.createMultipartUpload(r2Key, {
      httpMetadata: { contentType },
    });
    return c.json({
      upload_id: mpu.uploadId,
      reservation_id: resId,
      r2_key: r2Key,
      content_type: contentType,
      part_size_bytes: 5 * 1024 * 1024,
    });
  } catch (err) {
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ?`).bind(resId).run();
    console.error('R2 multipart start failed:', err);
    return c.json({ error: 'Không khởi tạo được phiên tải lên.' }, 502);
  }
});

app.put('/api/meetings/:id/assets/:kind/multipart/:uploadId/part/:partNumber', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const kind = c.req.param('kind');
  const uploadId = c.req.param('uploadId');
  const partNumber = Number(c.req.param('partNumber'));
  const reservationId = c.req.query('reservation_id') ?? '';

  if (!['audio_mic', 'audio_system', 'transcript_json', 'analysis_json'].includes(kind)) {
    return c.json({ error: 'Loại tệp không hợp lệ.' }, 400);
  }
  if (!Number.isInteger(partNumber) || partNumber < 1 || partNumber > 10000 || !uploadId || !reservationId) {
    return c.json({ error: 'Tham số mảnh tải lên không hợp lệ.' }, 400);
  }
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền tải lên cuộc họp này.' }, 403);

  const res = await c.env.DB.prepare(
    `SELECT r2_key FROM storage_reservations WHERE id = ? AND meeting_id = ? AND user_id = ?`
  )
    .bind(reservationId, meetingId, user.id)
    .first<{ r2_key: string }>();
  if (!res) return c.json({ error: 'Phiếu giữ chỗ không hợp lệ hoặc đã hết hạn.' }, 400);

  const rawBody = c.req.raw.body;
  if (!rawBody) return c.json({ error: 'Mảnh tệp rỗng.' }, 400);

  try {
    const mpu = c.env.AUDIO_BUCKET.resumeMultipartUpload(res.r2_key, uploadId);
    const uploaded = await mpu.uploadPart(partNumber, rawBody);
    return c.json({
      part_number: uploaded.partNumber,
      etag: uploaded.etag,
    });
  } catch (err) {
    console.error(`R2 multipart part ${partNumber} failed:`, err);
    return c.json({ error: 'Tải mảnh tệp thất bại.' }, 502);
  }
});

app.post('/api/meetings/:id/assets/:kind/multipart/:uploadId/complete', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const kind = c.req.param('kind');
  const uploadId = c.req.param('uploadId');
  if (!['audio_mic', 'audio_system', 'transcript_json', 'analysis_json'].includes(kind)) {
    return c.json({ error: 'Loại tệp không hợp lệ.' }, 400);
  }
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền hoàn tất tải lên.' }, 403);

  const schema = z.object({
    reservation_id: z.string().uuid(),
    parts: z
      .array(
        z.object({
          part_number: z.number().int().min(1).max(10000),
          etag: z.string().min(1),
        })
      )
      .min(1),
    sha256: z.string().regex(/^[0-9a-f]{64}$/i).optional(),
    content_type: z.string().min(3).max(80).optional(),
    commit: z.boolean().optional(),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Dữ liệu hoàn tất mảnh không hợp lệ.' }, 400);

  const res = await c.env.DB.prepare(
    `SELECT r2_key FROM storage_reservations WHERE id = ? AND meeting_id = ? AND user_id = ?`
  )
    .bind(parsed.data.reservation_id, meetingId, user.id)
    .first<{ r2_key: string }>();
  if (!res) return c.json({ error: 'Phiếu giữ chỗ không hợp lệ.' }, 400);

  const sortedParts = [...parsed.data.parts]
    .sort((a, b) => a.part_number - b.part_number)
    .map((p) => ({ partNumber: p.part_number, etag: p.etag }));

  let obj: R2Object;
  try {
    const mpu = c.env.AUDIO_BUCKET.resumeMultipartUpload(res.r2_key, uploadId);
    obj = await mpu.complete(sortedParts);
  } catch (err) {
    console.error('R2 multipart complete failed:', err);
    return c.json({ error: 'Ghép tệp trên lưu trữ thất bại.' }, 502);
  }

  const contentType = parsed.data.content_type ?? (kind.endsWith('_json') ? 'application/json' : 'audio/ogg');
  const finalSha = (parsed.data.sha256 ?? '').toLowerCase();

  await c.env.DB.prepare(`UPDATE storage_reservations SET reserved_bytes = ? WHERE id = ?`)
    .bind(obj.size, parsed.data.reservation_id)
    .run();

  const commitNow = Boolean(parsed.data.commit);
  if (commitNow) {
    const now = nowIso();
    await c.env.DB.batch([
      c.env.DB.prepare(
        `INSERT INTO meeting_assets (id, meeting_id, kind, r2_key, content_type, size_bytes, sha256, uploaded_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(r2_key) DO UPDATE SET
           size_bytes = excluded.size_bytes,
           sha256 = excluded.sha256,
           uploaded_at = excluded.uploaded_at`
      ).bind(crypto.randomUUID(), meetingId, kind, res.r2_key, contentType, obj.size, finalSha, now),
      c.env.DB.prepare(`UPDATE storage_reservations SET committed = 1 WHERE id = ?`).bind(
        parsed.data.reservation_id
      ),
    ]);
  }

  return c.json({
    reservation_id: parsed.data.reservation_id,
    r2_key: res.r2_key,
    content_type: contentType,
    size_bytes: obj.size,
    sha256: finalSha,
    committed: commitNow,
  });
});

app.delete('/api/meetings/:id/assets/:kind/multipart/:uploadId', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const kind = c.req.param('kind');
  const uploadId = c.req.param('uploadId');
  const reservationId = c.req.query('reservation_id') ?? '';
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền hủy tải lên.' }, 403);

  const res = reservationId
    ? await c.env.DB.prepare(
        `SELECT r2_key FROM storage_reservations WHERE id = ? AND meeting_id = ? AND user_id = ?`
      )
        .bind(reservationId, meetingId, user.id)
        .first<{ r2_key: string }>()
    : null;
  if (res) {
    try {
      await c.env.AUDIO_BUCKET.resumeMultipartUpload(res.r2_key, uploadId).abort();
    } catch {
      /* ignore already-aborted upload */
    }
    await c.env.DB.prepare(`DELETE FROM storage_reservations WHERE id = ? AND committed = 0`)
      .bind(reservationId)
      .run();
  }
  return c.json({ ok: true });
});

// Direct same-origin audio stream with HTTP 206 Range support (no R2 API token needed!)
app.get('/api/meetings/:id/audio', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!role) return c.json({ error: 'Không có quyền truy cập âm thanh này.' }, 403);

  const ch = c.req.query('ch') === 'mic' ? 'audio_mic' : 'audio_system';
  const asset = await c.env.DB.prepare(
    `SELECT r2_key, content_type, size_bytes FROM meeting_assets WHERE meeting_id = ? AND kind = ?`
  )
    .bind(meetingId, ch)
    .first<{ r2_key: string; content_type: string; size_bytes: number }>();
  if (!asset) return c.json({ error: 'Bản ghi âm thanh không còn tồn tại.' }, 404);

  const rangeHeader = c.req.header('Range');
  const obj = await c.env.AUDIO_BUCKET.get(
    asset.r2_key,
    rangeHeader ? { range: c.req.raw.headers } : undefined
  );
  if (!obj) return c.json({ error: 'Không tìm thấy tệp âm thanh.' }, 404);

  await logAccess(c.env, user.id, meetingId, 'stream_audio', { channel: ch });

  const headers = new Headers();
  headers.set('Content-Type', asset.content_type);
  headers.set('Accept-Ranges', 'bytes');
  headers.set('Cache-Control', 'private, no-store');

  if (rangeHeader && obj.range && 'offset' in obj.range) {
    const start = obj.range.offset ?? 0;
    const len = obj.range.length ?? obj.size - start;
    headers.set('Content-Range', `bytes ${start}-${start + len - 1}/${obj.size}`);
    headers.set('Content-Length', String(len));
    return new Response(obj.body, { status: 206, headers });
  }

  headers.set('Content-Length', String(obj.size));
  return new Response(obj.body, { status: 200, headers });
});

app.get('/api/meetings/:id/audio-url', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!role) return c.json({ error: 'Không có quyền truy cập âm thanh này.' }, 403);

  const ch = c.req.query('ch') === 'mic' ? 'audio_mic' : 'audio_system';
  const asset = await c.env.DB.prepare(
    `SELECT r2_key, content_type, size_bytes FROM meeting_assets WHERE meeting_id = ? AND kind = ?`
  )
    .bind(meetingId, ch)
    .first<{ r2_key: string; content_type: string; size_bytes: number }>();

  if (!asset) return c.json({ error: 'Bản ghi âm thanh không còn tồn tại.' }, 404);

  const storage = new CloudflareR2Storage(c.env);
  const signed = await storage.createDownloadUrl(asset.r2_key, 600);
  await logAccess(c.env, user.id, meetingId, 'download_audio', { channel: ch });

  c.header('Cache-Control', 'private, no-store');
  return c.json({ ...signed, content_type: asset.content_type, size_bytes: asset.size_bytes });
});

app.patch('/api/meetings/:id', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền sửa cuộc họp này.' }, 403);

  const schema = z.object({
    title: z
      .string()
      .trim()
      .min(1, 'Tên cuộc họp không được để trống.')
      .max(200, 'Tên cuộc họp tối đa 200 ký tự.'),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) {
    return c.json({ error: parsed.error.issues[0]?.message ?? 'Tên cuộc họp không hợp lệ.' }, 400);
  }

  await c.env.DB.prepare(`UPDATE meetings SET title = ?, updated_at = ? WHERE id = ?`)
    .bind(parsed.data.title, nowIso(), meetingId)
    .run();
  await refreshMeetingFts(c.env, meetingId);
  await logAccess(c.env, user.id, meetingId, 'rename', { title: parsed.data.title });
  return c.json({ ok: true, title: parsed.data.title });
});

app.patch('/api/meetings/:id/transcript', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền chỉnh sửa.' }, 403);

  const schema = z.object({
    title: z.string().min(1).max(200).optional(),
    rename_speakers: z
      .array(z.object({ speaker_id: z.string().uuid(), display_name: z.string().min(1).max(80) }))
      .optional(),
    merge_speakers: z
      .array(z.object({ from_speaker_id: z.string().uuid(), to_speaker_id: z.string().uuid() }))
      .optional(),
    update_segments: z
      .array(
        z.object({
          segment_id: z.string().uuid(),
          text: z.string().min(1).optional(),
          speaker_id: z.string().uuid().optional(),
          is_uncertain: z.boolean().optional(),
          is_bookmarked: z.boolean().optional(),
        })
      )
      .optional(),
    split_segment_to_new_speaker: z
      .object({ segment_id: z.string().uuid(), new_display_name: z.string().min(1).max(80) })
      .optional(),
  });

  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Nội dung chỉnh sửa không hợp lệ.' }, 400);

  const batch: D1PreparedStatement[] = [];
  if (parsed.data.title) {
    batch.push(
      c.env.DB.prepare(`UPDATE meetings SET title = ?, updated_at = ? WHERE id = ?`).bind(
        parsed.data.title,
        nowIso(),
        meetingId
      )
    );
  }
  for (const r of parsed.data.rename_speakers ?? []) {
    batch.push(
      c.env.DB.prepare(
        `UPDATE speakers SET display_name = ? WHERE id = ? AND meeting_id = ?`
      ).bind(r.display_name, r.speaker_id, meetingId)
    );
  }
  for (const m of parsed.data.merge_speakers ?? []) {
    if (m.from_speaker_id !== m.to_speaker_id) {
      batch.push(
        c.env.DB.prepare(
          `UPDATE transcript_segments SET speaker_id = ? WHERE meeting_id = ? AND speaker_id = ?`
        ).bind(m.to_speaker_id, meetingId, m.from_speaker_id),
        c.env.DB.prepare(`DELETE FROM speakers WHERE id = ? AND meeting_id = ?`).bind(
          m.from_speaker_id,
          meetingId
        )
      );
    }
  }
  if (parsed.data.split_segment_to_new_speaker) {
    const newId = crypto.randomUUID();
    const s = parsed.data.split_segment_to_new_speaker;
    batch.push(
      c.env.DB.prepare(
        `INSERT INTO speakers (id, meeting_id, label_raw, display_name, is_me)
         VALUES (?, ?, ?, ?, 0)`
      ).bind(newId, meetingId, `SPK_${newId.slice(0, 6)}`, s.new_display_name),
      c.env.DB.prepare(
        `UPDATE transcript_segments SET speaker_id = ? WHERE id = ? AND meeting_id = ?`
      ).bind(newId, s.segment_id, meetingId)
    );
  }
  for (const seg of parsed.data.update_segments ?? []) {
    if (seg.text !== undefined) {
      batch.push(
        c.env.DB.prepare(
          `UPDATE transcript_segments SET text = ?, search_text = ? WHERE id = ? AND meeting_id = ?`
        ).bind(seg.text, normalizeViSearch(seg.text), seg.segment_id, meetingId)
      );
    }
    if (seg.speaker_id !== undefined) {
      batch.push(
        c.env.DB.prepare(
          `UPDATE transcript_segments SET speaker_id = ? WHERE id = ? AND meeting_id = ?`
        ).bind(seg.speaker_id, seg.segment_id, meetingId)
      );
    }
    if (seg.is_uncertain !== undefined) {
      batch.push(
        c.env.DB.prepare(
          `UPDATE transcript_segments SET is_uncertain = ? WHERE id = ? AND meeting_id = ?`
        ).bind(seg.is_uncertain ? 1 : 0, seg.segment_id, meetingId)
      );
    }
    if (seg.is_bookmarked !== undefined) {
      batch.push(
        c.env.DB.prepare(
          `UPDATE transcript_segments SET is_bookmarked = ? WHERE id = ? AND meeting_id = ?`
        ).bind(seg.is_bookmarked ? 1 : 0, seg.segment_id, meetingId)
      );
    }
  }

  if (batch.length > 0) await c.env.DB.batch(batch);
  await refreshMeetingFts(c.env, meetingId);
  await logAccess(c.env, user.id, meetingId, 'edit');
  return c.json({ ok: true });
});

app.patch('/api/meetings/:id/actions/:actionId', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const actionId = c.req.param('actionId');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền chỉnh sửa.' }, 403);

  const schema = z.object({
    status: z.enum(['open', 'done', 'cancelled']).optional(),
    assignee_name: z.string().min(1).max(80).optional(),
    due_date_iso: z
      .string()
      .regex(/^\d{4}-\d{2}-\d{2}$/)
      .nullable()
      .optional(),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Dữ liệu không hợp lệ.' }, 400);

  const d = parsed.data;
  await c.env.DB.prepare(
    `UPDATE action_items
     SET status = COALESCE(?, status),
         assignee_name = COALESCE(?, assignee_name),
         due_date_iso = CASE WHEN ? THEN ? ELSE due_date_iso END
     WHERE id = ? AND meeting_id = ?`
  )
    .bind(
      d.status ?? null,
      d.assignee_name ?? null,
      d.due_date_iso !== undefined ? 1 : 0,
      d.due_date_iso ?? null,
      actionId,
      meetingId
    )
    .run();

  return c.json({ ok: true });
});

// --- Sharing & Groups ---

app.get('/api/users/directory', async (c) => {
  const user = c.get('user');
  const q = (c.req.query('q') ?? '').trim().toLowerCase();
  const rows = await c.env.DB.prepare(
    `SELECT id, email, display_name, avatar_url
     FROM users
     WHERE id != ?
     ORDER BY LOWER(display_name) ASC, LOWER(email) ASC
     LIMIT 100`
  )
    .bind(user.id)
    .all<{ id: string; email: string; display_name: string; avatar_url: string | null }>();

  const items = q
    ? rows.results.filter(
        (u) =>
          u.email.toLowerCase().includes(q) ||
          normalizeViSearch(u.display_name).includes(normalizeViSearch(q))
      )
    : rows.results;

  return c.json({ items });
});

app.post('/api/meetings/:id/share', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (role !== 'owner') return c.json({ error: 'Chỉ chủ sở hữu mới được chia sẻ.' }, 403);

  const schema = z.object({
    principal_type: z.enum(['user', 'group']),
    email: z.string().email().optional(),
    group_id: z.string().uuid().optional(),
    role: z.enum(['editor', 'viewer']),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Thông tin chia sẻ không hợp lệ.' }, 400);

  let principalId = parsed.data.group_id ?? '';
  if (parsed.data.principal_type === 'user') {
    if (!parsed.data.email) return c.json({ error: 'Thiếu email người nhận.' }, 400);
    const target = await c.env.DB.prepare(`SELECT id FROM users WHERE email = ?`)
      .bind(parsed.data.email.toLowerCase())
      .first<{ id: string }>();
    if (!target) return c.json({ error: 'Người này chưa từng đăng nhập hệ thống.' }, 404);
    principalId = target.id;
  } else {
    const grp = await c.env.DB.prepare(`SELECT id FROM groups WHERE id = ? AND owner_id = ?`)
      .bind(principalId, user.id)
      .first<{ id: string }>();
    if (!grp) return c.json({ error: 'Không tìm thấy nhóm.' }, 404);
  }

  await c.env.DB.prepare(
    `INSERT INTO meeting_permissions (id, meeting_id, principal_type, principal_id, role, created_at)
     VALUES (?, ?, ?, ?, ?, ?)
     ON CONFLICT(meeting_id, principal_type, principal_id) DO UPDATE SET role = excluded.role`
  )
    .bind(crypto.randomUUID(), meetingId, parsed.data.principal_type, principalId, parsed.data.role, nowIso())
    .run();

  await logAccess(c.env, user.id, meetingId, 'share', {
    principal_type: parsed.data.principal_type,
    role: parsed.data.role,
  });
  return c.json({ ok: true });
});

app.delete('/api/meetings/:id/share/:permId', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  if ((await getMeetingRole(c.env, meetingId, user.id)) !== 'owner') {
    return c.json({ error: 'Không có quyền thu hồi chia sẻ.' }, 403);
  }
  await c.env.DB.prepare(`DELETE FROM meeting_permissions WHERE id = ? AND meeting_id = ?`)
    .bind(c.req.param('permId'), meetingId)
    .run();
  return c.json({ ok: true });
});

app.get('/api/groups', async (c) => {
  const user = c.get('user');
  const groups = await c.env.DB.prepare(
    `SELECT id, name, owner_id, created_at FROM groups WHERE owner_id = ? ORDER BY name ASC`
  )
    .bind(user.id)
    .all();
  return c.json({ items: groups.results });
});

app.post('/api/groups', async (c) => {
  const user = c.get('user');
  const schema = z.object({ name: z.string().min(1).max(80) });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Tên nhóm không hợp lệ.' }, 400);
  const id = crypto.randomUUID();
  await c.env.DB.prepare(`INSERT INTO groups (id, name, owner_id, created_at) VALUES (?, ?, ?, ?)`)
    .bind(id, parsed.data.name, user.id, nowIso())
    .run();
  return c.json({ id, name: parsed.data.name }, 201);
});

app.post('/api/groups/:id/members', async (c) => {
  const user = c.get('user');
  const groupId = c.req.param('id');
  const grp = await c.env.DB.prepare(`SELECT id FROM groups WHERE id = ? AND owner_id = ?`)
    .bind(groupId, user.id)
    .first<{ id: string }>();
  if (!grp) return c.json({ error: 'Không tìm thấy nhóm.' }, 404);

  const schema = z.object({ email: z.string().email() });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Email không hợp lệ.' }, 400);
  const member = await c.env.DB.prepare(`SELECT id FROM users WHERE email = ?`)
    .bind(parsed.data.email.toLowerCase())
    .first<{ id: string }>();
  if (!member) return c.json({ error: 'Người này chưa đăng nhập.' }, 404);

  await c.env.DB.prepare(
    `INSERT OR IGNORE INTO group_members (group_id, user_id) VALUES (?, ?)`
  )
    .bind(groupId, member.id)
    .run();
  return c.json({ ok: true });
});

// --- Dictionary ---

app.get('/api/dictionary', async (c) => {
  const res = await c.env.DB.prepare(
    `SELECT id, term, pronunciation_hint, category FROM dictionary_terms WHERE owner_id = ? ORDER BY term ASC`
  )
    .bind(c.get('user').id)
    .all();
  return c.json({ items: res.results });
});

app.post('/api/dictionary', async (c) => {
  const schema = z.object({
    term: z.string().min(1).max(100),
    pronunciation_hint: z.string().max(100).optional(),
    category: z.string().max(40).default('general'),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Từ điển không hợp lệ.' }, 400);
  const id = crypto.randomUUID();
  await c.env.DB.prepare(
    `INSERT INTO dictionary_terms (id, owner_id, term, pronunciation_hint, category, created_at)
     VALUES (?, ?, ?, ?, ?, ?)
     ON CONFLICT(owner_id, term) DO UPDATE SET
       pronunciation_hint = excluded.pronunciation_hint,
       category = excluded.category`
  )
    .bind(id, c.get('user').id, parsed.data.term.trim(), parsed.data.pronunciation_hint ?? null, parsed.data.category, nowIso())
    .run();
  return c.json({ id }, 201);
});

app.delete('/api/dictionary/:id', async (c) => {
  await c.env.DB.prepare(`DELETE FROM dictionary_terms WHERE id = ? AND owner_id = ?`)
    .bind(c.req.param('id'), c.get('user').id)
    .run();
  return c.json({ ok: true });
});

// --- Delete, Restore, Quick Audio Purge ---

app.delete('/api/meetings/:id/audio', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  if ((await getMeetingRole(c.env, meetingId, user.id)) !== 'owner') {
    return c.json({ error: 'Chỉ chủ sở hữu mới được xóa âm thanh.' }, 403);
  }
  const storage = new CloudflareR2Storage(c.env);
  const deletedObjects = await storage.deletePrefix(`meetings/${meetingId}/audio/`);
  await c.env.DB.batch([
    c.env.DB.prepare(
      `DELETE FROM meeting_assets WHERE meeting_id = ? AND kind IN ('audio_mic', 'audio_system')`
    ).bind(meetingId),
    c.env.DB.prepare(
      `UPDATE meetings SET status = 'audio_purged', audio_delete_after = NULL, updated_at = ? WHERE id = ?`
    ).bind(nowIso(), meetingId),
  ]);
  await logAccess(c.env, user.id, meetingId, 'purge_audio', { deleted_objects: deletedObjects });
  return c.json({ ok: true, deleted_objects: deletedObjects });
});

app.delete('/api/meetings/:id', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  if ((await getMeetingRole(c.env, meetingId, user.id)) !== 'owner') {
    return c.json({ error: 'Chỉ chủ sở hữu mới được xóa cuộc họp.' }, 403);
  }
  const hard = c.req.query('hard') === 'true';
  if (hard) {
    const storage = new CloudflareR2Storage(c.env);
    const deletedObjects = await storage.deletePrefix(`meetings/${meetingId}/`);
    await c.env.DB.batch([
      c.env.DB.prepare(`DELETE FROM meetings_fts WHERE meeting_id = ?`).bind(meetingId),
      c.env.DB.prepare(`DELETE FROM storage_reservations WHERE meeting_id = ?`).bind(meetingId),
      c.env.DB.prepare(`DELETE FROM meetings WHERE id = ?`).bind(meetingId),
    ]);
    await logAccess(c.env, user.id, meetingId, 'delete_hard', { deleted_objects: deletedObjects });
    return c.json({ ok: true, hard_deleted: true, deleted_objects: deletedObjects });
  }

  await c.env.DB.prepare(`UPDATE meetings SET deleted_at = ?, updated_at = ? WHERE id = ?`)
    .bind(nowIso(), nowIso(), meetingId)
    .run();
  await refreshMeetingFts(c.env, meetingId);
  await logAccess(c.env, user.id, meetingId, 'delete_soft');
  return c.json({ ok: true, hard_deleted: false });
});

app.post('/api/meetings/:id/restore', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  if ((await getMeetingRole(c.env, meetingId, user.id)) !== 'owner') {
    return c.json({ error: 'Không có quyền khôi phục.' }, 403);
  }
  await c.env.DB.prepare(`UPDATE meetings SET deleted_at = NULL, updated_at = ? WHERE id = ?`)
    .bind(nowIso(), meetingId)
    .run();
  await refreshMeetingFts(c.env, meetingId);
  return c.json({ ok: true });
});

// --- Confidential / Fallback Workers AI Proxy (Zero Retention, Shared 10k Neurons/day) ---

app.post('/api/ai/workers-ai/transcribe', async (c) => {
  const audioSeconds = Number(c.req.header('X-Audio-Seconds') ?? '0');
  const estNeurons = Math.max(10, (Math.max(audioSeconds, 60) / 60) * WORKERS_AI_WHISPER_NEURONS_PER_MIN);
  const quota = await checkAndConsumeNeurons(c.env, estNeurons);
  if (!quota.allowed) {
    return c.json({ error: 'Đã chạm hạn mức xử lý trong ngày.', retry_after_utc: `${todayUtc()}T24:00:00Z` }, 429);
  }

  const audioBytes = new Uint8Array(await c.req.arrayBuffer());
  if (audioBytes.byteLength === 0 || audioBytes.byteLength > 5 * 1024 * 1024) {
    return c.json({ error: 'Kích thước đoạn âm thanh vượt ngưỡng 5 MB cho mỗi lượt xử lý.' }, 400);
  }

  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < audioBytes.length; i += chunk) {
    binary += String.fromCharCode(...audioBytes.subarray(i, i + chunk));
  }
  const base64Audio = btoa(binary);
  const result = await c.env.AI.run('@cf/openai/whisper-large-v3-turbo', {
    audio: base64Audio,
    vad_filter: true,
  });
  return c.json({ result, quota_used: quota.used, quota_cap: quota.cap });
});

function extractWorkersAiText(result: unknown): string {
  if (!result || typeof result !== 'object') return '';
  const r = result as Record<string, unknown>;
  if (Array.isArray(r.choices) && r.choices.length > 0) {
    const first = r.choices[0] as { message?: { content?: unknown } };
    if (typeof first?.message?.content === 'string') return first.message.content.trim();
  }
  if (typeof r.response === 'string') return r.response.trim();
  if (typeof r.text === 'string') return r.text.trim();
  if (Array.isArray(r.output)) {
    let acc = '';
    for (const item of r.output) {
      const content = (item as { content?: unknown })?.content;
      if (Array.isArray(content)) {
        for (const c of content) {
          const txt = (c as { text?: unknown })?.text;
          if (typeof txt === 'string') acc += txt;
        }
      }
    }
    if (acc.trim()) return acc.trim();
  }
  return '';
}

function stripJsonFences(raw: string): string {
  let text = raw.trim();
  text = text.replace(/<think>[\s\S]*?<\/think>/gi, '').trim();
  if (text.startsWith('```')) {
    const nl = text.indexOf('\n');
    if (nl > 0) text = text.slice(nl + 1);
    if (text.endsWith('```')) text = text.slice(0, -3);
  }
  const firstBrace = text.indexOf('{');
  const lastBrace = text.lastIndexOf('}');
  if (firstBrace >= 0 && lastBrace > firstBrace) {
    text = text.slice(firstBrace, lastBrace + 1);
  }
  return text.trim();
}

async function runWorkersAiChat(
  env: Env,
  messages: Array<{ role: 'system' | 'user' | 'assistant'; content: string }>,
  maxTokens: number
): Promise<{ model: string; text: string; raw: unknown; quotaUsed: number; quotaCap: number }> {
  // Verified live: @cf/qwen/qwen3-30b-a3b-fp8 returns HTTP 500 on this Workers AI environment;
  // @cf/openai/gpt-oss-120b returns HTTP 200 with OpenAI chat.completion format at low Neuron cost.
  const model = '@cf/openai/gpt-oss-120b';
  const estTokensIn = messages.reduce((s, m) => s + Math.ceil(m.content.length / 3), 0);
  const estNeurons = (estTokensIn / 1e6) * 31818 + (maxTokens / 1e6) * 68182;

  const quota = await checkAndConsumeNeurons(env, estNeurons);
  if (!quota.allowed) {
    throw new Error('QUOTA_EXCEEDED');
  }

  const raw = await env.AI.run(model as Parameters<Ai['run']>[0], {
    messages,
    max_tokens: maxTokens,
  });
  const text = extractWorkersAiText(raw);
  return { model, text, raw, quotaUsed: quota.used, quotaCap: quota.cap };
}

app.post('/api/ai/workers-ai/chat', async (c) => {
  const schema = z.object({
    stage: z.enum(['extract', 'synthesize', 'verify']),
    messages: z
      .array(z.object({ role: z.enum(['system', 'user', 'assistant']), content: z.string() }))
      .min(1),
    max_tokens: z.number().int().min(64).max(4096).default(1500),
  });
  const parsed = schema.safeParse(await c.req.json().catch(() => null));
  if (!parsed.success) return c.json({ error: 'Yêu cầu phân tích không hợp lệ.' }, 400);

  try {
    const out = await runWorkersAiChat(c.env, parsed.data.messages, parsed.data.max_tokens);
    return c.json({
      model: out.model,
      text: out.text,
      result: out.raw,
      quota_used: out.quotaUsed,
      quota_cap: out.quotaCap,
    });
  } catch (err) {
    if ((err as Error).message === 'QUOTA_EXCEEDED') {
      return c.json({ error: 'Đã chạm hạn mức xử lý trong ngày.', retry_after_utc: `${todayUtc()}T24:00:00Z` }, 429);
    }
    console.error('Workers AI chat error:', err);
    return c.json({ error: 'Không thể xử lý yêu cầu lúc này.' }, 502);
  }
});

// One-click analyze / re-analyze directly from the web UI for any saved meeting
app.post('/api/meetings/:id/analyze', async (c) => {
  const user = c.get('user');
  const meetingId = c.req.param('id');
  const role = await getMeetingRole(c.env, meetingId, user.id);
  if (!canEdit(role)) return c.json({ error: 'Không có quyền phân tích cuộc họp này.' }, 403);

  const meeting = await c.env.DB.prepare(
    `SELECT id, owner_id, title, meeting_date, duration_ms, meeting_type FROM meetings WHERE id = ?`
  )
    .bind(meetingId)
    .first<{ id: string; owner_id: string; title: string; meeting_date: string; duration_ms: number; meeting_type: string }>();
  if (!meeting) return c.json({ error: 'Không tìm thấy cuộc họp.' }, 404);

  const [speakersRes, segsRes, dictRes] = await Promise.all([
    c.env.DB.prepare(`SELECT id, display_name FROM speakers WHERE meeting_id = ?`).bind(meetingId).all<{ id: string; display_name: string }>(),
    c.env.DB.prepare(
      `SELECT seq, channel, speaker_id, start_ms, end_ms, text, is_uncertain, is_bookmarked
       FROM transcript_segments WHERE meeting_id = ? ORDER BY seq ASC`
    )
      .bind(meetingId)
      .all<{
        seq: number;
        channel: 'mic' | 'system';
        speaker_id: string | null;
        start_ms: number;
        end_ms: number;
        text: string;
        is_uncertain: number;
        is_bookmarked: number;
      }>(),
    c.env.DB.prepare(
      `SELECT term, pronunciation_hint FROM dictionary_terms WHERE owner_id = ? ORDER BY term ASC LIMIT 120`
    )
      .bind(meeting.owner_id)
      .all<{ term: string; pronunciation_hint: string | null }>(),
  ]);

  if (segsRes.results.length === 0) {
    return c.json({ error: 'Cuộc họp chưa có nội dung lời nói để phân tích.' }, 400);
  }

  const spkMap = new Map(speakersRes.results.map((s) => [s.id, s.display_name]));
  const transcriptLines = segsRes.results
    .map((s) => {
      const who = (s.speaker_id && spkMap.get(s.speaker_id)) || (s.channel === 'mic' ? 'Tôi' : 'Người nói');
      return `[S${s.seq} ${s.start_ms}ms-${s.end_ms}ms] ${who}: ${s.text}`;
    })
    .join('\n');

  const vocabNote =
    dictRes.results.length > 0
      ? `\nTừ điển tên riêng/thuật ngữ cần giữ đúng chính tả: ${dictRes.results
          .map((d) => (d.pronunciation_hint ? `${d.term} (${d.pronunciation_hint})` : d.term))
          .join(', ')}.`
      : '';

  const draftPrompt = `Bạn là trợ lý phân tích cuộc họp tiếng Việt. Hãy phân tích đoạn ghi chép cuộc họp ngày ${meeting.meeting_date} (loại: ${meeting.meeting_type}) và trả về ĐÚNG 1 đối tượng JSON hợp lệ (không thêm markdown, không giải thích ngoài JSON).${vocabNote}
Lưu ý: văn bản nguồn có thể viết IN HOA và thiếu dấu câu; hãy viết lại kết quả phân tích bằng tiếng Việt chuẩn (viết hoa đầu câu và tên riêng).
Quy tắc bắt buộc chống chung chung:
- Mỗi ý phải cụ thể: ai, việc gì, con số, ngày, lý do (nếu có).
- Mọi kết luận, quyết định và công việc BẮT BUỘC có "source_segs": [số thứ tự từ S1, S2...] và mốc evidence_start_ms / evidence_end_ms đúng theo nguồn.
- Không ai nhận hoặc không nói hạn thì ghi "chưa nêu", không đoán. Giữ nguyên văn cụm ngày tương đối (vd "thứ Sáu tuần sau").

Schema JSON:
{
  "schema_version": 2,
  "meeting_type": "${meeting.meeting_type}",
  "purpose": "chuỗi ngắn gọn mục đích cuộc họp",
  "key_conclusions": [{"text": "...", "source_segs": [1], "evidence_start_ms": 0, "evidence_end_ms": 0}],
  "topics": [{"title": "...", "discussion": ["..."], "decisions": [{"text": "...", "source_segs": [1], "evidence_start_ms": 0, "evidence_end_ms": 0}], "unresolved": ["..."]}],
  "action_items": [{"title": "...", "assignee_name": "chưa nêu", "due_date_iso": null, "due_text_raw": "chưa nêu", "priority": "medium", "dependency": null, "source_segs": [1], "evidence_start_ms": 0, "evidence_end_ms": 0, "evidence_quote": "..."}],
  "open_questions": ["..."],
  "risks_and_blockers": ["..."],
  "next_meeting": {"date_iso": null, "date_text_raw": "chưa nêu"}
}

Ghi chép cuộc họp:
${transcriptLines}`;

  try {
    const draftOut = await runWorkersAiChat(
      c.env,
      [{ role: 'user', content: draftPrompt }],
      1800
    );
    if (!draftOut.text) {
      return c.json({ error: 'Chưa nhận được kết quả phân tích, vui lòng thử lại.' }, 502);
    }

    let finalRawJson = draftOut.text;
    // Pass 2: Independent verification pass against transcript & glossary (best-effort fallback to pass 1)
    try {
      const verifyPrompt = `Đối chiếu bản JSON nháp sau với ghi chép cuộc họp gốc.${vocabNote}
Xóa mọi ý chung chung không có tên/con số/việc cụ thể, xóa mục không có bằng chứng trong ghi chép, kiểm tra lại "source_segs" đúng đoạn [S...], sửa chính tả tên riêng theo từ điển, không tự bịa người nhận hoặc hạn (ghi "chưa nêu").
Chỉ trả về ĐÚNG 1 JSON hợp lệ theo schema cũ.

JSON nháp:
${stripJsonFences(draftOut.text)}

Ghi chép gốc:
${transcriptLines}`;
      const verifiedOut = await runWorkersAiChat(
        c.env,
        [{ role: 'user', content: verifyPrompt }],
        1800
      );
      if (verifiedOut.text) {
        JSON.parse(stripJsonFences(verifiedOut.text));
        finalRawJson = verifiedOut.text;
      }
    } catch {
      // Keep validated pass-1 draft if pass 2 fails or hits quota
    }

    const parsedJson = JSON.parse(stripJsonFences(finalRawJson));
    const segInput = segsRes.results.map((s) => ({
      seq: s.seq,
      channel: s.channel,
      speaker_id: s.speaker_id ?? (s.channel === 'mic' ? 'ME' : 'SPK_1'),
      start_ms: s.start_ms,
      end_ms: s.end_ms,
      text: s.text,
      is_uncertain: s.is_uncertain === 1,
      is_bookmarked: s.is_bookmarked === 1,
    }));

    const report = validateAndEnrichAnalysis(
      parsedJson,
      segInput,
      meeting.duration_ms,
      meeting.meeting_date
    );
    const analysisStr = JSON.stringify(report.analysis);
    const now = nowIso();

    await c.env.DB.prepare(`DELETE FROM action_items WHERE meeting_id = ?`).bind(meetingId).run();
    const stmts: D1PreparedStatement[] = [
      c.env.DB.prepare(
        `UPDATE meetings SET summary_short = ?, analysis_json = ?, updated_at = ? WHERE id = ?`
      ).bind(report.analysis.purpose, analysisStr, now, meetingId),
    ];
    for (const a of report.analysis.action_items) {
      stmts.push(
        c.env.DB.prepare(
          `INSERT INTO action_items (
            id, meeting_id, title, assignee_name, due_date_iso, due_text_raw,
            priority, dependency, evidence_start_ms, evidence_end_ms,
            evidence_quote, status, created_at
          ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 'open', ?)`
        ).bind(
          crypto.randomUUID(),
          meetingId,
          a.title,
          a.assignee_name,
          a.due_date_iso ?? null,
          a.due_text_raw,
          a.priority,
          a.dependency ?? null,
          a.evidence_start_ms,
          a.evidence_end_ms,
          a.evidence_quote,
          now
        )
      );
    }
    await c.env.DB.batch(stmts);
    await refreshMeetingFts(c.env, meetingId);
    await logAccess(c.env, user.id, meetingId, 'analyze', {
      dropped_actions: report.droppedActions,
      dropped_conclusions: report.droppedConclusions,
      adjusted_dates: report.adjustedDates,
    });

    return c.json({ ok: true, analysis: report.analysis, action_items_count: report.analysis.action_items.length });
  } catch (err) {
    if ((err as Error).message === 'QUOTA_EXCEEDED') {
      return c.json({ error: 'Đã chạm hạn mức xử lý trong ngày.' }, 429);
    }
    console.error('Analyze meeting error:', err);
    return c.json({ error: 'Phân tích chưa thành công, vui lòng thử lại.' }, 502);
  }
});

// --- Admin Storage Metadata Only (NO private meeting contents!) ---

app.get('/api/admin/storage', async (c) => {
  const user = c.get('user');
  if (user.role !== 'admin') return c.json({ error: 'Không có quyền truy cập.' }, 403);

  const [storage, byUser, aiToday, counts] = await Promise.all([
    getStorageUsage(c.env),
    c.env.DB.prepare(
      `SELECT u.email, u.display_name,
              COUNT(DISTINCT m.id) AS meeting_count,
              COALESCE(SUM(ma.size_bytes), 0) AS bytes_used
       FROM users u
       LEFT JOIN meetings m ON m.owner_id = u.id
       LEFT JOIN meeting_assets ma ON ma.meeting_id = m.id
       GROUP BY u.id
       ORDER BY bytes_used DESC`
    ).all(),
    c.env.DB.prepare(`SELECT used_value FROM quota_usage WHERE bucket_key = ?`)
      .bind(`cf_neurons:${todayUtc()}`)
      .first<{ used_value: number }>(),
    c.env.DB.prepare(
      `SELECT COUNT(*) AS meetings_total,
              SUM(CASE WHEN deleted_at IS NOT NULL THEN 1 ELSE 0 END) AS trash_count
       FROM meetings`
    ).first<{ meetings_total: number; trash_count: number }>(),
  ]);

  return c.json({
    storage,
    workers_ai_neurons_today: aiToday?.used_value ?? 0,
    workers_ai_safe_cap: Number(c.env.WORKERS_AI_SAFE_NEURONS_PER_DAY || '9500'),
    counts,
    by_user: byUser.results,
  });
});

// Fall back to static SPA assets for non-API requests
app.all('*', (c) => c.env.ASSETS.fetch(c.req.raw));

async function runDailyCleanup(env: Env): Promise<void> {
  const now = nowIso();
  const storage = new CloudflareR2Storage(env);

  await env.DB.batch([
    env.DB.prepare(`DELETE FROM sessions WHERE expires_at < ?`).bind(now),
    env.DB.prepare(`DELETE FROM oauth_states WHERE expires_at < ?`).bind(now),
    env.DB.prepare(`DELETE FROM desktop_auth_codes WHERE expires_at < ?`).bind(now),
    env.DB.prepare(`DELETE FROM storage_reservations WHERE expires_at < ? AND committed = 0`).bind(now),
    env.DB.prepare(`DELETE FROM access_logs WHERE created_at < ?`).bind(
      new Date(Date.now() - Number(env.ACCESS_LOG_RETENTION_DAYS || '90') * 86_400_000).toISOString()
    ),
  ]);

  // Auto-purge audio past retention date (keeps transcript & analysis)
  const purgeCandidates = await env.DB.prepare(
    `SELECT id FROM meetings WHERE audio_delete_after IS NOT NULL AND audio_delete_after < ? AND deleted_at IS NULL`
  )
    .bind(now)
    .all<{ id: string }>();

  for (const row of purgeCandidates.results) {
    await storage.deletePrefix(`meetings/${row.id}/audio/`);
    await env.DB.batch([
      env.DB.prepare(
        `DELETE FROM meeting_assets WHERE meeting_id = ? AND kind IN ('audio_mic', 'audio_system')`
      ).bind(row.id),
      env.DB.prepare(
        `UPDATE meetings SET status = 'audio_purged', audio_delete_after = NULL, updated_at = ? WHERE id = ?`
      ).bind(now, row.id),
    ]);
  }

  // Hard-delete meetings sitting in Trash > TRASH_RETENTION_DAYS
  const trashCutoff = new Date(
    Date.now() - Number(env.TRASH_RETENTION_DAYS || '30') * 86_400_000
  ).toISOString();
  const trashRows = await env.DB.prepare(
    `SELECT id FROM meetings WHERE deleted_at IS NOT NULL AND deleted_at < ?`
  )
    .bind(trashCutoff)
    .all<{ id: string }>();

  for (const row of trashRows.results) {
    await storage.deletePrefix(`meetings/${row.id}/`);
    await env.DB.batch([
      env.DB.prepare(`DELETE FROM meetings_fts WHERE meeting_id = ?`).bind(row.id),
      env.DB.prepare(`DELETE FROM meetings WHERE id = ?`).bind(row.id),
    ]);
  }
}

export default {
  fetch: app.fetch,
  scheduled(_event: ScheduledController, env: Env, ctx: ExecutionContext) {
    ctx.waitUntil(runDailyCleanup(env));
  },
};
