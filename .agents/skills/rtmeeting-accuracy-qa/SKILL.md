---
name: rtmeeting-accuracy-qa
description: >-
  Accuracy guardrails, verified API schemas, audio-sync invariants, and
  evaluation checklist for RTMeeting audio capture, Vietnamese/English STT
  alignment, and timestamp-grounded meeting analysis. Use whenever editing,
  debugging, or tuning recording, resampling, VAD, STT engines, transcript
  alignment, echo deduplication, meeting analysis prompts, or WER evaluation
  in this workspace.
---

# RTMeeting Audio, STT & Meeting-Analysis Accuracy QA

Apply these project-verified invariants alongside the global
`speaker-diarization-qa` skill whenever changing the recording,
transcription, or analysis pipeline.

## 1. Audio Capture & Signal Integrity Invariants

1. **Preserve wall-clock channel sync across mic toggles:**
   - Chunks are named `{channel}_{index:D4}_{offsetMs}.wav`. Never concatenate
     chunks back-to-back without inserting silence for the gap between
     `prevEndMs` and `nextOffsetMs`, otherwise `mic` drifts earlier than
     `system`, breaking `EchoDeduplicator` and chronological speaker turns.
   - Always recover unclosed crash WAV chunks where header `data` size is `0`
     by reading remaining PCM bytes in `AudioUtils.ReadWavPcm16Mono`.
2. **Use true anti-aliased resampling (48 kHz -> 16 kHz):**
   - Prefer FIR/windowed-sinc resampling (`WdlResamplingSampleProvider`) over
     box-averaging or nearest-neighbor decimation to preserve Vietnamese
     consonants and female upper formants.
3. **Prefer neural VAD (`silero_vad.onnx`) over raw RMS energy VAD:**
   - Raw RMS triggers on typing/fan noise and clips soft trailing syllables;
     keep `400 ms` pad / `800 ms` merge gap and exact `VadTimeMap` round-trip.
4. **Preserve lossless/PCM for STT, Opus 32 kbps mono only for storage:**
   - Keep `>= 32 kbps` Ogg Opus to preserve 3-7 kHz female formants.
5. **Serialize post-meeting worker runs:**
   - Queue jobs sequentially so back-to-back recordings do not spawn parallel
     `RTMeeting.Worker.exe` processes that exceed the 2-thread CPU / RAM budget.
6. **Chunk long recordings (30 min – 3+ hours) cleanly:**
   - Rotate WAV chunks with **silence-aware soft cuts**: start scanning for a
     natural pause (`RMS < 0.008` for `>= 350 ms`) at `5:00` (`300s`), with a
     hard ceiling at `5:30` (`330s`, carrying a `2s` overlap tail on hard cut)
     so sentences are never chopped in half.
   - Decode `Gipformer` locally in `25s` windows (reusing one `OfflineRecognizer`)
     wrapped in `Task.Run(...)` so synchronous ONNX decoding never blocks
     parallel cloud STT. Slice Gemini cloud STT to `<= 300s` (5-min) FLAC with
     RPM pacing (`<= 2` concurrent, `>= 2.2s` spacing) to avoid `30 RPM` `429`
     bursts; keep `<= 150s` (`<= 5 MB`) only for Workers AI Whisper fallback.
   - For non-confidential meetings, run an optional **5-min pipelined cloud
     loop** during recording (FLAC -> Gemini STT + Stage-1 extract per closed
     chunk, never local Gipformer while recording), followed by a single final
     `synthesize -> verify` pass on Stop; auto-disable for confidential meetings.
   - Never delete local temp files if speech was detected but all STT engines failed.

## 2. Verified Provider API Contracts (Do Not Regress)

1. **Gemini `/v1beta/interactions` REST response format:**
   - Read text from `steps[]` (`type == "model_output"`) -> `content[].text`,
     and word timestamps/speakers from `content[].annotations[]` where
     `type == "word_info"` (`text`, `speaker`, `start_offset`, `end_offset`).
     Keep `outputs[]` only as secondary fallback.
   - Do **not** send legacy `response_mime_type` without `response_format`.
   - Never combine `custom_vocabulary` with `diarization_mode` or
     `timestamp_granularities: ["word"]`.
   - Keep `gemini-transcribe-1` as default (`300 RPD` verified) over
     `gemini-3.5-transcribe` (`25 RPD`), and run `gemini-3.5-flash-lite`
     (`500 RPD`) ahead of `gemini-helium` (`20 RPD`) with a per-call timeout
     and per-run circuit breaker.
2. **Cloudflare Workers AI:**
   - `@cf/qwen/qwen3-30b-a3b-fp8` returned HTTP 500 on this account; use
     `@cf/openai/gpt-oss-120b` and parse `choices[0].message.content`.
3. **Gipformer 1.5 (`CC BY-NC 4.0`, personal use):**
   - `tokens.txt` uses SentencePiece `▁` prefix and **ALL CAPS** without
     punctuation. Cap estimated token end time when computing pause gaps,
     and do not let ALL-CAPS text override clean mixed-case output blindly.

## 3. Transcript Alignment, Glossary & Analysis Grounding

0. **Never drop uncovered time ranges during multi-engine alignment:**
   - If the primary engine (`gemini_transcribe`) stops early (e.g., HTTP 429
     halfway through a 90-min meeting), `TranscriptAligner.AlignBySegments`
     MUST merge all non-overlapping segments (`> 300 ms` away) from longer-coverage
     engines (`gipformer_1_5`) in chronological order instead of truncating the
     second half of the meeting.
1. **Feed user glossary (`Từ điển riêng`)** into Groq Whisper `prompt`, LLM
   arbitration, and meeting analysis (never Gemini Transcribe with diarization/word timestamps).
2. **Reference segment IDs (`[S1]`, `[S2]`)** or exact `[start_ms-end_ms]`
   in analysis prompts and resolve timestamps + relative dates deterministically in code.
3. **Emit compact diagnostics strictly to `worker.log`** (per-engine segment
   counts, time ranges, speaker count, LLM engine/latency, failovers; never secrets).

## 4. Verification Gate

- Run `dotnet test desktop\RTMeeting.Tests\RTMeeting.Tests.csproj -c Release` and `cloud` `npm run typecheck && npm test`.
- Run `python eval/eval_wer.py --manifest eval/manifest.json` on 5-10 real
  manually corrected meeting clips before enabling ensemble voting by default.
- Verify a real post-change recording in `%LOCALAPPDATA%\RTMeeting\worker.log`
  and D1 `transcript_segments` + `analysis_json`.
