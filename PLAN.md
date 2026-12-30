# Kế hoạch thiết kế (v2) — Ứng dụng ghi âm, phiên âm & phân tích cuộc họp cá nhân

> **Phạm vi:** Sử dụng **cá nhân, phi thương mại** (1 người dùng chính, có thể chia sẻ riêng lẻ từng cuộc họp cho người khác khi cần).
> **Trạng thái:** Đã chốt 4 lựa chọn nền tảng (R2 ngắn hạn, đa thiết bị, đa dạng app họp/tai nghe–loa ngoài, `*.workers.dev`). Xem thiết kế chi tiết, schema D1/R2/JSON và checklist tự làm tại [ARCHITECTURE.md](./ARCHITECTURE.md). **Chưa viết code** — chờ duyệt kiến trúc để vào Giai đoạn 0.

---

## Thay đổi chính so với bản v1

1. **Làm rõ license cho dùng cá nhân:** `Gipformer 1.5 68M` (`CC BY-NC 4.0`, **không phải MIT**) và `ChunkFormer` (`CC BY-NC 4.0`) hợp lệ cho mục đích cá nhân phi thương mại; vẫn giữ `Gipformer 1.0` (`MIT`) trong cấu hình để đổi ngay nếu sau này dùng thương mại.
2. **Sửa xung đột "0 đồng" của Cloudflare R2:** Ghi rõ bật R2 Always Free (10 GB) **bắt buộc gắn thẻ tín dụng** và không có hard cap; bổ sung interface `IBlobStorage` và phương án dự phòng không thẻ (Google Drive cá nhân / local).
3. **Tính lại ngân sách "Họp mật" dùng chung 10.000 Neurons/ngày:** Tách rõ chi phí STT + LLM 3 bước trên Cloudflare Workers AI, ưu tiên `qwen3-30b-a3b-fp8` cho bước trích xuất để không cạn quota trong 1 buổi họp.
4. **Cập nhật hạn mức & giới hạn thật của Gemini và Groq:** Bổ sung `100.000 TPM` của `gemini-transcribe-1` (32 token/giây, không trả float confidence), ~20 RPD của Gemini 3.x Flash + fallback `flash-lite`, giới hạn **25 MB/file & tối thiểu 10 giây/request** của Groq Whisper, và giới hạn `segments[]/VTT` (không có word timestamps) của Workers AI Whisper Turbo.
5. **Khắc phục rò RAM native của ONNX Runtime:** Tách xử lý sau họp (`sherpa-onnx`, nén Opus, lọc trùng loa ngoài) sang **tiến trình con độc lập** (`RTMeeting.Worker.exe`) — chạy xong thoát tiến trình để Windows thu hồi 100% RAM.
6. **Vá lỗi diarization, VAD, tiếng Việt và OAuth:** Chồng lấp 1–2 phút giữa các chunk 12–13 phút cho Gemini; bảng `vad_time_map`; nén FLAC khi gửi cloud; cột phụ `search_text` để đổi `đ/Đ → d/D` (SQLite FTS5 `remove_diacritics 2` không tự đổi `đ`); lọc trùng loa ngoài kết hợp tương quan độ trễ 0–300 ms + trùng từ; tự quản lý session trong D1 (chỉ xin `openid email profile`, không dùng Google refresh token nên bỏ hẳn bẫy hết hạn 7 ngày); xuất DOCX/PDF phía trình duyệt.
7. **Thêm Giai đoạn 0 (Spike rủi ro 1–2 ngày):** Kiểm chứng Process Loopback, Toast nút bấm, phát Ogg Opus trên điện thoại thật, và chụp quota thật trước khi xây hệ thống.

---

## 1. Vai trò và mục tiêu

Xây một ứng dụng Windows (chạy nền ở khay hệ thống, có cửa sổ quản lý) và một web app trên Cloudflare, để:
1. Nhận ra khi máy đang có người nói chuyện trong cuộc họp và hỏi tôi có muốn ghi âm không.
2. Phiên âm tiếng Việt (ưu tiên) và tiếng Anh, kể cả câu trộn hai thứ tiếng, chính xác nhất có thể.
3. Phân tích cuộc họp cụ thể: nội dung chính, quyết định, việc của từng người, bước tiếp theo.
4. Lưu trên Cloudflare, xem lại trên web (máy tính và điện thoại), có tài khoản và phân quyền khi muốn chia sẻ từng cuộc họp.

---

## 2. Ràng buộc bắt buộc

