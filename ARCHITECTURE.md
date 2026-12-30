# Kiến trúc, Schema & Checklist chuẩn bị (`RTMeeting`)

> Tài liệu thiết kế chi tiết đi kèm [PLAN.md](./PLAN.md). Đã khóa các quyết định: **cá nhân phi thương mại**, **R2 lưu ngắn hạn & xóa nhanh**, **đa thiết bị**, **đa dạng app họp / tai nghe–loa ngoài**, **domain miễn phí `*.workers.dev`**.

---

## 1. Sơ đồ kiến trúc tổng thể

```mermaid
flowchart LR
    subgraph Win["Máy Windows (C# .NET 10)"]
        Tray["Tray Host (Workstation GC, nhẹ)"]
        UI["Cửa sổ WPF (chỉ tạo khi mở)"]
        Cap["WASAPI Capture (Mic + Loopback)"]
        VAD["Silero VAD + Ring Buffer 60s"]
        Queue["Hàng đợi upload SQLite (UUID + SHA-256)"]
        Cred["Credential Manager / DPAPI"]
        WorkerProc["RTMeeting.Worker.exe (Efficiency Mode, max 2 luồng)"]
    end

    subgraph CF["Cloudflare Free (*.workers.dev, cùng origin)"]
        Web["React + Vite (Workers Static Assets)"]
        API["Worker API (TypeScript, Hono, <= 10 ms CPU)"]
        D1[("D1 SQLite (500 MB/DB, FTS5 search_text)")]
        R2[("R2 Bucket (10 GB free, private, CORS)")]
        WAI["Workers AI (10.000 Neurons/ngày, không train/không lưu)"]
    end

    subgraph Ext["External STT / LLM (CHẶN khi Họp mật)"]
        Gem["Gemini Transcribe 1 + Flash/Helium/Lite"]
        Groq["Groq Whisper v3 + gpt-oss-120b"]
    end

    Google["Google OAuth (openid email profile)"]

    Cap --> VAD
    Cap --> Queue
    Tray --> UI
    Tray --> Cap
    Tray -. "Khởi chạy rồi thoát hẳn" .-> WorkerProc
    WorkerProc -->|"sherpa-onnx (Gipformer 1.5, pyannote, CAM++), Opus, Echo Dedup"| Queue
    Cred -. "API key local" .-> WorkerProc

    Web --> API
    Tray --> API
    API --> Google
    API --> D1
    API -->|"Presigned PUT/GET (TTL ngắn)"| R2
    Queue -->|"PUT trực tiếp + SHA-256"| R2
    Web -->|"GET HTTP 206 Range"| R2

    WorkerProc -->|"FLAC chunks (chỉ khi KHÔNG mật)"| Gem
    WorkerProc -->|"FLAC chunks 3-5 phút (chỉ khi KHÔNG mật)"| Groq
    API -->|"Audio/Text (Họp mật & fallback)"| WAI
    WorkerProc -->|"Via API proxy (Họp mật)"| WAI
```

**Ranh giới bảo mật quan trọng:**
- Key Gemini / Groq của bạn chỉ nằm trong **Windows Credential Manager / DPAPI** (gọi thẳng từ `RTMeeting.Worker.exe` khi `is_confidential = false`). Không đi qua Worker trừ khi bạn muốn gọi từ web.
- Khi `is_confidential = true`, mã nguồn kiểm tra cờ ở **cả client lẫn API** (fail-closed): tuyệt đối không khởi tạo adapter Gemini/Groq; hết 10.000 Neurons/ngày thì xếp hàng chờ `00:00 UTC`.
- Khóa S3 của R2 (`R2_ACCESS_KEY_ID`, `R2_SECRET_ACCESS_KEY`) và `GOOGLE_CLIENT_SECRET` chỉ nằm trong **Cloudflare Workers Secrets**, không bao giờ nằm trong app Windows hay frontend.

---

## 2. Cấu trúc thư mục & Interface cốt lõi

