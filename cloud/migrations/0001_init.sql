PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    google_sub TEXT UNIQUE NOT NULL,
    email TEXT UNIQUE NOT NULL,
    display_name TEXT NOT NULL,
    avatar_url TEXT,
    role TEXT NOT NULL DEFAULT 'user' CHECK (role IN ('admin', 'user')),
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS sessions (
    id_hash TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    client_type TEXT NOT NULL CHECK (client_type IN ('web', 'desktop')),
    expires_at TEXT NOT NULL,
    created_at TEXT NOT NULL,
    last_used_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_sessions_user ON sessions(user_id);
CREATE INDEX IF NOT EXISTS idx_sessions_exp ON sessions(expires_at);

CREATE TABLE IF NOT EXISTS oauth_states (
    state_hash TEXT PRIMARY KEY,
    client_type TEXT NOT NULL CHECK (client_type IN ('web', 'desktop')),
    code_verifier TEXT NOT NULL,
    desktop_redirect_uri TEXT,
    desktop_code_challenge TEXT,
    expires_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS desktop_auth_codes (
    code_hash TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    code_challenge TEXT NOT NULL,
    expires_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS groups (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS group_members (
    group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    PRIMARY KEY (group_id, user_id)
);

CREATE TABLE IF NOT EXISTS meetings (
    id TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    meeting_date TEXT NOT NULL,
    started_at TEXT NOT NULL,
    duration_ms INTEGER NOT NULL DEFAULT 0,
    meeting_type TEXT NOT NULL DEFAULT 'general'
        CHECK (meeting_type IN ('general', 'standup', 'project', 'client', 'one_on_one', 'brainstorm')),
    is_confidential INTEGER NOT NULL DEFAULT 0,
    consent_confirmed_at TEXT,
    consent_channel TEXT,
    mic_enabled_any INTEGER NOT NULL DEFAULT 1,
    audio_format TEXT NOT NULL DEFAULT 'ogg_opus',
    audio_retention_days INTEGER DEFAULT 30,
    audio_delete_after TEXT,
    status TEXT NOT NULL DEFAULT 'uploading'
        CHECK (status IN ('uploading', 'processing', 'ready', 'queued_quota', 'failed', 'audio_purged')),
    summary_short TEXT,
    analysis_json TEXT,
    search_text TEXT NOT NULL DEFAULT '',
    deleted_at TEXT,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_meetings_owner_date ON meetings(owner_id, meeting_date DESC);
CREATE INDEX IF NOT EXISTS idx_meetings_deleted ON meetings(deleted_at);
CREATE INDEX IF NOT EXISTS idx_meetings_purge ON meetings(audio_delete_after);

CREATE TABLE IF NOT EXISTS meeting_permissions (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    principal_type TEXT NOT NULL CHECK (principal_type IN ('user', 'group')),
    principal_id TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('editor', 'viewer')),
    created_at TEXT NOT NULL,
    UNIQUE (meeting_id, principal_type, principal_id)
);
CREATE INDEX IF NOT EXISTS idx_perm_principal ON meeting_permissions(principal_type, principal_id);

CREATE TABLE IF NOT EXISTS meeting_assets (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    kind TEXT NOT NULL CHECK (kind IN ('audio_mic', 'audio_system', 'transcript_json', 'analysis_json')),
    r2_key TEXT UNIQUE NOT NULL,
    content_type TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    uploaded_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_assets_meeting ON meeting_assets(meeting_id);

CREATE TABLE IF NOT EXISTS speakers (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    label_raw TEXT NOT NULL,
    display_name TEXT NOT NULL,
    is_me INTEGER NOT NULL DEFAULT 0,
    UNIQUE (meeting_id, label_raw)
);

CREATE TABLE IF NOT EXISTS transcript_segments (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    seq INTEGER NOT NULL,
    channel TEXT NOT NULL CHECK (channel IN ('mic', 'system')),
    speaker_id TEXT REFERENCES speakers(id) ON DELETE SET NULL,
    start_ms INTEGER NOT NULL,
    end_ms INTEGER NOT NULL,
    text TEXT NOT NULL,
    search_text TEXT NOT NULL,
    is_uncertain INTEGER NOT NULL DEFAULT 0,
    is_bookmarked INTEGER NOT NULL DEFAULT 0,
    UNIQUE (meeting_id, seq)
);
CREATE INDEX IF NOT EXISTS idx_seg_meeting_time ON transcript_segments(meeting_id, start_ms);

CREATE TABLE IF NOT EXISTS action_items (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    assignee_name TEXT NOT NULL DEFAULT 'chưa nêu',
    due_date_iso TEXT,
    due_text_raw TEXT NOT NULL DEFAULT 'chưa nêu',
    priority TEXT NOT NULL DEFAULT 'medium' CHECK (priority IN ('high', 'medium', 'low')),
    dependency TEXT,
    evidence_start_ms INTEGER NOT NULL,
    evidence_end_ms INTEGER NOT NULL,
    evidence_quote TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'done', 'cancelled')),
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_actions_meeting ON action_items(meeting_id);
CREATE INDEX IF NOT EXISTS idx_actions_status_due ON action_items(status, due_date_iso);

CREATE TABLE IF NOT EXISTS dictionary_terms (
    id TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    term TEXT NOT NULL,
    pronunciation_hint TEXT,
    category TEXT NOT NULL DEFAULT 'general',
    created_at TEXT NOT NULL,
    UNIQUE (owner_id, term)
);

CREATE TABLE IF NOT EXISTS storage_reservations (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    meeting_id TEXT NOT NULL,
    r2_key TEXT NOT NULL,
    reserved_bytes INTEGER NOT NULL,
    expires_at TEXT NOT NULL,
    committed INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_res_exp ON storage_reservations(expires_at, committed);

CREATE TABLE IF NOT EXISTS quota_usage (
    bucket_key TEXT PRIMARY KEY,
    used_value INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS access_logs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    actor_user_id TEXT REFERENCES users(id) ON DELETE SET NULL,
    meeting_id TEXT,
    action TEXT NOT NULL,
    detail_json TEXT,
    created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_logs_created ON access_logs(created_at);

CREATE VIRTUAL TABLE IF NOT EXISTS meetings_fts USING fts5(
    meeting_id UNINDEXED,
    title_norm,
    body_norm,
    tokenize = 'unicode61 remove_diacritics 2'
);