- **Chi phí 0 đồng:** Không dùng dịch vụ chỉ cho credit dùng thử, không bật gói trả phí. App tự dừng gọi dịch vụ trước khi vượt hạn mức miễn phí.
  - *Lưu ý bắt buộc về R2:* Cloudflare R2 có gói Always Free (10 GB/tháng, 1M Class A, 10M Class B, \$0 egress) nhưng **khi kích hoạt bắt buộc gắn thẻ tín dụng** và **không có hard cap** (vượt hạn mức tự tính tiền, quanh \$0,0185/GB-tháng theo tài liệu mới nhất). Xem biện pháp chặn cứng ở Mục 7 và phương án không thẻ ở Mục 10.
- **Kiểm chứng tài liệu trước khi code:** Trước Giai đoạn 1, đối chiếu trực tiếp quota thực tế trên Google AI Studio (`aistudio.google.com/rate-limit`), Groq Console (`console.groq.com/settings/limits`) và Cloudflare Dashboard. Mọi giới hạn đều đưa vào file cấu hình, không hardcode trong code.
- **Kiến trúc plugin qua interface:** Mọi engine STT, diarization, LLM và storage (`IBlobStorage`) nằm sau interface chung, đổi được bằng cấu hình. Khi gặp `HTTP 429` (trừ khi đang bật "Họp mật"), tự chuyển sang nguồn kế tiếp theo đúng quota thực tế và **không mất dữ liệu**.
- **Trung thực:** Không dùng dữ liệu giả, không làm chức năng cho có. Phần nào chưa làm được hoặc chưa kiểm chứng trên dữ liệu thật thì nói rõ.
- **Bảo mật key:** Không nhúng API key hay khóa R2 vào app. Key của người dùng lưu bằng Windows Credential Manager hoặc DPAPI. Secret cloud chỉ đặt trong Cloudflare Workers Secrets.
- **Hạn chế lưu local:** Chỉ giữ file tạm đến khi upload xong và đối chiếu **SHA-256** khớp với metadata lưu trên server (không dựa vào ETag multipart của R2). Tên file tạm dùng **UUID** để tránh lỗi đường dẫn dài/Unicode tiếng Việt trên Windows.
- **Nhẹ máy khi họp:** Trong lúc họp chỉ ghi âm và phát hiện tiếng nói, **không phiên âm**. Phiên âm và phân tích làm sau, chủ yếu bằng API cloud.
- **Ngân sách tài nguyên (phải đo và báo cáo thực tế):**
  - Khi chờ: CPU `< 1%`, RAM `< 150 MB`, không dùng GPU.
  - Khi ghi: CPU `< 5%`, RAM `< 300 MB`, không dùng GPU.
  - *Cách đảm bảo ngân sách:* Resident tray process dùng `Workstation GC`, message loop nhẹ (`NotifyIcon`); **chỉ khởi tạo cửa sổ WPF khi mở và `Close()` hẳn khi đóng** (không chỉ `Hide()`).
- **Xử lý sau họp cô lập tiến trình:** Chạy trong **tiến trình con độc lập** (`RTMeeting.Worker.exe`), bật **Efficiency Mode** (`SetProcessInformation` / `ProcessPowerThrottling`), giới hạn tối đa **2 luồng CPU**, tạm dừng khi dùng pin hoặc có cuộc họp mới. Xử lý xong thì **thoát tiến trình** để Windows thu hồi 100% RAM (tránh rò bộ nhớ native của ONNX Runtime làm vỡ ngưỡng 150 MB).
- **Giao diện tối giản:** Chỉ dùng tiếng Việt tự nhiên, ngắn gọn cho người dùng cuối; không đưa tên model, hạ tầng API, tham số kỹ thuật hay thông báo fallback lên UI (mọi telemetry kỹ thuật chỉ ghi vào log nội bộ/console).

---

## 3. Công nghệ đề xuất