```text
RTMeetingrd/
├── PLAN.md
├── ARCHITECTURE.md
├── limits.config.json              # Quota thực tế lấy từ dashboard (không hardcode)
├── desktop/
│   ├── RTMeeting.Core/             # Interfaces, models, WAV/FLAC, SHA-256, VAD time map, echo dedup, aligner, validator
│   ├── RTMeeting.Audio/            # IAudioSessionEvents detector, Process Loopback COM interop, WasapiCapture, device hot-swap
│   ├── RTMeeting.Providers/        # Gipformer, GeminiTranscribe, GroqWhisper, WorkersAiWhisper, Gemini/Groq/WorkersAI/Ollama LLM
│   ├── RTMeeting.Tray/             # Resident tray host (Workstation GC, Toast WinAppSDK) + Lazy WPF Window
│   └── RTMeeting.Worker/           # Tiến trình con Efficiency Mode (max 2 luồng): sherpa-onnx, Concentus Opus, pipeline sau họp
├── cloud/
│   ├── migrations/0001_init.sql    # Schema D1 + FTS5 triggers
│   ├── src/index.ts                # Hono router, OAuth, RBAC, R2 presign, reservation, Workers AI proxy, cron cleanup
│   ├── src/validators/             # Zod schema + deterministic timestamp & Vietnamese relative date resolver
│   └── web/                        # React + Vite (Workers static assets), DOCX/PDF export in-browser
└── eval/                           # Script tính WER + kiểm tra 5 ca Diarization + 5-10 clip test thật (gitignore audio)
```

### Interface tối thiểu (plugin-based)

```csharp
public interface ISttEngine {
    string Id { get; }
    bool IsLocal { get; }
    bool AllowedForConfidential { get; }
    Task<SttResult> TranscribeAsync(AudioInput input, SttOptions opts, CancellationToken ct);
}

public interface IDiarizationEngine {
    string Id { get; }
    bool AllowedForConfidential { get; }
    Task<IReadOnlyList<SpeakerTurn>> DiarizeAsync(AudioInput input, int? numSpeakersHint, CancellationToken ct);
}

public interface ILlmEngine {
    string Id { get; }
    bool AllowedForConfidential { get; }
    Task<LlmResponse> CompleteJsonAsync(LlmRequest request, CancellationToken ct);
}

public interface IBlobStorage { // Backend Cloud (TS) + Upload client (C#)
    Task<PresignedUrl> CreateUploadUrlAsync(string key, long contentLength, string contentType, string sha256);
    Task<PresignedUrl> CreateDownloadUrlAsync(string key, int ttlSeconds);
    Task DeletePrefixAsync(string prefix);
}
```

---

## 3. Luồng xử lý End-to-End

```mermaid
sequenceDiagram
    participant OS as Windows Audio Session
    participant Tray as RTMeeting.Tray
    participant W as RTMeeting.Worker.exe
    participant API as Cloudflare Worker
    participant R2 as Cloudflare R2
    participant STT as STT / LLM Providers

    OS->>Tray: Capture session started (khong mo stream mic)
    Tray->>Tray: Kiem tra allowlist/blocklist + Silero VAD vai giay
    Tray-->>OS: Toast (Ghi ca mic / Chi may / Bo qua / Chan app)
    Tray->>Tray: Ghi 2 kenh PCM 16kHz int16 theo chunk 5p + monotonic spans
    Tray->>Tray: Ket thuc hop -> ghi job vao SQLite local
    Tray->>W: Spawn Efficiency Mode (max 2 luong)
    W->>W: Echo dedup (lag 0-300ms + token overlap)
    W->>W: Ghep audio + nen Ogg Opus 32kbps + tinh SHA-256
    W->>W: VAD cat im lang + tao vad_time_map + nen FLAC chunks
    W->>STT: Chay >=3 engine (Neu Hop mat -> chi Gipformer + Workers AI)
    W->>W: Map timestamp nguoc qua vad_time_map + align + loc ao giac
    W->>STT: Phan tich 3 buoc + code validator (timestamp, ngay tuong doi)
    W->>API: POST /api/meetings/:id/upload-url (reservation + check 95%)
    API-->>W: Presigned PUT URL (TTL 10p)
    W->>R2: PUT audio Opus + transcript.json + analysis.json
    W->>API: POST /api/meetings/:id/complete (doi chieu SHA-256 + luu D1)
    W->>W: Xoa file tam local va thoat han (tra 100% RAM)
```

---

## 4. Schema Cloudflare D1 (SQLite)

> Nguyên tắc giữ DB gọn dưới 500 MB free tier: **không nhét mảng `words[]` chi tiết vào D1** (lưu trong `transcript.json` trên R2). D1 chỉ giữ metadata, phân quyền, đoạn text gọn để hiển thị nhanh & tìm kiếm FTS5, action items, và log có hạn.

