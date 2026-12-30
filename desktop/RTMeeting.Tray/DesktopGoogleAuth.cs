using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RTMeeting.Core;

namespace RTMeeting.Tray;

public sealed record SignedInAccount(string Id, string Email, string DisplayName, string Role);

/// <summary>
/// Browser-based Google sign-in flow using loopback PKCE (no passwords stored on desktop;
/// session token persisted strictly in Windows Credential Manager).
/// </summary>
internal static class DesktopGoogleAuth
{
    public static async Task<SignedInAccount?> FetchCurrentAccountAsync(string baseUrl, CancellationToken ct = default)
    {
        var token = new WindowsCredentialStore().Get("CLOUD_SESSION_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) return null;

        try
        {
            using var http = AudioUtils.CreatePreferredIpv4HttpClient(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/api/auth/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("authenticated", out var authEl) || !authEl.GetBoolean())
                return null;
            if (!doc.RootElement.TryGetProperty("user", out var u) || u.ValueKind != JsonValueKind.Object)
                return null;

            return new SignedInAccount(
                Id: u.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                Email: u.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "",
                DisplayName: u.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "",
                Role: u.TryGetProperty("role", out var rl) ? rl.GetString() ?? "user" : "user");
        }
        catch
        {
            return null;
        }
    }

    public static async Task<SignedInAccount> SignInAsync(string baseUrl, CancellationToken ct = default)
    {
        var (verifier, challenge) = PkceHelper.CreatePair();
        using var listener = new HttpListener();
        var port = BindFirstFreePort(listener, 47831, 47845);
        var redirectUri = $"http://127.0.0.1:{port}/callback";

        var startUrl =
            $"{baseUrl.TrimEnd('/')}/api/auth/google/start?client=desktop" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&code_challenge={Uri.EscapeDataString(challenge)}";

        Process.Start(new ProcessStartInfo(startUrl) { UseShellExecute = true });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
        using var reg = timeoutCts.Token.Register(() =>
        {
            try { if (listener.IsListening) listener.Stop(); } catch { }
        });

        string? oneTimeCode = null;
        string? oauthErr = null;
        while (!timeoutCts.Token.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (!string.Equals(path.TrimEnd('/'), "/callback", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            oneTimeCode = ctx.Request.QueryString["code"];
            oauthErr = ctx.Request.QueryString["error"];
            var ok = !string.IsNullOrWhiteSpace(oneTimeCode) && string.IsNullOrWhiteSpace(oauthErr);
            await WriteHtmlAsync(ctx.Response, ok ? 200 : 400, BuildResultHtml(ok));
            break;
        }

        try { if (listener.IsListening) listener.Stop(); } catch { }

        if (timeoutCts.Token.IsCancellationRequested && string.IsNullOrWhiteSpace(oneTimeCode))
        {
            throw new OperationCanceledException("Hết thời gian chờ đăng nhập trên trình duyệt.");
        }
        if (!string.IsNullOrWhiteSpace(oauthErr) || string.IsNullOrWhiteSpace(oneTimeCode))
        {
            throw new InvalidOperationException("Đăng nhập Google đã bị hủy hoặc không thành công.");
        }

        using var http = AudioUtils.CreatePreferredIpv4HttpClient(TimeSpan.FromSeconds(20));
        var payload = JsonSerializer.Serialize(new { code = oneTimeCode, code_verifier = verifier });
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/auth/desktop/exchange")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Không thể hoàn tất đăng nhập. Vui lòng thử lại.");
        }

        using var doc = JsonDocument.Parse(body);
        var accessToken = doc.RootElement.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException("Phiên đăng nhập trả về không hợp lệ.");
        }

        var u = doc.RootElement.GetProperty("user");
        var account = new SignedInAccount(
            Id: u.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
            Email: u.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "",
            DisplayName: u.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "",
            Role: u.TryGetProperty("role", out var rl) ? rl.GetString() ?? "user" : "user");

        new WindowsCredentialStore().Set("CLOUD_SESSION_TOKEN", accessToken);
        return account;
    }

    public static async Task SignOutAsync(string baseUrl)
    {
        var store = new WindowsCredentialStore();
        var token = store.Get("CLOUD_SESSION_TOKEN");
        store.Delete("CLOUD_SESSION_TOKEN");

        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var http = AudioUtils.CreatePreferredIpv4HttpClient(TimeSpan.FromSeconds(8));
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/auth/logout");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            using var _ = await http.SendAsync(req);
        }
        catch { /* best-effort remote revoke */ }
    }

    private static int BindFirstFreePort(HttpListener listener, int minPort, int maxPort)
    {
        for (var p = minPort; p <= maxPort; p++)
        {
            try
            {
                listener.Prefixes.Clear();
                listener.Prefixes.Add($"http://127.0.0.1:{p}/");
                listener.Start();
                return p;
            }
            catch { /* try next loopback port */ }
        }
        throw new InvalidOperationException("Không mở được cổng nội bộ để nhận kết quả đăng nhập.");
    }

    private static async Task WriteHtmlAsync(HttpListenerResponse resp, int statusCode, string html)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(html);
            resp.StatusCode = statusCode;
            resp.ContentType = "text/html; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
        }
        catch { }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private static string BuildResultHtml(bool ok) => $$"""
        <!doctype html>
        <html lang="vi"><head><meta charset="utf-8"><title>Sổ Họp</title>
        <style>
        body{margin:0;min-height:100vh;display:grid;place-items:center;font-family:"Segoe UI",sans-serif;
        background:radial-gradient(circle at top,#1c2a5e,#090d1c);color:#eef2ff}
        .card{max-width:420px;padding:28px 32px;border-radius:18px;background:rgba(17,25,52,.92);
        border:1px solid rgba(148,169,255,.35);box-shadow:0 20px 50px rgba(0,0,0,.5);text-align:center}
        h2{margin:0 0 10px;font-size:20px;color:{{(ok ? "#34d399" : "#fb7185")}}}
        p{margin:0;color:#cbd5e1;font-size:14px;line-height:1.5}
        </style></head><body><div class="card">
        <h2>{{(ok ? "Đăng nhập Sổ Họp thành công" : "Đăng nhập chưa hoàn tất")}}</h2>
        <p>{{(ok ? "Bạn có thể đóng thẻ này và quay lại ứng dụng Sổ Họp trên máy tính." : "Vui lòng quay lại ứng dụng Sổ Họp và thử đăng nhập lại.")}}</p>
        </div></body></html>
        """;
}
