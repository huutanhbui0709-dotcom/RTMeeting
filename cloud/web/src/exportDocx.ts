import { Document, HeadingLevel, Packer, Paragraph, TextRun } from 'docx';
import type { MeetingDetail } from './types.ts';
import { formatMs } from './api.ts';

export async function exportMeetingDocx(detail: MeetingDetail): Promise<void> {
  const { meeting, speakers, segments, action_items } = detail;
  const speakerName = new Map(speakers.map((s) => [s.id, s.display_name]));
  const children: Paragraph[] = [
    new Paragraph({
      text: meeting.title,
      heading: HeadingLevel.TITLE,
    }),
    new Paragraph({
      children: [
        new TextRun({ text: `Ngày họp: ${meeting.meeting_date}  •  Thời lượng: ${formatMs(meeting.duration_ms)}` }),
      ],
    }),
  ];

  if (meeting.analysis) {
    children.push(
      new Paragraph({ text: 'Mục đích', heading: HeadingLevel.HEADING_1 }),
      new Paragraph({ text: meeting.analysis.purpose })
    );

    if (meeting.analysis.key_conclusions.length > 0) {
      children.push(new Paragraph({ text: 'Kết luận chính', heading: HeadingLevel.HEADING_1 }));
      for (const c of meeting.analysis.key_conclusions) {
        children.push(
          new Paragraph({
            bullet: { level: 0 },
            text: `[${formatMs(c.evidence_start_ms)}] ${c.text}`,
          })
        );
      }
    }

    if (meeting.analysis.topics.length > 0) {
      children.push(new Paragraph({ text: 'Chi tiết từng chủ đề', heading: HeadingLevel.HEADING_1 }));
      for (const t of meeting.analysis.topics) {
        children.push(new Paragraph({ text: t.title, heading: HeadingLevel.HEADING_2 }));
        for (const d of t.discussion) {
          children.push(new Paragraph({ bullet: { level: 0 }, text: d }));
        }
        for (const dec of t.decisions) {
          children.push(
            new Paragraph({
              bullet: { level: 0 },
              children: [
                new TextRun({ text: 'Quyết định: ', bold: true }),
                new TextRun({ text: `[${formatMs(dec.evidence_start_ms)}] ${dec.text}` }),
              ],
            })
          );
        }
        for (const u of t.unresolved) {
          children.push(
            new Paragraph({
              bullet: { level: 0 },
              children: [new TextRun({ text: 'Chưa thống nhất: ', bold: true }), new TextRun({ text: u })],
            })
          );
        }
      }
    }
  }

  if (action_items.length > 0) {
    children.push(new Paragraph({ text: 'Công việc cần làm', heading: HeadingLevel.HEADING_1 }));
    for (const a of action_items) {
      const due = a.due_date_iso ? `${a.due_date_iso} (${a.due_text_raw})` : a.due_text_raw;
      children.push(
        new Paragraph({
          bullet: { level: 0 },
          text: `${a.status === 'done' ? '[Xong] ' : ''}${a.title} — Phụ trách: ${a.assignee_name} — Hạn: ${due} [${formatMs(a.evidence_start_ms)}]`,
        })
      );
    }
  }

  children.push(new Paragraph({ text: 'Nội dung ghi chép', heading: HeadingLevel.HEADING_1 }));
  for (const seg of segments) {
    const who = (seg.speaker_id && speakerName.get(seg.speaker_id)) || (seg.channel === 'mic' ? 'Tôi' : 'Người nói');
    children.push(
      new Paragraph({
        children: [
          new TextRun({ text: `[${formatMs(seg.start_ms)}] ${who}: `, bold: true }),
          new TextRun({ text: seg.text }),
        ],
      })
    );
  }

  const doc = new Document({
    styles: {
      default: {
        document: {
          run: { font: 'Be Vietnam Pro', size: 22 },
        },
      },
    },
    sections: [{ children }],
  });

  const blob = await Packer.toBlob(doc);
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = `${meeting.meeting_date}-${meeting.id.slice(0, 8)}.docx`;
  link.click();
  URL.revokeObjectURL(url);
}