```sql
-- cloud/migrations/0001_init.sql
PRAGMA foreign_keys = ON;

CREATE TABLE users (
    id TEXT PRIMARY KEY,
    google_sub TEXT UNIQUE NOT NULL,
    email TEXT UNIQUE NOT NULL,
    display_name TEXT NOT NULL,
    avatar_url TEXT,
    role TEXT NOT NULL DEFAULT 'user' CHECK (role IN ('admin', 'user')),
    created_at TEXT NOT NULL
);

-- Session rieng cua he thong: tranh hoan toan bay refresh token Google het han sau 7 ngay
CREATE TABLE sessions (
    id_hash TEXT PRIMARY KEY,              -- SHA-256 cua token opaque
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    client_type TEXT NOT NULL CHECK (client_type IN ('web', 'desktop')),
    expires_at TEXT NOT NULL,
    created_at TEXT NOT NULL,
    last_used_at TEXT NOT NULL
);
CREATE INDEX idx_sessions_user ON sessions(user_id);
CREATE INDEX idx_sessions_exp ON sessions(expires_at);

CREATE TABLE groups (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    created_at TEXT NOT NULL
);

CREATE TABLE group_members (
    group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    PRIMARY KEY (group_id, user_id)
);

CREATE TABLE meetings (
    id TEXT PRIMARY KEY,                   -- UUID
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    meeting_date TEXT NOT NULL,            -- YYYY-MM-DD (Asia/Ho_Chi_Minh)
    started_at TEXT NOT NULL,              -- ISO-8601 UTC
    duration_ms INTEGER NOT NULL,
    meeting_type TEXT NOT NULL DEFAULT 'general'
        CHECK (meeting_type IN ('general', 'standup', 'project', 'client', 'one_on_one', 'brainstorm')),
    is_confidential INTEGER NOT NULL DEFAULT 0,
    consent_confirmed_at TEXT,             -- Moc thoi gian xac nhan da xin phep
    consent_channel TEXT,                  -- 'chat', 'verbal', ...
    mic_enabled_any INTEGER NOT NULL DEFAULT 1,
    audio_format TEXT NOT NULL DEFAULT 'ogg_opus', -- 'ogg_opus' | 'm4a_aac'
    audio_retention_days INTEGER DEFAULT 30,       -- Null = giu den khi xoa tay
    audio_delete_after TEXT,               -- ISO date xoa audio (van giu transcript)
    status TEXT NOT NULL DEFAULT 'uploading'
        CHECK (status IN ('uploading', 'processing', 'ready', 'queued_quota', 'failed', 'audio_purged')),
    summary_short TEXT,
    analysis_json TEXT,                    -- JSON nho (<= ~30 KB) hoac null neu lon day sang R2
    search_text TEXT NOT NULL DEFAULT '',  -- Chuoi da chuan hoa: lowercase + bo dau + đ/Đ -> d
    deleted_at TEXT,                       -- Soft delete (Thung rac), van tinh vao dung luong R2
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE INDEX idx_meetings_owner_date ON meetings(owner_id, meeting_date DESC);
CREATE INDEX idx_meetings_deleted ON meetings(deleted_at);
CREATE INDEX idx_meetings_purge ON meetings(audio_delete_after);

CREATE TABLE meeting_permissions (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    principal_type TEXT NOT NULL CHECK (principal_type IN ('user', 'group')),
    principal_id TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('editor', 'viewer')),
    created_at TEXT NOT NULL,
    UNIQUE (meeting_id, principal_type, principal_id)
);
CREATE INDEX idx_perm_principal ON meeting_permissions(principal_type, principal_id);

-- Theo doi chinh xac tung file tren R2 (bao gom SHA-256 va bytes thuc te)
CREATE TABLE meeting_assets (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    kind TEXT NOT NULL CHECK (kind IN ('audio_mic', 'audio_system', 'transcript_json', 'analysis_json')),
    r2_key TEXT UNIQUE NOT NULL,
    content_type TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    uploaded_at TEXT NOT NULL
);
CREATE INDEX idx_assets_meeting ON meeting_assets(meeting_id);

CREATE TABLE speakers (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    label_raw TEXT NOT NULL,               -- 'ME', 'SPK_1', 'SPK_2', ...
    display_name TEXT NOT NULL,            -- 'Toi', 'Minh', 'Nguoi 1', ...
    is_me INTEGER NOT NULL DEFAULT 0,
    UNIQUE (meeting_id, label_raw)
);

-- Luu ban rut gon o muc cau/luot noi de tim kiem & hien thi nhanh
CREATE TABLE transcript_segments (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    seq INTEGER NOT NULL,
    channel TEXT NOT NULL CHECK (channel IN ('mic', 'system')),
    speaker_id TEXT REFERENCES speakers(id) ON DELETE SET NULL,
    start_ms INTEGER NOT NULL,
    end_ms INTEGER NOT NULL,
    text TEXT NOT NULL,
    search_text TEXT NOT NULL,             -- Normalized: bo dau + đ -> d
    is_uncertain INTEGER NOT NULL DEFAULT 0,
    is_bookmarked INTEGER NOT NULL DEFAULT 0,
    UNIQUE (meeting_id, seq)
);
CREATE INDEX idx_seg_meeting_time ON transcript_segments(meeting_id, start_ms);

CREATE TABLE action_items (
    id TEXT PRIMARY KEY,
    meeting_id TEXT NOT NULL REFERENCES meetings(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    assignee_name TEXT NOT NULL DEFAULT 'chưa nêu',
    due_date_iso TEXT,                     -- YYYY-MM-DD (tinh bang code tu ngay hop)
    due_text_raw TEXT NOT NULL DEFAULT 'chưa nêu',
    priority TEXT NOT NULL DEFAULT 'medium' CHECK (priority IN ('high', 'medium', 'low')),
    dependency TEXT,
    evidence_start_ms INTEGER NOT NULL,
    evidence_end_ms INTEGER NOT NULL,
    evidence_quote TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'done', 'cancelled')),
    created_at TEXT NOT NULL
);
CREATE INDEX idx_actions_meeting ON action_items(meeting_id);
CREATE INDEX idx_actions_status_due ON action_items(status, due_date_iso);

CREATE TABLE dictionary_terms (
    id TEXT PRIMARY KEY,
    owner_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    term TEXT NOT NULL,
    pronunciation_hint TEXT,
    category TEXT NOT NULL DEFAULT 'general',
    created_at TEXT NOT NULL,
    UNIQUE (owner_id, term)
);

-- Giu cho dung luong truoc khi cap presigned PUT (chong race condition vuot 95% R2)
CREATE TABLE storage_reservations (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    meeting_id TEXT NOT NULL,
    r2_key TEXT NOT NULL,
    reserved_bytes INTEGER NOT NULL,
    expires_at TEXT NOT NULL,
    committed INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX idx_res_exp ON storage_reservations(expires_at, committed);

-- Dem quota hang ngay (Workers AI neurons, dung luong...)
CREATE TABLE quota_usage (
    bucket_key TEXT PRIMARY KEY,           -- vd: 'cf_neurons:2026-12-29'
    used_value INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL
);

-- Nhat ky truy cap (tu dong don > 90 ngay qua Cron Trigger)
CREATE TABLE access_logs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    actor_user_id TEXT REFERENCES users(id) ON DELETE SET NULL,
    meeting_id TEXT,
    action TEXT NOT NULL,                  -- 'view', 'download_audio', 'edit', 'share', 'delete_hard', 'upload'
    detail_json TEXT,
    created_at TEXT NOT NULL
);
CREATE INDEX idx_logs_created ON access_logs(created_at);

-- FTS5 tim kiem tieng Viet khong dau + đ -> d tren cot search_text da chuan hoa bang JS/TS
CREATE VIRTUAL TABLE meetings_fts USING fts5(
    meeting_id UNINDEXED,
    title_norm,
    body_norm,
    tokenize = 'unicode61 remove_diacritics 2'
);
```

