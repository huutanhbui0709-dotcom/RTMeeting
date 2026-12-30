---
name: rtmeeting-hosting-resilience
description: >-
  Architectural guardrails for reliable 1-3+ hour meeting uploads and
  zero-overload ingestion on RTMeeting's Cloudflare Free Tier hosting
  (Workers 10ms CPU / 128MB RAM / 50 subrequests, R2 10GB, D1 500MB,
  Workers AI 10k Neurons/day). Use whenever editing upload, R2 storage,
  D1 segment ingestion, Workers AI proxy, retry backoff, or web polling
  in this workspace.
---

# RTMeeting Hosting Resilience & Long-Meeting Ingestion

Keep every Cloudflare Worker request well under **10 ms CPU**, **128 MB RAM**,
and **50 subrequests** — even for 1–3+ hour meetings (30–90 MB Opus,
1,000–3,000 transcript segments).

## 1. Zero-Copy R2 Uploads & Idempotency

1. **Never buffer large uploads into Worker RAM:**
   - Do **not** call `await c.req.arrayBuffer()` + JS `crypto.subtle.digest`
     on audio/JSON uploads in `PUT /api/meetings/:id/assets/:kind`.
   - Stream `c.req.raw.body` directly into R2 with native checksum checking:
     `env.AUDIO_BUCKET.put(key, c.req.raw.body, { httpMetadata, sha256 })`.
   - For audio payloads `> 5 MB` (30 min – 3+ hour meetings), never rely on a
     single `*.workers.dev` IPv6 PUT stream (measured `7–29 KB/s` from Vietnam,
     causing `120s` timeouts). Use **R2 Multipart Upload** (`5 MB` zero-copy
     parts streamed into `AUDIO_BUCKET.resumeMultipartUpload().uploadPart()`,
     2–3 parallel parts over **IPv4-preferred** `SocketsHttpHandler`, or direct
     R2 Presigned URLs to `*.r2.cloudflarestorage.com` when configured).
2. **Keep create/upload/commit endpoints strictly idempotent:**
   - Retrying `POST /api/meetings` with the same client UUID by the same owner
     must return `200` (never `500 UNIQUE constraint`).
3. **Preserve 1-day multipart abort lifecycle rule & 95% hard stop on R2.**

## 2. Bounded-CPU D1 Ingestion (1–3+ Hour Meetings)

1. **Never send `words[]` through D1 commit endpoints:**
   - Archive `words[]` only inside `transcript.json` on R2; strip `words[]`
     before posting segments to D1 so Worker JSON parsing stays tiny.
2. **Paginate segment ingestion via `POST /api/meetings/:id/segments`:**
   - Push `speakers` + batches of `<= 200` segments (`replace: true` on batch 1,
     `replace: false` on subsequent batches) before calling `/complete` without
     re-sending `segments`. Each Worker call stays `< 3 ms` CPU and well under
     the 50-subrequest limit even for 3,000+ segments.

## 3. Workers AI Proxy Protection (10k Neurons/day & CPU Cap)

1. **Cap binary-to-base64 proxy payloads strictly (`<= 5 MB`):**
   - Never run `btoa()` on 10–25 MB audio buffers inside a Worker; slice cloud
     STT audio on the desktop to `<= 150s` FLAC (`~2–3 MB`).
2. **Conserve shared daily Neurons:**
   - For non-confidential meetings, invoke `workers_ai_whisper_turbo` only as
     **fallback** when fewer than 2 external/local STT engines succeeded,
     reserving daily Neurons for confidential meetings and web re-analysis.

## 4. Client Queue, Fail-Fast, Backoff & Zero-Data-Loss Invariants

0. **Local-First priority & background sync:**
   - Surface local audio, progressive 5-min transcripts/extracts, and final
     analysis immediately via `LocalBridgeServer` (`127.0.0.1:47821`) while
     syncing to Cloudflare asynchronously; ensure every active or simulated job
     is registered in `queue.db` so `LocalBridgeServer` discovers it immediately.
1. **Serialize background Worker jobs** (1 active job at a time in `RTMeeting.Tray`).
2. **Fail fast on auth errors (`401`/`403`):** Stop hitting an STT/LLM engine
   immediately on the first `401`/`403` instead of retrying across chunks.
3. **Exponential backoff with jitter:** Retry transient `5xx`/`429`/network
   errors (`2s -> 4s -> 8s`, max 3 tries) on uploads and D1 segment batches.
4. **Pause web auto-polling when `document.hidden` is true** and stop polling
   immediately once `status !== 'uploading'`.
5. **Never delete local source files on empty/failed STT:** Keep `WorkDir` on
   disk and surface it in `ManagementWindow`'s local pending card whenever
   speech was detected but all STT engines failed.
