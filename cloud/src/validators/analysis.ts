import { z } from 'zod';
import { extractVietnameseKeywords, normalizeViSearch } from '../lib/viSearch.ts';

export const TranscriptWordSchema = z.object({
  w: z.string(),
  start_ms: z.number().int().min(0),
  end_ms: z.number().int().min(0),
  confidence: z.number().min(0).max(1).nullable().optional(),
});

export const TranscriptSegmentSchema = z.object({
  seq: z.number().int().min(1),
  channel: z.enum(['mic', 'system']),
  speaker_id: z.string().min(1),
  start_ms: z.number().int().min(0),
  end_ms: z.number().int().min(0),
  text: z.string().min(1),
  confidence: z.number().min(0).max(1).nullable().optional(),
  is_uncertain: z.boolean().default(false),
  is_bookmarked: z.boolean().default(false),
  engine_agreement: z.number().min(0).max(1).optional(),
  words: z.array(TranscriptWordSchema).optional(),
});

export const EvidenceItemSchema = z.object({
  text: z.string().min(1),
  source_segs: z.array(z.coerce.number().int().min(1)).optional().catch(undefined),
  evidence_start_ms: z.coerce.number().transform((n) => Math.max(0, Math.round(n))).catch(0),
  evidence_end_ms: z.coerce.number().transform((n) => Math.max(0, Math.round(n))).catch(0),
});

function normalizePriority(val: unknown): 'high' | 'medium' | 'low' {
  const s = typeof val === 'string' ? val.trim().toLowerCase() : '';
  if (s === 'high' || s === 'cao' || s === 'urgent' || s === 'p0' || s === 'p1') return 'high';
  if (s === 'low' || s === 'thấp' || s === 'thap' || s === 'p3') return 'low';
  return 'medium';
}

export const ActionItemSchema = z.object({
  title: z.string().min(1),
  assignee_name: z.string().catch('chưa nêu').default('chưa nêu'),
  due_date_iso: z
    .string()
    .regex(/^\d{4}-\d{2}-\d{2}$/)
    .nullable()
    .optional()
    .catch(null),
  due_text_raw: z.string().catch('chưa nêu').default('chưa nêu'),
  priority: z.unknown().transform(normalizePriority).default('medium'),
  dependency: z.string().nullable().optional().catch(null),
  source_segs: z.array(z.coerce.number().int().min(1)).optional().catch(undefined),
  evidence_start_ms: z.coerce.number().transform((n) => Math.max(0, Math.round(n))).catch(0),
  evidence_end_ms: z.coerce.number().transform((n) => Math.max(0, Math.round(n))).catch(0),
  evidence_quote: z.string().catch('').default(''),
});

export const MeetingAnalysisSchema = z.object({
  schema_version: z.unknown().transform(() => 2 as const).default(2),
  meeting_type: z
    .enum(['general', 'standup', 'project', 'client', 'one_on_one', 'brainstorm'])
    .catch('general')
    .default('general'),
  purpose: z.string().min(1).catch('chưa nêu'),
  key_conclusions: z.array(EvidenceItemSchema).max(10).transform((a) => a.slice(0, 5)).catch([]).default([]),
  topics: z
    .array(
      z.object({
        title: z.string().min(1),
        discussion: z.array(z.string()).catch([]).default([]),
        decisions: z.array(EvidenceItemSchema).catch([]).default([]),
        unresolved: z.array(z.string()).catch([]).default([]),
      })
    )
    .catch([])
    .default([]),
  action_items: z.array(ActionItemSchema).catch([]).default([]),
  open_questions: z.array(z.string()).catch([]).default([]),
  risks_and_blockers: z.array(z.string()).catch([]).default([]),
  next_meeting: z
    .object({
      date_iso: z
        .string()
        .regex(/^\d{4}-\d{2}-\d{2}$/)
        .nullable()
        .optional()
        .catch(null),
      date_text_raw: z.string().catch('chưa nêu').default('chưa nêu'),
    })
    .catch({ date_iso: null, date_text_raw: 'chưa nêu' })
    .default({ date_iso: null, date_text_raw: 'chưa nêu' }),
});

export type MeetingAnalysis = z.infer<typeof MeetingAnalysisSchema>;
export type TranscriptSegmentInput = z.infer<typeof TranscriptSegmentSchema>;

function parseIsoDateUtc(dateStr: string): Date | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
  if (!m) return null;
  const year = Number(m[1]);
  const month = Number(m[2]);
  const day = Number(m[3]);
  const dt = new Date(Date.UTC(year, month - 1, day));
  if (dt.getUTCFullYear() !== year || dt.getUTCMonth() !== month - 1 || dt.getUTCDate() !== day) {
    return null;
  }
  return dt;
}