> **Hàm chuẩn hóa bắt buộc (dùng chung ở cả khi ghi D1 và khi nhận query tìm kiếm):**
> ```ts
> export function normalizeViSearch(input: string): string {
>   return input
>     .normalize('NFD')
>     .replace(/[\u0300-\u036f]/g, '')
>     .replace(/đ/g, 'd')
>     .replace(/Đ/g, 'D')
>     .toLowerCase()
>     .replace(/\s+/g, ' ')
>     .trim();
> }
> ```

---

## 5. Cấu trúc R2, Lifecycle & CORS

- **Object Keys (100% UUID, không dấu tiếng Việt):**
  - `meetings/{meetingId}/audio/mic.opus` *(hoặc `.m4a` nếu Giai đoạn 0 xác nhận cần fallback iOS < 18.4)*
  - `meetings/{meetingId}/audio/system.opus`
  - `meetings/{meetingId}/transcript.json` *(chứa cả `words[]`, `vad_time_map`, `mic_active_spans`, `candidates_diff`)*
  - `meetings/{meetingId}/analysis.json`
- **Bucket settings:**
  - Chế độ **Private** (tuyệt đối không bật Public R2.dev domain).
  - **Lifecycle Rule:** `AbortIncompleteMultipartUpload` sau **1 ngày**.
  - **CORS Rule:**
    ```json
    [
      {
        "AllowedOrigins": ["https://<app-name>.<your-subdomain>.workers.dev"],
        "AllowedMethods": ["GET", "PUT", "HEAD"],
        "AllowedHeaders": ["Content-Type", "Range", "If-Match"],
        "ExposeHeaders": ["Content-Length", "Content-Range", "Accept-Ranges", "ETag"],
        "MaxAgeSeconds": 3600
      }
    ]
    ```
