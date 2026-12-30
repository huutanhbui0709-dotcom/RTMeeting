import type { MeetingDetail, MeetingListItem } from './types.ts';

const TOKEN_KEY = 'rtm_local_token';
const PORT_KEY = 'rtm_local_port';

let unavailableUntil = 0;

export function captureLocalPairingFromHash(): boolean {
  try {
    const rawHash = window.location.hash;
    if (!rawHash || !rawHash.includes('local_token=')) return false;
    const params = new URLSearchParams(rawHash.slice(1));
    const token = params.get('local_token')?.trim() ?? '';
    const portNum = Number(params.get('local_port') ?? '47821');
    if (/^[a-f0-9]{32,128}$/i.test(token) && portNum >= 47821 && portNum <= 47825) {
      localStorage.setItem(TOKEN_KEY, token);
      localStorage.setItem(PORT_KEY, String(portNum));
      unavailableUntil = 0;
    }
    window.history.replaceState(null, '', window.location.pathname + window.location.search);
    return true;
  } catch {
    return false;
  }
}

function getPairing(): { token: string; port: number } | null {
  try {
    const token = localStorage.getItem(TOKEN_KEY);
    if (!token || !/^[a-f0-9]{32,128}$/i.test(token)) return null;
    const port = Number(localStorage.getItem(PORT_KEY) ?? '47821');
    if (!Number.isInteger(port) || port < 47821 || port > 47825) return null;
    return { token, port };
  } catch {
    return null;
  }
}

export function isLocalPaired(): boolean {
  return getPairing() !== null;
}

export function localAudioUrl(meetingId: string, ch: 'system' | 'mic'): string | null {
  const pair = getPairing();
  if (!pair || Date.now() < unavailableUntil) return null;
  return `http://127.0.0.1:${pair.port}/local/meetings/${encodeURIComponent(meetingId)}/audio?ch=${ch}&lt=${encodeURIComponent(pair.token)}`;
}

async function fetchLocalJson<T>(path: string, method: 'GET' | 'POST' = 'GET', timeoutMs = 900): Promise<T | null> {
  const pair = getPairing();
  if (!pair) return null;
  if (Date.now() < unavailableUntil) return null;

  const ctrl = new AbortController();
  const timer = window.setTimeout(() => ctrl.abort(), timeoutMs);
  try {
    const res = await fetch(`http://127.0.0.1:${pair.port}${path}`, {
      method,
      headers: { 'X-Local-Token': pair.token },
      signal: ctrl.signal,
    });
    if (res.status === 401) {
      // Stale token from previous install; wait until user clicks "Mở web" again
      localStorage.removeItem(TOKEN_KEY);
      return null;
    }
    if (!res.ok) return null;
    unavailableUntil = 0;
    return (await res.json()) as T;
  } catch {
    // Desktop tray app closed or unreachable; back off 20s to avoid spamming console
    unavailableUntil = Date.now() + 20_000;
    return null;
  } finally {
    window.clearTimeout(timer);
  }
}

export async function fetchLocalMeetings(): Promise<MeetingListItem[]> {
  const data = await fetchLocalJson<{ items: MeetingListItem[] }>('/local/meetings');
  return data?.items ?? [];
}

export async function fetchLocalMeetingDetail(meetingId: string): Promise<MeetingDetail | null> {
  return fetchLocalJson<MeetingDetail>(`/local/meetings/${encodeURIComponent(meetingId)}`);
}

export async function retryLocalMeeting(meetingId: string): Promise<boolean> {
  unavailableUntil = 0;
  const res = await fetchLocalJson<{ ok: boolean }>(`/local/meetings/${encodeURIComponent(meetingId)}/retry`, 'POST', 2000);
  return Boolean(res?.ok);
}

export function normalizeViClient(input: string): string {
  return input
    .toLowerCase()
    .replace(/đ/g, 'd')
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .trim();
}