function formatIsoDateUtc(dt: Date): string {
  const y = dt.getUTCFullYear();
  const m = String(dt.getUTCMonth() + 1).padStart(2, '0');
  const d = String(dt.getUTCDate()).padStart(2, '0');
  return `${y}-${m}-${d}`;
}

function addDaysUtc(dt: Date, days: number): Date {
  const copy = new Date(dt.getTime());
  copy.setUTCDate(copy.getUTCDate() + days);
  return copy;
}

// Convert JS getUTCDay() (0=Sun..6=Sat) to ISO weekday (1=Mon..7=Sun)
function isoWeekday(dt: Date): number {
  const d = dt.getUTCDay();
  return d === 0 ? 7 : d;
}

/**
 * Deterministic Vietnamese relative date resolver (anchored to meeting_date YYYY-MM-DD,
 * already in Asia/Ho_Chi_Minh timezone). Never relies on LLM calendar math.
 */
export function resolveVietnameseRelativeDate(rawText: string, meetingDateIso: string): string | null {
  const base = parseIsoDateUtc(meetingDateIso);
  if (!base || !rawText) return null;

  const norm = normalizeViSearch(rawText);
  if (!norm || norm === 'chua neu') return null;

  // Explicit DD/MM/YYYY or DD/MM
  const explicitFull = /\b(\d{1,2})[/.-](\d{1,2})[/.-](\d{4})\b/.exec(rawText);
  if (explicitFull) {
    const iso = `${explicitFull[3]}-${explicitFull[2].padStart(2, '0')}-${explicitFull[1].padStart(2, '0')}`;
    if (parseIsoDateUtc(iso)) return iso;
  }
  const explicitShort = /\b(\d{1,2})\/(\d{1,2})\b/.exec(rawText);
  if (explicitShort) {
    const day = Number(explicitShort[1]);
    const month = Number(explicitShort[2]);
    let year = base.getUTCFullYear();
    let candidate = parseIsoDateUtc(`${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`);
    if (candidate && candidate.getTime() < addDaysUtc(base, -180).getTime()) {
      year += 1;
      candidate = parseIsoDateUtc(`${year}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`);
    }
    if (candidate) return formatIsoDateUtc(candidate);
  }

  if (norm.includes('hom nay')) return formatIsoDateUtc(base);
  if (norm.includes('ngay mai') || norm === 'mai' || norm.includes('truoc mai')) {
    return formatIsoDateUtc(addDaysUtc(base, 1));
  }
  if (norm.includes('ngay kia') || norm.includes('mot')) {
    if (/\b(ngay kia|ngay mot)\b/.test(norm)) {
      return formatIsoDateUtc(addDaysUtc(base, 2));
    }
  }

  const weekdayMap: Array<{ re: RegExp; iso: number }> = [
    { re: /\b(thu hai|thu 2|t2)\b/, iso: 1 },
    { re: /\b(thu ba|thu 3|t3)\b/, iso: 2 },
    { re: /\b(thu tu|thu 4|t4)\b/, iso: 3 },
    { re: /\b(thu nam|thu 5|t5)\b/, iso: 4 },
    { re: /\b(thu sau|thu 6|t6)\b/, iso: 5 },
    { re: /\b(thu bay|thu 7|t7)\b/, iso: 6 },
    { re: /\b(chu nhat|cn)\b/, iso: 7 },
  ];

  const matchDay = weekdayMap.find((w) => w.re.test(norm));
  if (matchDay) {
    const currentIso = isoWeekday(base);
    const mondayOfThisWeek = addDaysUtc(base, 1 - currentIso);
    if (norm.includes('tuan sau') || norm.includes('tuan toi')) {
      return formatIsoDateUtc(addDaysUtc(mondayOfThisWeek, 7 + (matchDay.iso - 1)));
    }
    if (norm.includes('tuan nay')) {
      return formatIsoDateUtc(addDaysUtc(mondayOfThisWeek, matchDay.iso - 1));
    }
    // Next occurrence strictly after or on meeting date
    let diff = matchDay.iso - currentIso;
    if (diff < 0) diff += 7;
    return formatIsoDateUtc(addDaysUtc(base, diff));
  }

  if (norm.includes('cuoi tuan nay')) {
    const diff = 7 - isoWeekday(base);
    return formatIsoDateUtc(addDaysUtc(base, diff));
  }
  if (norm.includes('cuoi thang')) {
    const lastDay = new Date(Date.UTC(base.getUTCFullYear(), base.getUTCMonth() + 1, 0));
    return formatIsoDateUtc(lastDay);
  }

  const inDays = /\b(\d{1,2})\s*ngay\s*(nua|toi)\b/.exec(norm);
  if (inDays) {
    return formatIsoDateUtc(addDaysUtc(base, Number(inDays[1])));
  }

  return null;
}