- **Ngân sách 10 GB R2 (32 kbps mono):**
  - 1 giờ họp 2 kênh ≈ `28,8 MB` (hoặc ít hơn nhiều nếu mic chỉ mở một phần buổi).
  - Cảnh báo ở **70%** (7 GB), cảnh báo mạnh ở **90%** (9 GB), **chặn cứng upload ở 95%** (9,5 GB) — tính tổng `SUM(meeting_assets.size_bytes)` (bao gồm cả cuộc họp trong Thùng rác) + `SUM(active storage_reservations.reserved_bytes)`.

---

## 6. Schema JSON chuẩn (R2 & LLM Output)

### `transcript.json`
```json
{
  "schema_version": 2,
  "meeting_id": "uuid",
  "duration_ms": 2714000,
  "sample_rate": 16000,
  "mic_active_spans": [{ "start_ms": 0, "end_ms": 912000 }],
  "bookmarks": [{ "at_ms": 760000, "note": "Chot han API key" }],
  "engines_used": ["gipformer_1_5", "gemini_transcribe_1", "groq_whisper_v3"],
  "vad_time_map": {
    "mic": [{ "orig_start_ms": 1240, "orig_end_ms": 8860, "comp_start_ms": 0, "comp_end_ms": 7620 }],
    "system": []
  },
  "speakers": [
    { "id": "ME", "display_name": "Tôi" },
    { "id": "SPK_1", "display_name": "Người 1" }
  ],
  "segments": [
    {
      "seq": 1,
      "channel": "system",
      "speaker_id": "SPK_1",
      "start_ms": 760100,
      "end_ms": 769400,
      "text": "Lùi bàn giao module thanh toán từ mùng 10 sang 17 nhé.",
      "confidence": null,
      "is_uncertain": false,
      "engine_agreement": 0.92,
      "words": [{ "w": "Lùi", "start_ms": 760100, "end_ms": 760350, "confidence": null }]
    }
  ]
}
```

### `analysis.json` (được kiểm tra bằng Zod + code hậu kiểm)
```json
{
  "schema_version": 2,
  "meeting_type": "project",
  "purpose": "Rà soát tiến độ module thanh toán",
  "key_conclusions": [
    { "text": "Lùi bàn giao từ 10/01/2027 sang 17/01/2027 do thiếu API key ngân hàng.", "evidence_start_ms": 760100, "evidence_end_ms": 769400 }
  ],
  "topics": [
    {
      "title": "Tiến độ module thanh toán",
      "discussion": ["Minh báo chưa nhận API key từ ngân hàng", "Lan đề xuất giữ lịch UAT nội bộ"],
      "decisions": [{ "text": "Lùi ngày bàn giao sang 17/01/2027", "evidence_start_ms": 760100, "evidence_end_ms": 769400 }],
      "unresolved": ["Chưa chốt phí cổng thanh toán dự phòng"]
    }
  ],
  "action_items": [
    {
      "title": "Gửi yêu cầu cấp API key ngân hàng",
      "assignee_name": "Minh",
      "due_date_iso": "2026-12-31",
      "due_text_raw": "trước thứ Năm tuần này",
      "priority": "high",
      "dependency": null,
      "evidence_start_ms": 769500,
      "evidence_end_ms": 776200,
      "evidence_quote": "Minh gửi yêu cầu cấp key trước thứ Năm tuần này nhé"
    }
  ],
  "open_questions": [],
  "risks_and_blockers": ["Chậm cấp API key có thể kéo lùi thêm 1 tuần"],
  "next_meeting": { "date_iso": null, "date_text_raw": "chưa nêu" }
}
```