- **Desktop (Windows):**
  - `C# .NET 10` (LTS) — tiến trình khay hệ thống gọn nhẹ + cửa sổ quản lý `WPF` (tạo theo nhu cầu) + tiến trình con `RTMeeting.Worker.exe`.
  - `NAudio` (WASAPI) + **COM interop tự viết** cho `VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK` (do NAudio chưa bọc sẵn API này).
  - `Concentus` + `Concentus.Oggfile` (thuần C#, không cần DLL native) để mã hóa `Ogg Opus` 32 kbps mono.
  - `Microsoft.Windows.AppNotifications` (Windows App SDK) hoặc COM activator + AppUserModelID để các nút bấm trên thông báo Windows hoạt động ổn định từ app unpackaged.
  - `sherpa-onnx` (NuGet) cho Silero VAD, phiên âm tiếng Việt (`Gipformer`), và phân người nói (`pyannote` segmentation + `3D-Speaker CAM++` hoặc `ERes2Net`).
  - `Whisper.net` chỉ dùng nếu người dùng chủ động bật tùy chọn Whisper cục bộ.
  - Hàng đợi upload bền vững local: SQLite nhẹ (`Microsoft.Data.Sqlite`) hoặc JSON ghi atomic.
- **Cloud & Web:**
  - `Cloudflare Workers` (TypeScript, `Hono`) — miễn phí 100k req/ngày, **10 ms CPU/req** (Web Crypto RS256 / HMAC SigV4 nằm gọn trong giới hạn).
  - `Cloudflare D1` (SQLite) — 500 MB/DB, 5 GB tổng, 5M row reads/ngày, 100k writes/ngày.
  - `Cloudflare R2` (qua `IBlobStorage`) — 10 GB/tháng miễn phí *(xem phương án không thẻ ở Mục 10)*.
  - `React + Vite` phục vụ qua Workers static assets.
  - Xuất `DOCX`/`PDF` **100% ở phía trình duyệt** (nhúng font tiếng Việt như Noto Sans hoặc Be Vietnam Pro).

---

## 4. Phát hiện và ghi âm

- **Phát hiện 2 tầng nhẹ máy:**
  - Tầng (a): lắng nghe sự kiện `IAudioSessionManager2` / `IAudioSessionEvents` trên capture endpoint (**tuyệt đối không mở capture stream** để Windows không báo app đang dùng micro); có thể dùng registry `CapabilityAccessManager\ConsentStore\microphone` làm tín hiệu phụ. Allowlist/blocklist theo app để nhạc, video không kích hoạt.
  - Tầng (b): chỉ khi phát hiện app họp trong allowlist mới chạy Silero VAD; có tiếng người vài giây liên tục thì hiện thông báo Windows.
- **Họp trực tiếp không dùng app âm thanh:** bấm ghi tay từ khay hệ thống/phím tắt, hoặc bật tùy chọn nghe micro liên tục (mặc định **tắt**).
- **Thông báo Windows:** các nút **Ghi cả micro** / **Chỉ ghi âm thanh máy** / **Bỏ qua** / **Không hỏi cho app này**. Mặc định không tự ghi; có tùy chọn tự ghi.
- **Công tắc micro:** bật/tắt giữa chừng từ khay hệ thống hoặc phím tắt, luôn hiện trạng thái rõ ràng; nhớ theo từng app, có đặt mặc định.
  - Tắt micro nghĩa là **đóng hẳn `WasapiCapture`** (không thu rồi bỏ), kể cả cho VAD và bộ đệm.
  - Chọn "Chỉ ghi âm thanh máy" sẽ xóa luôn phần micro đang có trong bộ đệm.
  - Nút tắt tiếng trong Teams/Zoom không làm app ngừng thu micro.
  - Gắn **mốc thời gian đơn điệu (`Stopwatch`/QPC)** cho từng đoạn 5 phút và lưu danh sách `mic_active_spans` để bật/tắt giữa chừng không làm lệch thời gian giữa hai kênh.
- **Bộ đệm RAM 60 giây:** lưu **16 kHz mono int16** (~1,9 MB/kênh, ~3,8 MB cho 2 kênh) để không mất phần đầu; xóa ngay nếu từ chối; tắt được.
- **Ghi hai kênh riêng:** micro (tôi, khi đang bật) và âm thanh máy (người khác).
  - Ưu tiên **Process Loopback** (`VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK`, yêu cầu **Windows 10 Build 20348+ / Windows 11**) với `INCLUDE_TARGET_PROCESS_TREE` cho app đa tiến trình (Chrome/Edge, Teams WebView2, Zalo Electron).
  - **Cơ chế tự cứu:** kiểm tra năng lượng PCM trong 2–3 giây đầu; nếu bằng 0 trong khi session của app vẫn phát tiếng → tự fallback sang system loopback toàn hệ thống và báo nhẹ cho người dùng.
- **Loại câu trùng khi dùng loa ngoài (ở bước xử lý sau họp):** kết hợp **tương quan năng lượng có độ trễ dương 0–300 ms** (giọng ở kênh loopback luôn đến trước tiếng vọng trên kênh micro với biên độ nhỏ hơn) **+** độ trùng từ (`token overlap`). Chỉ loại đoạn trùng khi thỏa cả hai điều kiện, tránh xóa nhầm khi tôi nói chen (*"ừ, đúng rồi"*).
- **Giám sát chất lượng lúc ghi:** thanh mức âm (chỉ vẽ khi cửa sổ đang mở); cảnh báo micro câm hoặc quá nhỏ khi đang bật, vỡ tiếng (clipping), và **thiết bị âm thanh bị đổi giữa chừng** (rút tai nghe/đổi loa → tự kết nối lại endpoint).
- **Lưu theo đoạn 5 phút:** mỗi kênh ghi `16 kHz int16 WAV` tạm bằng tên UUID (~115 MB/giờ/kênh) để crash không mất cả buổi. Khi kết thúc bình thường, tiến trình con ghép thành 1 file/kênh và nén `Ogg Opus 32 kbps mono` (giữ tần số ≥ 16 kHz để không mất formant 3–7 kHz của giọng nữ; ~14,4 MB/giờ/kênh ≈ **~347 giờ họp 2 kênh** trong 10 GB R2). Đề nghị dừng khi im lặng lâu hoặc app họp nhả micro.
- **Phím tắt đánh dấu** khoảnh khắc quan trọng (lưu kèm offset thời gian chính xác).

---

## 5. Phiên âm bằng nhiều model & Phân người nói

Dùng ít nhất 3 nguồn (chế độ **Họp mật**: chỉ Workers AI và Gipformer):

| Nguồn | Vai trò | Hạn mức miễn phí (theo tài liệu 12/2026) | License / Chính sách dữ liệu |
|---|---|---|---|
| **Gipformer 1.5 68M** (chạy trong worker cục bộ) | Tiếng Việt, thuật ngữ chuyên ngành (Công nghệ, Tài chính...), offline | Không giới hạn | **`CC BY-NC 4.0`** (hợp lệ dùng cá nhân phi thương mại; *đổi sang v1.0 MIT nếu sau này dùng thương mại*) |
| **Gemini Transcribe 1** (`gemini-transcribe-1`) | Câu trộn Việt–Anh, phân người nói (≤ 8 người, ≤ 15 phút, chế độ `VERBATIM`) | 30 RPM, 300 RPD, **100.000 TPM** (audio 32 tok/s = 1.920 tok/phút) | Google dùng dữ liệu gói free để cải thiện sản phẩm; **không trả confidence float từng từ** |
| **Whisper large-v3** (Groq) | Tiếng Anh, đối chiếu (`verbose_json`) | 10 RPM, 100 RPD, **1.800 ASH (30 phút/giờ)**, **7.200 ASD (2 giờ/ngày)**; max **25 MB/file**, min **10 giây/request** | Mặc định không train, không lưu (log lỗi/lạm dụng ≤ 30 ngày; bật **Zero Data Retention** trong Console) |
| **Whisper large-v3-turbo** (Cloudflare Workers AI) | Dự phòng, Họp mật | **46,63 Neurons/phút** → tối đa ~214 phút/ngày (~3,57 giờ) **nếu dồn 100% bể 10.000 Neurons/ngày** | Không giữ dữ liệu, không train; trả `segments[]`/`vtt` (**không có mảng word timestamps**) |

Tùy chọn thêm (mặc định tắt cho nhẹ máy): `PhoWhisper`, `ChunkFormer` (`CC BY-NC 4.0`, hợp lệ dùng cá nhân).

### Quy trình xử lý sau họp
1. **Cắt im lặng bằng VAD + lưu `vad_time_map`:** chèn đệm 300–500 ms trước/sau mỗi đoạn nói và gộp khoảng im < 0,8s để không cụt phụ âm cuối tiếng Việt. **Bắt buộc lưu `vad_time_map`** để ánh xạ ngược mọi mốc thời gian từ engine cloud về trục thời gian thật của audio trên R2.
   - Gom các đoạn nói sau VAD thành **chunk 3–5 phút** trước khi gửi Groq (tránh phí tối thiểu 10 giây/request và vượt 25 MB).
   - Nén **FLAC** (lossless, nhẹ hơn WAV ~50%) khi gửi cloud; lưu dài hạn bằng **Ogg Opus 32 kbps mono**.
2. **Chuẩn hóa đầu ra về schema chung:** `segments[]`, `words[]` (nếu có), `confidence?` (nullable — vì Gemini không trả điểm tin cậy từng từ), `vad_time_map`.
3. **Căn chỉnh & trọng tài tiết kiệm token:**
   - Khi có engine chỉ trả `segments[]` (như Workers AI Whisper Turbo), tự fallback sang căn chỉnh cấp đoạn thay vì ép cấp từ.
   - Chuẩn hóa chữ thường, dấu câu, số trước khi diff. Chỗ giống nhau thì giữ.
   - Chỉ gửi các cửa sổ từ khác nhau mang nghĩa (kèm ±5 từ ngữ cảnh) gộp **1–2 request/cuộc họp** cho LLM chọn trong tập ứng viên có sẵn. **Validate bằng code:** nếu LLM trả từ nằm ngoài tập ứng viên → từ chối và đánh dấu `uncertain` để tôi nghe lại.
4. **Lọc ảo giác:** loại bỏ câu mẫu (*"Hãy subscribe cho kênh..."*, *"Cảm ơn các bạn đã theo dõi..."*) khi chỉ 1 engine nghe thấy hoặc nằm ở đoạn năng lượng thấp/im lặng.
5. **Từ điển riêng:** tên người, sản phẩm, chữ viết tắt, thuật ngữ tiếng Anh (truyền vào Custom Vocabulary biasing của `gemini-transcribe-1` — tối đa 1.000 mục — prompt hint cho Whisper và đưa vào bước trọng tài).
6. **Phân người nói (Diarization):**
   - Kênh micro (khi bật) = **Tôi**.
   - Kênh âm thanh máy: ưu tiên diarization của `gemini-transcribe-1` (`VERBATIM`). Nếu dài > 15 phút thì cắt **≤ 12–13 phút kèm đoạn chồng lấp 1–2 phút** làm mỏ neo ghép nhãn giữa các chunk (tránh trôi "Người 1" → "Người 4").
   - Khi hết quota hoặc **Họp mật**: chạy `sherpa-onnx` **1 lượt duy nhất** (khi ≤ 30 phút) trong tiến trình con riêng với segmentation `pyannote` (~6 MB) + speaker embedding đa ngôn ngữ/châu Á (`3D-Speaker CAM++` ~28 MB hoặc `ERes2Net` ~58 MB). Không cắt khối cố định 4 giây.
   - Giữ nhãn `uncertain` cho đoạn chồng lời hoặc giọng quá gần nhau (đặc biệt 2 giọng nữ cùng phòng). Trên web cho phép **1-click sửa**: đổi tên "Người 1 → Minh", gộp 2 người, tách 1 đoạn sang người mới, đổi người nói của 1 câu.

### Đo kiểm bắt buộc trước khi bật mặc định
- **Cổng WER:** 5–10 đoạn họp thật đã sửa tay (chuẩn hóa số, dấu câu). Tính WER cho từng engine và bản kết hợp — **chỉ dùng bản kết hợp nếu tốt hơn engine đơn tốt nhất**.
- **Cổng Diarization (5 ca trên audio họp thật cùng phòng, đặc biệt có 2 giọng nữ):** (1) nam/nữ không đảo, (2) 2 người ≠ 1 giọng, (3) 1 người ≠ 2 giọng, (4) giọng gần nhau cùng giới được tách hoặc gắn `uncertain`, (5) đổi lượt nói nhanh không trôi nhãn.

---

## 6. Phân tích cuộc họp

- **Đầu vào:** transcript có tên người nói + mốc thời gian, `meeting_date` (múi giờ `Asia/Ho_Chi_Minh`), loại họp, người dự, việc còn dở từ cuộc trước (nếu có).
- **Đầu ra JSON theo schema (kiểm tra bằng Zod/JSON Schema):**
  - Mục đích và kết luận chính (tối đa 5 ý).
  - Từng chủ đề: bàn gì, ai nêu ý gì, quyết định, điểm chưa thống nhất.
  - Action items: việc, người phụ trách, hạn (ISO + nguyên văn), ưu tiên, phụ thuộc, `evidence_timestamp`.
  - Việc theo từng thành viên (kể cả việc người khác giao cho tôi nhận theo tên khi tôi tắt micro).
  - Câu hỏi còn mở, rủi ro, vướng mắc, lịch họp sau.
- **Quy tắc chống chung chung + hậu kiểm bằng code:**
  - Mỗi ý phải cụ thể: ai, việc gì, con số, ngày.
  - Không ai nhận / không nêu hạn thì ghi **"chưa nêu"**, không đoán.
  - **Code hậu kiểm bắt buộc (không tin hoàn toàn LLM):**
    - Mọi `evidence_timestamp` phải nằm trong `[0, duration]` và đoạn transcript tại mốc đó phải thực sự chứa tên/từ khóa liên quan; không đạt thì gắn cờ hoặc loại bỏ.
    - Đổi ngày tương đối (*"thứ Sáu tuần sau"*) bằng **code** dựa trên `meeting_date` + `Asia/Ho_Chi_Minh`, giữ cả cụm nguyên văn.
  - Chạy **3 bước:** trích từng đoạn → tổng hợp → một model khác đối chiếu từng mục với transcript.
  - Mẫu prompt riêng cho: giao ban, dự án, khách hàng, 1-1, brainstorm.
- **Chuẩn chất lượng:**
  - Không đạt: *"Nhóm thảo luận tiến độ và thống nhất cần đẩy nhanh."*
  - Đạt: *"[00:12:40] Lùi bàn giao module thanh toán từ 10/01 sang 17/01 vì chưa có API key ngân hàng. Minh gửi yêu cầu cấp key trước 31/12."*

### Lựa chọn model & ngân sách thực tế
- **Họp thường (ưu tiên tiết kiệm RPD):**
  - Primary: Gemini bản miễn phí (`gemini-helium` hoặc Flash; lưu ý `gemini-3.x-flash` free quanh **~5 RPM / ~20 RPD** nên cần tự điều tiết và fallback sang `flash-lite` ~500 RPD khi chạm giới hạn).
  - Fallback: `openai/gpt-oss-120b` qua Groq (**10 RPM, 100 RPD, 8.000 TPM, 200.000 TPD** → chia nhỏ transcript ~1.200–1.500 từ tiếng Việt/chunk + throttle theo `retry-after`).
- **Họp mật (chỉ Cloudflare Workers AI — bể chung 10.000 Neurons/ngày với Whisper):**
  - *Bài toán mẫu 1 cuộc họp 60 phút, 2 kênh chưa cắt im lặng:* ~5.596 Neurons cho STT + ~429–2.705 Neurons cho phân tích 3 bước tùy model (**~60%–83% quota ngày** nếu chưa lọc VAD!).
  - **Tối ưu:** bắt buộc cắt im lặng VAD trước khi gửi STT; dùng `@cf/qwen/qwen3-30b-a3b-fp8` (~4.636 in / ~30.455 out Neurons/M) cho bước trích từng đoạn, dùng `@cf/openai/gpt-oss-120b` (31.818 / 68.182) cho bước tổng hợp và đối chiếu (tránh `llama-3.3-70b` vì output tốn 204.805 Neurons/M).
  - Hết 10.000 Neurons/ngày → **xếp hàng chờ reset `00:00 UTC`**, **tuyệt đối không** fallback sang Gemini hay Groq khi đang bật "Họp mật".
- **Hoàn toàn trên máy (tùy chọn, tắt mặc định):** Ollama cục bộ.

---

## 7. Cloud và web

- **Upload trực tiếp & hàng đợi offline:** desktop xin presigned PUT URL (TTL 5–10 phút, kèm giới hạn dung lượng) từ Worker để upload thẳng lên R2 (qua `IBlobStorage`), có hàng đợi retry khi mất mạng. Chỉ xóa file tạm sau khi đối chiếu **SHA-256** (lưu trong D1/custom metadata).
- **Lưu trữ & Schema logic:**
  - `R2`: audio (`Ogg Opus 32 kbps` mono mỗi kênh, sau khi ghép), transcript JSON, bản phân tích JSON. Key dạng UUID: `meetings/{meetingId}/audio/{channel}.opus` (chunks tạm: `.../chunks/{channel}_{seq}.wav`/`.opus`).
  - `D1`: `users`, `groups`, `meetings`, `meeting_permissions`, `action_items`, `speakers`, `dictionary`, `access_logs` (tự dọn sau 90 ngày để D1 không phình quá 500 MB), `storage_reservations`, và bảng **FTS5 trên cột phụ `search_text`** (chuẩn hóa `NFD` + bỏ dấu tổ hợp + **chủ động đổi `đ/Đ → d/D`**).
- **Đăng nhập Google OAuth:**
  - Không tự lưu mật khẩu (Worker free chỉ có 10 ms CPU/req).
  - **Lưu trữ & xóa nhanh:** Mặc định gợi ý tự xóa audio sau **30 ngày** (giữ lại transcript + bản phân tích, cấu hình được) và có nút xóa nhanh 1 chạm ngay sau khi xem lại.
  - **Không cần Google refresh token:** Vì chỉ xin quyền định danh cơ bản (`openid email profile`), Worker tự phát hành session riêng lưu trong D1 (hết hạn trượt 30 ngày, thu hồi được ngay) → tránh hoàn toàn bẫy refresh token Google hết hạn sau 7 ngày. Do `*.workers.dev` không thể xác minh DNS với Google, dùng **Testing mode** (thêm email cá nhân vào *Test users*) hoặc **In Production** (bấm qua cảnh báo *"App isn't verified"* lần đầu).
  - **Audio đa thiết bị (iOS Safari):** `Ogg Opus` được hỗ trợ native từ **iOS Safari 18.4+** (đầu 2025). Kiểm tra thực tế ở Giai đoạn 0 xem có thiết bị iOS `< 18.4` cần fallback (`M4A/AAC`) hay không.
  - Desktop đăng nhập qua trình duyệt (`PKCE` + loopback `http://127.0.0.1:<port>`), đổi code thông qua Worker để cấp session chung trong D1 (không nhúng Client Secret vào app).
- **Quyền & bảo mật API:**
  - Mặc định mọi cuộc họp là `private` (của riêng tôi). Hỗ trợ `owner / editor / viewer` và chia sẻ cho người/nhóm khi cần.
  - Worker kiểm tra quyền trên **mọi request**, kể cả khi cấp presigned GET URL (TTL 5–15 phút, `Cache-Control: private, no-store`).
  - Admin chỉ xem metadata/dung lượng/lượt truy cập (không mặc định mở nội dung `private` của người dùng khác nếu có chia sẻ).
- **Web (máy tính & điện thoại):**
  - Danh sách cuộc họp, tìm kiếm tiếng Việt không dấu (khớp cả `đ ↔ d`).
  - Nghe audio đồng bộ với transcript (R2 cấu hình `HTTP 206 Range` + CORS chuẩn), tua mượt.
  - Sửa transcript, 1-click sửa/gộp/tách người nói, bảng action items, chia sẻ, thùng rác.
  - Xuất **Word (`.docx`) / PDF** ngay trên trình duyệt (nhúng font tiếng Việt đầy đủ dấu).
- **Phòng thủ hạn mức miễn phí:**
  - **R2 (10 GB):** Lifecycle Rule `AbortIncompleteMultipartUpload` sau 24 giờ; bảng `storage_reservations` trong D1 giữ chỗ trước khi cấp presigned PUT (tránh race condition); tính cả **Thùng rác** vào dung lượng. Cảnh báo ở **70%** và **90%**, **chặn cứng upload ở 95%**. Tùy chọn tự xóa audio sau `N` ngày nhưng giữ văn bản.
  - **D1 (500 MB/DB):** theo dõi kích thước bảng và dọn log truy cập định kỳ.

---

## 8. Riêng tư và pháp lý

- **Nhắc xin phép:** Trước khi ghi, nhắc xin phép người dự; có sẵn mẫu câu để dán nhanh vào khung chat; lưu lại mốc thời gian và xác nhận đã thông báo.
- **Công tắc "Họp mật":** Chặn tuyệt đối gửi dữ liệu sang Gemini và Groq; chỉ dùng Workers AI trong chính tài khoản Cloudflare của tôi + Gipformer cục bộ (hoặc tùy chọn chỉ xử lý 100% trên máy bằng Ollama).
- **Ranh giới sinh trắc học:** Đổi "Người 1 → Minh" trong phạm vi 1 cuộc họp chỉ là nhãn tạm (không phải sinh trắc học). Tính năng lưu voiceprint để tự nhận người xuyên suốt nhiều cuộc họp là xử lý dữ liệu sinh trắc học → **mặc định tắt**, không lưu embedding ra ngoài cuộc họp.
- **Xóa hẳn (hard delete):** Xóa sạch bản ghi trong D1 **và** duyệt hết pagination để xóa toàn bộ object/chunk của cuộc họp đó trên R2.
- **Lưu ý dữ liệu cá nhân (Việt Nam):** Khi ghi âm giọng nói của người khác và gửi qua gói miễn phí (Gemini/Groq đặt máy chủ ngoài Việt Nam), cần tự cân nhắc mức độ nhạy cảm và bật cờ "Họp mật" khi cần.

---

## 9. Lộ trình thực hiện & tiêu chí nghiệm thu

Chờ bạn duyệt xong 4 điểm xác nhận ở Mục 10 thì triển khai tuần tự; mỗi giai đoạn phải chạy thật và đạt tiêu chí mới sang bước kế tiếp:

- **Giai đoạn 0 — Thử rủi ro sớm (1–2 ngày):**
  1. Test `Process Loopback` với Teams / Zalo / Google Meet (Chrome/Edge) ngay trên máy bạn; kiểm chứng fallback system loopback.
  2. Test Windows Toast có nút bấm từ app WPF unpackaged.
  3. Test phát và tua file `Ogg Opus 32 kbps` trên đúng điện thoại bạn dùng (nếu lỗi trên iOS Safari thì chốt WebM/Opus hoặc AAC/M4A ngay).
  4. Chụp lại quota thật từ AI Studio, Groq Console và Cloudflare Dashboard; ghi cấu hình `limits.json`.
  5. Chạy thử 1 đoạn họp thật ngắn qua `Gipformer 1.5` trong tiến trình con Efficiency Mode để xác nhận RAM/CPU thực tế.
- **Giai đoạn 1 — Ghi âm (Windows):**
  - Thông báo hiện trong 10 giây sau khi có tiếng người ở app họp.
  - Nghe lại rõ cả hai kênh; bật/tắt micro giữa chừng không lệch thời gian; khi tắt micro Windows không báo app đang dùng micro.
  - Tắt app đột ngột vẫn còn các đoạn 5 phút đã ghi; rút tai nghe/đổi thiết bị giữa chừng tự kết nối lại không crash.
  - Đo thực tế đạt ngân sách Mục 2 (chờ `< 1%` CPU / `< 150 MB` RAM; ghi `< 5%` CPU / `< 300 MB` RAM; 0% GPU).
- **Giai đoạn 2 — Phiên âm & Diarization:**
  - Có bảng WER của từng engine (`Gipformer 1.5`, `Gemini Transcribe 1`, `Groq Whisper v3`, `Workers AI Whisper Turbo`) và bản kết hợp trên 5–10 đoạn họp thật.
  - Đạt kiểm tra 5 ca Diarization (đặc biệt 2 giọng nữ cùng phòng).
- **Giai đoạn 3 — Phân tích cuộc họp:**
  - 100% action items dẫn đúng đoạn trong transcript (vượt validator bằng code); ngày tương đối đổi đúng.
  - Đo thực tế tổng Neurons tiêu tốn cho 1 cuộc "Họp mật" trên Workers AI.
- **Giai đoạn 4 — Cloud & tài khoản:**
  - Test chứng minh user A không đọc hay tải được cuộc họp/audio của user B (kể cả presigned URL cũ/hết hạn).
  - Test giữ chỗ chặn upload ở 95% R2, đối chiếu SHA-256, hàng đợi offline và xóa hẳn sạch cả R2 lẫn D1.
- **Giai đoạn 5 — Web app:**
  - Xem, nghe đồng bộ, tìm không dấu (cả `đ→d`), sửa transcript/người nói, bảng action items, chia sẻ, xuất DOCX/PDF tiếng Việt mượt trên cả máy tính và điện thoại.
  - Console và Network không có lỗi ứng dụng.
- **Giai đoạn 6 — Đóng gói & tài liệu:**
  - Bộ cài Windows gọn nhẹ + `README.md` tiếng Việt từng bước (Cloudflare, R2 lifecycle rule, Google OAuth *In Production*, API keys, bật Groq Zero Data Retention).

---

## 10. Để sau bản đầu (Out of scope v1)

- Phụ đề trực tiếp (tốn máy, mặc định tắt).
- Hỏi đáp trên toàn bộ kho họp (RAG).
- Lấy tên họp và người dự từ Google/Outlook Calendar.
- Chụp slide khi có người chia sẻ màn hình.
- Nhập file ghi âm từ điện thoại.
- Tự nhắc việc chưa xong ở cuộc họp sau.
- *(Tùy chọn nếu không muốn nhập thẻ R2)* Backend `GoogleDriveBlobStorage` (15 GB miễn phí) thay cho R2 — chỉ làm khi bạn chọn phương án không thẻ.

---

## Quyết định đã chốt

1. **Cloudflare R2:** Chấp nhận gắn thẻ kích hoạt R2 Always Free (10 GB) vì audio chỉ xem lại vài lần rồi xóa, không lưu vĩnh viễn. Mặc định tự xóa audio sau **30 ngày** (tùy chỉnh được, giữ lại transcript + phân tích), có nút xóa nhanh sau khi xem lại, và giữ chốt chặn cứng 95% + lifecycle rule 24 giờ.
2. **Đa thiết bị:** Kiểm tra OS runtime trên Windows (`Build ≥ 20348` dùng Process Loopback, cũ hơn tự dùng System Loopback); trên web ưu tiên `Ogg Opus 32 kbps` (hỗ trợ native Chrome/Android/iOS 18.4+) và kiểm tra ở Giai đoạn 0 xem có thiết bị iOS `< 18.4` cần fallback không.
3. **App họp & âm thanh đa dạng:** Triển khai đầy đủ cả Process Loopback (theo process tree + tự fallback system loopback nếu thu im lặng 2–3s đầu) **lẫn** lọc trùng loa ngoài sau họp (tương quan độ trễ 0–300 ms + trùng từ).
4. **Domain:** Dùng `*.workers.dev` miễn phí (cùng origin cho API & Web static assets); chỉ cấu hình CORS cho R2 presigned URL.