export interface ValidationReport {
  analysis: MeetingAnalysis;
  droppedConclusions: number;
  droppedDecisions: number;
  droppedActions: number;
  adjustedDates: number;
}

function hasEvidenceSupport(
  text: string,
  startMs: number,
  endMs: number,
  durationMs: number,
  segments: TranscriptSegmentInput[],
  extraHint = ''
): boolean {
  if (startMs < 0 || endMs < startMs) return false;
  if (durationMs > 0 && startMs > durationMs + 2000) return false;

  // Include a +/- 5s window around cited range for boundary tolerance
  const windowText = segments
    .filter((s) => s.end_ms >= startMs - 5000 && s.start_ms <= endMs + 5000)
    .map((s) => normalizeViSearch(s.text))
    .join(' ');

  if (!windowText) return false;

  const keywords = extractVietnameseKeywords(`${text} ${extraHint}`);
  if (keywords.length === 0) return true;
  const hitCount = keywords.filter((kw) => windowText.includes(kw)).length;
  return hitCount >= 1;
}

export function validateAndEnrichAnalysis(
  rawAnalysis: unknown,
  segments: TranscriptSegmentInput[],
  durationMs: number,
  meetingDateIso: string
): ValidationReport {
  const parsed = MeetingAnalysisSchema.parse(rawAnalysis);
  let droppedConclusions = 0;
  let droppedDecisions = 0;
  let droppedActions = 0;
  let adjustedDates = 0;

  const segBySeq = new Map(segments.map((s) => [s.seq, s]));

  function snapEvidence<T extends { source_segs?: number[]; evidence_start_ms: number; evidence_end_ms: number }>(
    item: T
  ): Omit<T, 'source_segs'> {
    const { source_segs, ...rest } = item;
    if (source_segs && source_segs.length > 0) {
      const matched = source_segs
        .map((seq) => segBySeq.get(seq))
        .filter((s): s is TranscriptSegmentInput => Boolean(s));
      if (matched.length > 0) {
        return {
          ...rest,
          evidence_start_ms: Math.min(...matched.map((s) => s.start_ms)),
          evidence_end_ms: Math.max(...matched.map((s) => s.end_ms)),
        };
      }
    }
    return rest;
  }

  const validConclusions = parsed.key_conclusions
    .map((c) => snapEvidence(c))
    .filter((c) => {
      const ok = hasEvidenceSupport(c.text, c.evidence_start_ms, c.evidence_end_ms, durationMs, segments);
      if (!ok) droppedConclusions++;
      return ok;
    });

  const validTopics = parsed.topics.map((topic) => {
    const decisions = topic.decisions
      .map((d) => snapEvidence(d))
      .filter((d) => {
        const ok = hasEvidenceSupport(d.text, d.evidence_start_ms, d.evidence_end_ms, durationMs, segments);
        if (!ok) droppedDecisions++;
        return ok;
      });
    return { ...topic, decisions };
  });

  const validActions = parsed.action_items
    .map((item) => snapEvidence(item))
    .filter((item) => {
      const ok = hasEvidenceSupport(
        `${item.title} ${item.evidence_quote}`,
        item.evidence_start_ms,
        item.evidence_end_ms,
        durationMs,
        segments,
        item.assignee_name
      );
      if (!ok) droppedActions++;
      return ok;
    })
    .map((item) => {
      const assignee = item.assignee_name?.trim() || 'chưa nêu';
      const dueRaw = item.due_text_raw?.trim() || 'chưa nêu';
      const resolved = resolveVietnameseRelativeDate(dueRaw, meetingDateIso);
      const dueIso = resolved ?? item.due_date_iso ?? null;
      if (resolved && resolved !== item.due_date_iso) {
        adjustedDates++;
      }
      return {
        ...item,
        assignee_name: assignee,
        due_text_raw: dueRaw,
        due_date_iso: dueIso,
      };
    });

  const nextDateResolved = resolveVietnameseRelativeDate(
    parsed.next_meeting.date_text_raw,
    meetingDateIso
  );
  if (nextDateResolved && nextDateResolved !== parsed.next_meeting.date_iso) {
    adjustedDates++;
  }

  return {
    analysis: {
      ...parsed,
      key_conclusions: validConclusions,
      topics: validTopics,
      action_items: validActions,
      next_meeting: {
        date_text_raw: parsed.next_meeting.date_text_raw || 'chưa nêu',
        date_iso: nextDateResolved ?? parsed.next_meeting.date_iso ?? null,
      },
    },
    droppedConclusions,
    droppedDecisions,
    droppedActions,
    adjustedDates,
  };
}