---

## 7. API Endpoints (Cloudflare Worker — `Hono`)

Mọi route trừ `/api/auth/*` và `/api/health` đều bắt buộc session hợp lệ + kiểm tra RBAC (`owner`/`editor`/`viewer`) + ghi `access_logs` cho hành động nhạy cảm:

| Method & Route | Chức năng & Ràng buộc |
|---|---|
| `GET /api/auth/google/start` | Tạo `state` + `code_verifier` (web hoặc desktop loopback `127.0.0.1`), redirect Google (`openid email profile`). |
| `GET /api/auth/google/callback` | Đổi `code` → verify `id_token`, tạo session D1 (cookie `HttpOnly; SameSite=Lax; Secure` cho web hoặc trả one-time code cho desktop). |
| `POST /api/auth/logout` | Xóa session hiện tại trong D1. |
| `GET /api/meetings` | Danh sách cuộc họp user có quyền xem; hỗ trợ `?q=` tìm qua `meetings_fts` + `normalizeViSearch`, lọc thùng rác. |
| `POST /api/meetings` | Tạo bản ghi cuộc họp mới (lưu `is_confidential`, `consent_confirmed_at`, `audio_retention_days`). |
| `POST /api/meetings/:id/upload-url` | Kiểm tra dung lượng `used + reserved + file_size <= 95%` (9,5 GB), tạo row `storage_reservations`, ký presigned PUT URL (TTL 10 phút). |
| `POST /api/meetings/:id/complete` | Kiểm tra object tồn tại trên R2 (`HEAD`), verify kích thước & ghi `meeting_assets` (kèm `sha256` từ client/metadata), đánh dấu `ready`, cập nhật `meetings_fts`. |
| `GET /api/meetings/:id` | Lấy metadata, speakers, segments gọn, analysis, action items. |
| `GET /api/meetings/:id/audio-url?ch=mic\|system` | Check quyền, cấp presigned GET URL (TTL 10 phút), trả `Cache-Control: private, no-store`, ghi `access_logs`. |
| `PATCH /api/meetings/:id/transcript` | Sửa text segment, gộp/tách/đổi tên speaker (`editor`/`owner`), đồng bộ `meetings_fts`. |
| `PATCH /api/meetings/:id/actions/:actionId` | Đánh dấu xong/hủy, sửa hạn/người phụ trách. |
| `POST /api/meetings/:id/share` | Chia sẻ `viewer`/`editor` cho user/group (`owner`). |
| `DELETE /api/meetings/:id` | Xóa mềm vào Thùng rác (`?hard=true` → xóa sạch toàn bộ prefix trên R2 + xóa D1). |
| `DELETE /api/meetings/:id/audio` | Nút xóa nhanh audio ngay sau khi xem lại, vẫn giữ transcript + phân tích (`status = 'audio_purged'`). |
| `POST /api/ai/workers-ai/*` | Proxy Workers AI cho chế độ **Họp mật** — kiểm tra/cộng bộ đếm `cf_neurons:YYYY-MM-DD` (trần an toàn 9.500/10.000), không bật logging AI Gateway. |
| `GET /api/admin/storage` | Dành riêng `role = 'admin'`: xem tổng dung lượng R2/D1, quota Workers AI hôm nay, số lượng cuộc họp/dung lượng theo user (**không đọc nội dung private của user khác**). |
| **Cron Trigger (hàng ngày 00:30 UTC)** | Dọn `sessions` hết hạn, `storage_reservations` quá hạn, `access_logs` > 90 ngày, xóa audio của cuộc họp quá `audio_delete_after`, và xóa cứng mục trong Thùng rác > 30 ngày. |

---

## 8. Danh sách việc bạn phải tự làm (trước khi bắt đầu Giai đoạn 1)

