using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MuseDesktop;

public sealed record OtpSnapshot(bool Ok, int MboxId, string? Code, string? Subject, string? Error);

/// <summary>
/// Automates email OTP retrieval and WebView2 form submission on https://muse.ai
/// using a user-configured email and OTP helper API.
/// </summary>
public static class AutoLoginController
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static OtpSnapshot ParseOtpResponseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            string? err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : "OTP API returned ok=false";
            return new OtpSnapshot(false, 0, null, null, err);
        }

        string? code = root.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String
            ? codeProp.GetString()?.Trim()
            : null;
        int mboxId = 0;
        string? subject = null;
        if (root.TryGetProperty("mail", out var mailProp) && mailProp.ValueKind == JsonValueKind.Object)
        {
            if (mailProp.TryGetProperty("mboxId", out var idProp) && idProp.TryGetInt32(out int id))
            {
                mboxId = id;
            }
            if (mailProp.TryGetProperty("subject", out var subjProp) && subjProp.ValueKind == JsonValueKind.String)
            {
                subject = subjProp.GetString();
            }
        }
        return new OtpSnapshot(true, mboxId, code, subject, null);
    }

    public static async Task<OtpSnapshot> FetchOtpSnapshotAsync(
        string helperBaseUrl,
        string email,
        CancellationToken ct = default)
    {
        string baseUrl = helperBaseUrl.TrimEnd('/');
        string url = $"{baseUrl}/api/code?email={Uri.EscapeDataString(email.Trim())}";
        using var resp = await Http.GetAsync(url, ct);
        string body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new OtpSnapshot(false, 0, null, null, $"HTTP {(int)resp.StatusCode}: {body}");
        }
        return ParseOtpResponseJson(body);
    }

    public static async Task<OtpSnapshot> WaitForNewOtpAsync(
        string helperBaseUrl,
        string email,
        int baselineMboxId,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        OtpSnapshot? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var snap = await FetchOtpSnapshotAsync(helperBaseUrl, email, ct);
                last = snap;
                if (snap.Ok && !string.IsNullOrEmpty(snap.Code) &&
                    (baselineMboxId <= 0 || snap.MboxId > baselineMboxId))
                {
                    return snap;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            await Task.Delay(pollInterval, ct);
        }

        throw new TimeoutException(
            $"Timed out waiting for a new verification code (baseline mboxId={baselineMboxId}, last={last?.MboxId ?? 0}).");
    }

    public static async Task RunWebViewAutoLoginAsync(
        CoreWebView2 core,
        string email,
        string helperBaseUrl,
        Action<string> onStatus,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException("请先填写 Muse 登录邮箱。");
        }

        // 1. Ensure we are on muse.ai
        if (string.IsNullOrEmpty(core.Source) ||
            !core.Source.Contains("muse.ai", StringComparison.OrdinalIgnoreCase))
        {
            onStatus("正在打开 muse.ai...");
            core.Navigate("https://muse.ai");
            await Task.Delay(1800, ct);
        }

        // 2. Check if already logged in
        string state = await EvalStringAsync(core, @"
(() => {
  if (document.querySelector('textarea[data-hatch-composer-prehydration-input=""true""]') ||
      document.querySelector('[data-hatch-chat-column=""true""]')) {
    return 'logged_in';
  }
  const emailInput = document.querySelector('input[type=""email""], input[autocomplete=""email""], input[name=""email""], input[placeholder*=""邮箱""], input[placeholder*=""email"" i]');
  if (emailInput) return 'need_email';
  const otpInput = document.querySelector('input[autocomplete=""one-time-code""], input[inputmode=""numeric""], input[maxlength=""6""], input[maxlength=""1""]');
  if (otpInput) return 'need_otp';
  return 'unknown';
})()");

        if (state == "logged_in")
        {
            onStatus("已处于登录状态。");
            return;
        }

        // 3. Snapshot baseline mboxId before requesting a new OTP
        onStatus("读取邮箱基线状态...");
        int baselineMboxId = 0;
        try
        {
            var baseline = await FetchOtpSnapshotAsync(helperBaseUrl, email, ct);
            if (baseline.Ok) baselineMboxId = baseline.MboxId;
        }
        catch { }

        // 4. Fill email & click Continue if on login screen
        if (state == "need_email" || state == "unknown")
        {
            onStatus("填入邮箱并请求安全码...");
            string fillEmailScript = $@"
(() => {{
  const email = {JsonSerializer.Serialize(email.Trim())};
  const input = document.querySelector('input[type=""email""], input[autocomplete=""email""], input[name=""email""], input[placeholder*=""邮箱""], input[placeholder*=""email"" i]');
  if (!input) return 'no_input';
  const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
  setter.call(input, email);
  input.dispatchEvent(new Event('input', {{ bubbles: true }}));
  input.dispatchEvent(new Event('change', {{ bubbles: true }}));
  const btns = [...document.querySelectorAll('button')];
  const btn = btns.find(b => /继续|continue|log in|登录/i.test((b.innerText || b.textContent || '').trim()))
           || document.querySelector('button[type=""submit""]');
  if (!btn) return 'no_button';
  btn.click();
  return 'submitted';
}})()";

            string emailRes = "no_input";
            for (int i = 0; i < 8; i++)
            {
                emailRes = await EvalStringAsync(core, fillEmailScript);
                if (emailRes == "submitted") break;
                await Task.Delay(700, ct);
            }
            if (emailRes != "submitted")
            {
                throw new InvalidOperationException("未在页面上找到邮箱输入框或继续按钮 (" + emailRes + ")。");
            }
        }

        // 5. Poll for new verification code
        onStatus($"等待新安全码 (基线 mboxId={baselineMboxId})...");
        var otp = await WaitForNewOtpAsync(
            helperBaseUrl,
            email,
            baselineMboxId,
            TimeSpan.FromSeconds(45),
            TimeSpan.FromSeconds(2),
            ct);

        onStatus($"已获取安全码 (mboxId={otp.MboxId})，正在自动提交...");

        // 6. Wait for OTP input(s) to appear and fill
        string fillOtpScript = $@"
(() => {{
  const code = {JsonSerializer.Serialize(otp.Code!)};
  const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
  const boxes = [...document.querySelectorAll('input[maxlength=""1""], input[data-input-otp=""true""]')];
  if (boxes.length >= 6) {{
    for (let i = 0; i < 6; i++) {{
      setter.call(boxes[i], code[i] || '');
      boxes[i].dispatchEvent(new Event('input', {{ bubbles: true }}));
      boxes[i].dispatchEvent(new Event('change', {{ bubbles: true }}));
    }}
  }} else {{
    const single = document.querySelector('input[autocomplete=""one-time-code""], input[inputmode=""numeric""], input[maxlength=""6""], input[type=""tel""], input[type=""text""]');
    if (!single) return 'no_otp_input';
    setter.call(single, code);
    single.dispatchEvent(new Event('input', {{ bubbles: true }}));
    single.dispatchEvent(new Event('change', {{ bubbles: true }}));
  }}
  const btns = [...document.querySelectorAll('button')];
  const nextBtn = btns.find(b => /下一步|继续|verify|continue|log in|登录/i.test((b.innerText || b.textContent || '').trim()))
               || document.querySelector('button[type=""submit""]');
  if (nextBtn && !nextBtn.disabled) nextBtn.click();
  return 'otp_submitted';
}})()";

        string otpRes = "no_otp_input";
        for (int i = 0; i < 12; i++)
        {
            otpRes = await EvalStringAsync(core, fillOtpScript);
            if (otpRes == "otp_submitted") break;
            await Task.Delay(500, ct);
        }
        if (otpRes != "otp_submitted")
        {
            throw new InvalidOperationException("已获取安全码，但页面未出现验证码输入框。");
        }

        onStatus("安全码已提交，正在进入 Muse 工作区...");
    }

    private static async Task<string> EvalStringAsync(CoreWebView2 core, string script)
    {
        string raw = await core.ExecuteScriptAsync(script);
        try
        {
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch
        {
            return raw.Trim('"');
        }
    }
}
