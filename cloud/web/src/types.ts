export interface User {
  id: string;
  email: string;
  display_name: string;
  avatar_url: string | null;
  role: 'admin' | 'user';
}

export interface DirectoryUser {
  id: string;
  email: string;
  display_name: string;
  avatar_url: string | null;
}

export interface StorageSummary {
  maxBytes: number;
  usedBytes: number;
  reservedBytes: number;
  percentUsed: number;
  blockPercent: number;
}

export interface MeetingListItem {
  id: string;
  title: string;
  meeting_date: string;
  started_at: string;
  duration_ms: number;
  meeting_type: string;
  is_confidential: number;
  status: string;
  summary_short: string | null;
  audio_delete_after: string | null;
  deleted_at: string | null;
  my_role: 'owner' | 'editor' | 'viewer';
  total_bytes: number;
  audio_count: number;
  local_only?: boolean;
  local_stage?: string;
  local_label?: string;
  local_percent?: number;
  local_error?: string | null;
  has_local_audio?: boolean;
  cloud_audio_uploaded?: boolean;
}

export interface Speaker {
  id: string;
  label_raw: string;
  display_name: string;
  is_me: number;
}

export interface TranscriptSegment {
  id: string;
  seq: number;
  channel: 'mic' | 'system';
  speaker_id: string | null;
  start_ms: number;
  end_ms: number;
  text: string;
  is_uncertain: number;
  is_bookmarked: number;
}

export interface ActionItem {
  id: string;
  title: string;
  assignee_name: string;
  due_date_iso: string | null;
  due_text_raw: string;
  priority: 'high' | 'medium' | 'low';
  dependency: string | null;
  evidence_start_ms: number;
  evidence_end_ms: number;
  evidence_quote: string;
  status: 'open' | 'done' | 'cancelled';
}

export interface EvidenceItem {
  text: string;
  evidence_start_ms: number;
  evidence_end_ms: number;
}

export interface MeetingAnalysis {
  meeting_type: string;
  purpose: string;
  key_conclusions: EvidenceItem[];
  topics: Array<{
    title: string;
    discussion: string[];
    decisions: EvidenceItem[];
    unresolved: string[];
  }>;
  action_items: Array<Omit<ActionItem, 'id' | 'status'>>;
  open_questions: string[];
  risks_and_blockers: string[];
  next_meeting: { date_iso?: string | null; date_text_raw: string };
}

export interface MeetingDetail {
  meeting: MeetingListItem & { analysis: MeetingAnalysis | null; consent_confirmed_at: string | null };
  speakers: Speaker[];
  segments: TranscriptSegment[];
  action_items: ActionItem[];
  assets: Array<{ kind: string; content_type: string; size_bytes: number; sha256: string }>;
  permissions: Array<{ id: string; principal_type: string; principal_id: string; role: string; label: string }>;
}

export interface DictionaryTerm {
  id: string;
  term: string;
  pronunciation_hint: string | null;
  category: string;
}

export interface AdminStorageReport {
  storage: StorageSummary;
  counts: { meetings_total: number; trash_count: number };
  by_user: Array<{ email: string; display_name: string; meeting_count: number; bytes_used: number }>;
}
