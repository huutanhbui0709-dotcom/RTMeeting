# RTMeeting Project Rules

- **User-facing UI copy:** Keep all WPF and web UI labels in natural
  Vietnamese with zero technical jargon (no model/API/algorithm/infra names).
  Put diagnostics strictly in `worker.log` / `console.log`.
- **Safe desktop publishing:** Before publishing to `desktop\publish\`, verify
  no `RTMeeting.Worker.exe` process is running, stop `RTMeeting.Tray.exe`,
  publish all affected binaries (`Worker` + `Tray`), and preserve
  `desktop\publish\limits.config.json` (absolute local model paths).
- **Secrets & Cloudflare isolation:** Never expose/embed API keys or tokens in
  code, logs, or chat. Never modify unrelated Cloudflare resources (`rteditv`,
  `5snvn-tools`, `rteditv-db`, `cuahanghuutanh`, `dylan`, `rteditv-media`).
- **Accuracy QA:** Follow `.agents/skills/rtmeeting-accuracy-qa/SKILL.md`
  (and global `speaker-diarization-qa`) before changing audio capture, STT,
  alignment, or meeting analysis code.
