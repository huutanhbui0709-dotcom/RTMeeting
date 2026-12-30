# Sổ Họp (`RTMeeting`) — Hướng dẫn cài đặt & sử dụng

Hệ thống ghi âm, phiên âm tiếng Việt/Anh, phân tích cuộc họp và xem lại trên web dành cho **cá nhân phi thương mại** (chi phí mục tiêu **0 đồng**).

Xem tài liệu thiết kế chi tiết: [PLAN.md](./PLAN.md) • [ARCHITECTURE.md](./ARCHITECTURE.md).

---

## 1. Cấu trúc dự án

- `desktop/` — Ứng dụng Windows `.NET 10` (`RTMeeting.Tray` chạy khay hệ thống nhẹ + `RTMeeting.Worker` xử lý sau họp ở chế độ tiết kiệm CPU/tối đa 2 luồng + thoát hẳn để trả 100% RAM).
- `cloud/` — Backend `Cloudflare Workers` (TypeScript, Hono), schema `D1`, lưu trữ `R2`, web app `React + Vite` (`cloud/web/`).
- `eval/` — Script đo `WER` (`eval_wer.py`) và kiểm tra 5 ca phân người nói (`eval_diarization.py`).
- `limits.config.json` — Cấu hình model và hạn mức (không hardcode trong code).
- `scripts/` — Tải model ONNX cục bộ và đóng gói bản Windows.

---

## 2. Việc bạn cần tự làm (tài khoản & khóa cá nhân)

> Không gửi bất kỳ API key, Client Secret hay token nào vào chat/Git.

### Bước A — Tạo hạ tầng Cloudflare (cần thẻ xác minh cho R2 Always Free 10 GB)
1. Đăng nhập Cloudflare Dashboard → chọn subdomain `*.workers.dev`.
2. Bật **R2** → tạo bucket **private** tên `rtmeeting-private`.
3. Vào bucket `rtmeeting-private` → **Settings → Lifecycle Rules**: thêm quy tắc **Abort incomplete multipart uploads sau 1 ngày**.
4. Vào bucket `rtmeeting-private` → **Settings → CORS Policy**:
   ```json
   [
     {
       "AllowedOrigins": ["https://<ten-app>.<subdomain>.workers.dev"],
       "AllowedMethods": ["GET", "PUT", "HEAD"],
       "AllowedHeaders": ["Content-Type", "Range", "If-Match"],
       "ExposeHeaders": ["Content-Length", "Content-Range", "Accept-Ranges", "ETag"],
       "MaxAgeSeconds": 3600
     }
   ]
   ```
5. Tạo **R2 API Token** quyền `Object Read & Write` chỉ cho bucket `rtmeeting-private`. Lưu `Access Key ID` và `Secret Access Key`.
6. Trong thư mục `cloud/`:
   ```powershell
   npx wrangler login
   npx wrangler d1 create rtmeeting-db
   # Dán database_id nhận được vào cloud/wrangler.toml
   npx wrangler d1 migrations apply rtmeeting-db --remote
   npx wrangler secret put CF_ACCOUNT_ID
   npx wrangler secret put R2_ACCESS_KEY_ID
   npx wrangler secret put R2_SECRET_ACCESS_KEY
   npx wrangler secret put GOOGLE_CLIENT_ID
   npx wrangler secret put GOOGLE_CLIENT_SECRET
   ```
7. Chỉnh `APP_BASE_URL` và `ADMIN_EMAIL` trong `cloud/wrangler.toml` (để `ALLOW_DEV_AUTH = "false"`).
8. Deploy:
   ```powershell
   npm run deploy
   ```

### Bước B — Tạo Google OAuth (0đ, không cần thẻ)
1. Mở Google Cloud Console → tạo Project → **OAuth consent screen** (`External`, chỉ chọn scope `openid`, `email`, `profile`).
2. Thêm email cá nhân của bạn vào **Test users** (hoặc chuyển `In Production` và chấp nhận màn cảnh báo lần đầu nếu muốn chia sẻ linh hoạt).
3. Tạo OAuth 2.0 Client ID (loại **Web application**), thêm Authorized Redirect URI:
   `https://<ten-app>.<subdomain>.workers.dev/api/auth/google/callback`
4. Lưu `Client ID` / `Client Secret` bằng `wrangler secret put` ở Bước A.

*(Vì app tự quản lý session trong D1 và không cần Google refresh token, bẫy hết hạn 7 ngày không xảy ra.)*

### Bước C — Lấy API key Gemini & Groq (miễn phí, KHÔNG gắn billing)
1. **Google AI Studio:** tạo API key trên project **chưa liên kết billing**. Mở `https://aistudio.google.com/rate-limit`, chụp lại quota thật rồi cập nhật `limits.config.json`.
2. **Groq Console:** tạo API key miễn phí → vào **Data Controls → bật Zero Data Retention** → mở `Settings → Limits` cập nhật `limits.config.json`.
3. Mở `RTMeeting.Tray` → **Cửa sổ quản lý → Lưu khóa bảo mật** (lưu vào Windows Credential Manager, không ghi ra file thường).

---

## 3. Chạy thử local & đánh giá chất lượng

```powershell
# 1. Test cloud unit tests & build web
cd cloud
npm test
npm run typecheck
npm run build:web

# 2. Tải model ONNX cục bộ (Gipformer 1.5 CC BY-NC 4.0 + Silero VAD + pyannote + CAM++)
.\scripts\download_models.ps1

# 3. Test & đóng gói app Windows (cần .NET 10 SDK)
dotnet test desktop\RTMeeting.Tests\RTMeeting.Tests.csproj
.\scripts\build_release.ps1

# 4. Đo WER trên 5-10 đoạn họp thật đã sửa tay
python eval\eval_wer.py --manifest eval\manifest.json

# 5. Kiểm tra 5 ca Diarization (nhớ có ≥ 1 đoạn 2 giọng nữ cùng phòng)
python eval\eval_diarization.py --ref eval\ref_turns.json --pred eval\pred_turns.json
```

---

## 4. Lưu ý vận hành thực tế
- **Audio iOS:** `Ogg Opus 32 kbps` phát native từ **iOS Safari 18.4+**. Nếu cần phát trên iOS `< 18.4`, chuyển `storage_format` sang `m4a_aac`.
- **Họp mật:** Khi bật công tắc **Họp mật**, app tuyệt đối không gửi dữ liệu sang Gemini hoặc Groq; chỉ dùng model cục bộ (`Gipformer`) và tài khoản Cloudflare Workers AI của bạn (zero data retention).
- **Xóa nhanh:** Web có nút **Xóa âm thanh (giữ văn bản)**; mặc định hệ thống cũng tự dọn file âm thanh sau 30 ngày (cấu hình qua `DEFAULT_AUDIO_RETENTION_DAYS`).
