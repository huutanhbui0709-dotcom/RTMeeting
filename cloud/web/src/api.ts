import type {
  AdminStorageReport,
  DictionaryTerm,
  DirectoryUser,
  MeetingDetail,
  MeetingListItem,
  StorageSummary,
  User,
} from './types.ts';

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, {
    credentials: 'include',
    headers: {
      ...(init?.body ? { 'Content-Type': 'application/json' } : {}),
      ...(init?.headers ?? {}),
    },
    ...init,
  });

  if (!res.ok) {
    const errBody = (await res.json().catch(() => null)) as { error?: string } | null;
    console.error('API request failed:', path, res.status, errBody);
    throw new Error(errBody?.error ?? 'Đã có lỗi xảy ra, vui lòng thử lại.');
  }
  return res.json() as Promise<T>;
}

export const api = {
  me: () =>
    request<{
      authenticated?: boolean;
      user: User | null;
      storage_summary: StorageSummary | null;
      google_oauth_configured?: boolean;
    }>('/api/auth/me'),
  logout: () => request<{ ok: boolean }>('/api/auth/logout', { method: 'POST' }),
  meetings: (q: string, trash: boolean) => {
    const p = new URLSearchParams();
    if (q.trim()) p.set('q', q.trim());
    if (trash) p.set('trash', '1');
    return request<{ items: MeetingListItem[] }>(`/api/meetings?${p.toString()}`);
  },
  meetingDetail: (id: string) => request<MeetingDetail>(`/api/meetings/${id}`),
  renameMeeting: (id: string, title: string) =>
    request<{ ok: boolean; title: string }>(`/api/meetings/${id}`, {
      method: 'PATCH',
      body: JSON.stringify({ title }),
    }),
  audioUrl: async (id: string, ch: 'mic' | 'system') =>
    ({ url: `/api/meetings/${id}/audio?ch=${ch}`, content_type: 'audio/ogg' }),
  patchTranscript: (id: string, body: Record<string, unknown>) =>
    request<{ ok: boolean }>(`/api/meetings/${id}/transcript`, {
      method: 'PATCH',
      body: JSON.stringify(body),
    }),
  patchAction: (meetingId: string, actionId: string, body: Record<string, unknown>) =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}/actions/${actionId}`, {
      method: 'PATCH',
      body: JSON.stringify(body),
    }),
  userDirectory: () => request<{ items: DirectoryUser[] }>('/api/users/directory'),
  share: (meetingId: string, email: string, role: 'viewer' | 'editor') =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}/share`, {
      method: 'POST',
      body: JSON.stringify({ principal_type: 'user', email, role }),
    }),
  revokeShare: (meetingId: string, permId: string) =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}/share/${permId}`, { method: 'DELETE' }),
  analyzeMeeting: (meetingId: string) =>
    request<{ ok: boolean; action_items_count: number }>(`/api/meetings/${meetingId}/analyze`, {
      method: 'POST',
    }),
  purgeAudio: (meetingId: string) =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}/audio`, { method: 'DELETE' }),
  deleteMeeting: (meetingId: string, hard = false) =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}${hard ? '?hard=true' : ''}`, {
      method: 'DELETE',
    }),
  restoreMeeting: (meetingId: string) =>
    request<{ ok: boolean }>(`/api/meetings/${meetingId}/restore`, { method: 'POST' }),
  dictionary: () => request<{ items: DictionaryTerm[] }>('/api/dictionary'),
  addTerm: (term: string, pronunciation_hint?: string) =>
    request<{ id: string }>('/api/dictionary', {
      method: 'POST',
      body: JSON.stringify({ term, pronunciation_hint }),
    }),
  deleteTerm: (id: string) =>
    request<{ ok: boolean }>(`/api/dictionary/${id}`, { method: 'DELETE' }),
  adminStorage: () => request<AdminStorageReport>('/api/admin/storage'),
};

export function formatMs(ms: number): string {
  const totalSec = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  if (h > 0) {
    return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
  }
  return `${String(m).padStart(2, '0')}:${String(s).padStart(2, '0')}`;
}

export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}
