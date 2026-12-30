import assert from 'node:assert/strict';
import test from 'node:test';
import {
  resolveVietnameseRelativeDate,
  validateAndEnrichAnalysis,
} from './analysis.ts';

test('resolveVietnameseRelativeDate handles Vietnamese dates across year boundaries', () => {
  // 2026-12-29 is Tuesday (ISO 2)
  assert.equal(resolveVietnameseRelativeDate('hôm nay', '2026-12-29'), '2026-12-29');
  assert.equal(resolveVietnameseRelativeDate('ngày mai', '2026-12-29'), '2026-12-30');
  assert.equal(resolveVietnameseRelativeDate('thứ Năm tuần này', '2026-12-29'), '2026-12-31');
  assert.equal(resolveVietnameseRelativeDate('thứ Sáu tuần sau', '2026-12-29'), '2027-01-08');
  assert.equal(resolveVietnameseRelativeDate('trước 17/01', '2026-12-29'), '2027-01-17');
  assert.equal(resolveVietnameseRelativeDate('cuối tháng', '2026-12-29'), '2026-12-31');
  assert.equal(resolveVietnameseRelativeDate('chưa nêu', '2026-12-29'), null);
});

test('validateAndEnrichAnalysis drops hallucinated items and corrects relative dates', () => {
  const segments = [
    {
      seq: 1,
      channel: 'system' as const,
      speaker_id: 'SPK_1',
      start_ms: 760000,
      end_ms: 775000,
      text: 'Lùi bàn giao module thanh toán sang 17/01 vì chưa có API key ngân hàng. Minh gửi yêu cầu cấp key trước thứ Sáu tuần sau.',
      is_uncertain: false,
      is_bookmarked: false,
    },
  ];

  const report = validateAndEnrichAnalysis(
    {
      schema_version: 2,
      meeting_type: 'project',
      purpose: 'Rà soát tiến độ thanh toán',
      key_conclusions: [
        {
          text: 'Lùi bàn giao module thanh toán sang 17/01',
          evidence_start_ms: 760000,
          evidence_end_ms: 770000,
        },
        {
          text: 'Hallucinated conclusion',
          evidence_start_ms: 999999,
          evidence_end_ms: 1005000,
        },
      ],
      topics: [],
      action_items: [
        {
          title: 'Gửi yêu cầu cấp API key ngân hàng',
          assignee_name: 'Minh',
          due_date_iso: '2027-01-02', // intentionally wrong LLM date
          due_text_raw: 'trước thứ Sáu tuần sau',
          priority: 'high',
          evidence_start_ms: 765000,
          evidence_end_ms: 775000,
          evidence_quote: 'Minh gửi yêu cầu cấp key trước thứ Sáu tuần sau',
        },
        {
          title: 'Fabricated task with wrong window',
          assignee_name: 'Lan',
          due_text_raw: 'chưa nêu',
          priority: 'low',
          evidence_start_ms: 10000,
          evidence_end_ms: 15000,
          evidence_quote: 'nothing here',
        },
      ],
    },
    segments,
    900000,
    '2026-12-29'
  );

  assert.equal(report.droppedConclusions, 1);
  assert.equal(report.droppedActions, 1);
  assert.equal(report.adjustedDates, 1);
  assert.equal(report.analysis.action_items[0].due_date_iso, '2027-01-08');
  assert.equal(report.analysis.action_items[0].due_text_raw, 'trước thứ Sáu tuần sau');
});

test('validateAndEnrichAnalysis snaps evidence timestamps deterministically from source_segs', () => {
  const segments = [
    {
      seq: 1,
      channel: 'mic' as const,
      speaker_id: 'ME',
      start_ms: 500,
      end_ms: 4000,
      text: 'Chào mọi người bắt đầu họp nhé.',
      is_uncertain: false,
      is_bookmarked: false,
    },
    {
      seq: 2,
      channel: 'system' as const,
      speaker_id: 'SPK_1',
      start_ms: 14200,
      end_ms: 19800,
      text: 'Tánh sẽ gửi tài liệu báo giá cho chị Dung vào ngày mai.',
      is_uncertain: false,
      is_bookmarked: false,
    },
  ];

  const report = validateAndEnrichAnalysis(
    {
      schema_version: 2,
      meeting_type: 'general',
      purpose: 'Chốt việc gửi tài liệu báo giá',
      key_conclusions: [
        {
          text: 'Tánh gửi tài liệu báo giá cho chị Dung',
          source_segs: [2],
          evidence_start_ms: 0,
          evidence_end_ms: 0,
        },
      ],
      topics: [],
      action_items: [
        {
          title: 'Gửi tài liệu báo giá cho chị Dung',
          assignee_name: 'Tánh',
          due_text_raw: 'ngày mai',
          priority: 'high',
          source_segs: [2],
          evidence_start_ms: 0,
          evidence_end_ms: 0,
          evidence_quote: 'Tánh sẽ gửi tài liệu báo giá cho chị Dung vào ngày mai.',
        },
      ],
    },
    segments,
    25000,
    '2026-12-29'
  );

  assert.equal(report.analysis.key_conclusions.length, 1);
  assert.equal(report.analysis.key_conclusions[0].evidence_start_ms, 14200);
  assert.equal(report.analysis.key_conclusions[0].evidence_end_ms, 19800);
  assert.equal(report.analysis.action_items[0].evidence_start_ms, 14200);
  assert.equal(report.analysis.action_items[0].evidence_end_ms, 19800);
  assert.equal(report.analysis.action_items[0].due_date_iso, '2026-12-30');
});

test('validateAndEnrichAnalysis tolerates unexpected LLM meeting_type, priority, and due_date_iso gracefully', () => {
  const segments = [
    {
      seq: 1,
      channel: 'system' as const,
      speaker_id: 'SPK_1',
      start_ms: 52924,
      end_ms: 80728,
      text: 'Ứng viên Hiền quê Hải Dương phỏng vấn vị trí Nhân viên kinh doanh.',
      is_uncertain: false,
      is_bookmarked: false,
    },
  ];
  const report = validateAndEnrichAnalysis(
    {
      schema_version: '2',
      meeting_type: 'interview', // non-enum value produced by real LLM
      purpose: 'Phỏng vấn vị trí Nhân viên kinh doanh',
      key_conclusions: [
        { text: 'Ứng viên Hiền quê Hải Dương ứng tuyển Nhân viên kinh doanh', evidence_start_ms: 52924.4, evidence_end_ms: 80728.2 },
      ],
      topics: [],
      action_items: [
        {
          title: 'Phản hồi kết quả phỏng vấn cho Hiền',
          assignee_name: 'HR',
          due_date_iso: 'chưa nêu', // invalid ISO string from LLM
          due_text_raw: 'ngày mai',
          priority: 'cao', // Vietnamese priority from LLM
          evidence_start_ms: 52924,
          evidence_end_ms: 80728,
          evidence_quote: 'Ứng viên Hiền quê Hải Dương',
        },
      ],
    },
    segments,
    969348,
    '2026-12-29'
  );
  assert.equal(report.analysis.meeting_type, 'general');
  assert.equal(report.analysis.action_items[0].priority, 'high');
  assert.equal(report.analysis.action_items[0].due_date_iso, '2026-12-30');
});