1. **Cloudflare (0đ, cần thẻ để kích hoạt R2):**
   - Tạo/đăng nhập tài khoản Cloudflare → chọn subdomain `*.workers.dev`.
   - Kích hoạt **R2** (nhập thẻ xác minh — gói Always Free 10 GB/tháng miễn phí) → tạo 1 bucket private (vd: `rtmeeting-private`).
   - Đặt **Lifecycle Rule** trên bucket: *Abort incomplete multipart uploads after 1 day*.
   - Tạo **R2 API Token** quyền *Object Read & Write* **chỉ** cho bucket `rtmeeting-private` → cất riêng `Access Key ID` và `Secret Access Key` (không gửi vào chat, sẽ nạp bằng `wrangler secret put` khi tới Giai đoạn 4).
   - *(Lưu ý Workers AI:)* Không bật AI Gateway logging/caching cho đường Họp mật.
2. **Google Cloud Console (OAuth đăng nhập — 0đ, không cần thẻ):**
   - Tạo Project → **OAuth consent screen** (External, phạm vi chỉ `openid`, `email`, `profile`).
   - Chế độ: **Testing** (thêm email của bạn & người muốn chia sẻ vào *Test users*) **hoặc** **In Production** (nếu muốn ai được chia sẻ không cần thêm tay — chấp nhận bấm qua cảnh báo *"App isn't verified"*).
   - Tạo 2 credentials (hoặc 1 Web + 1 Desktop):
     - Web OAuth Client: Redirect URI = `https://<app-name>.<your-subdomain>.workers.dev/api/auth/google/callback`.
     - Desktop PKCE: dùng cùng Worker `/api/auth/google/start?client=desktop` (hoặc loopback `http://127.0.0.1` — sẽ chốt ở Giai đoạn 4 để bạn không cần quản lý Client Secret trong app Windows).
3. **Google AI Studio (API key Gemini — 0đ, không gắn billing):**
   - Tạo API key mới trong project **chưa liên kết billing** (đảm bảo tuyệt đối 0đ).
   - Mở `https://aistudio.google.com/rate-limit`, **chụp lại quota RPM / TPM / RPD** của `gemini-transcribe-1`, `gemini-helium`, và dòng Flash / Flash-Lite hiện có trên tài khoản bạn.
4. **Groq Console (API key — 0đ, không gắn billing):**
   - Tạo API key miễn phí.
   - Vào **Data Controls → bật Zero Data Retention** (để tắt cả log lỗi/lạm dụng 30 ngày).
   - Vào **Settings → Limits**, chụp lại quota thực tế của `whisper-large-v3` và `openai/gpt-oss-120b`.
5. **Môi trường phát triển & mẫu kiểm chứng trên máy Windows:**
   - Cài **.NET 10 SDK** và **Node.js LTS** (`npm`/`pnpm`).
   - Chuẩn bị **5–10 đoạn họp thật** ngắn (đã sửa tay transcript để chạy đánh giá WER) — trong đó có **ít nhất 1 đoạn 2 giọng nữ nói trong cùng phòng** (để test diarization ở Giai đoạn 2). *(Giữ trong `eval/` local, không commit lên GitHub.)*
   - Ghi chú phiên bản **iOS** (nếu có dùng iPhone/iPad) để biết có máy nào `< iOS 18.4` hay không.

---

## 9. Điểm kiểm chứng ngay ở Giai đoạn 0 (1–2 ngày)

Trước khi build kiến trúc đầy đủ, tôi sẽ viết các spike nhỏ kiểm chứng live trên máy thật của bạn:
1. `Process Loopback` trên Windows thực tế với Teams / Zalo / Google Meet (Chrome/Edge) + test fallback sang System Loopback khi PID con sai hoặc Windows Build `< 20348`.
2. Windows Toast có 4 nút bấm từ app WPF unpackaged (`Microsoft.Windows.AppNotifications`).
3. Phát & tua thử 1 file `Ogg Opus 32 kbps` trên mọi thiết bị điện thoại/máy tính bạn hay dùng (nếu có máy iOS `< 18.4`, chốt fallback `M4A/AAC`).
4. Đo RAM/CPU/thời gian thực tế của `Gipformer 1.5` chạy trong tiến trình con Efficiency Mode (tối đa 2 luồng) rồi thoát tiến trình.
5. Kiểm tra số liệu `limits.config.json` khớp ảnh chụp dashboard Google AI Studio & Groq Console của bạn.
