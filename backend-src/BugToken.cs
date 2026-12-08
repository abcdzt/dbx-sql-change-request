using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SqlChangeRequest;

/// <summary>token 失效（401 / 认证失败）：与“网络不通 / 接口报错”区分开，便于自动续期与界面提示。</summary>
public sealed class BugTokenExpiredException : Exception
{
    public BugTokenExpiredException(string message) : base(message) { }
}

public sealed partial class Service
{
    /* ================= 新 token 捕获（有些网关会在响应里刷新 Admin-Token） ================= */

    static readonly object BugNewTokenLock = new();
    static string _bugNewTokenSeen = "";

    internal static void BugNoteNewToken(string? token)
    {
        string t = (token ?? "").Trim();
        if (t.Length < 8) return;
        lock (BugNewTokenLock) _bugNewTokenSeen = t;
    }

    internal static string BugTakeNewToken()
    {
        lock (BugNewTokenLock) { string t = _bugNewTokenSeen; _bugNewTokenSeen = ""; return t; }
    }

    /// <summary>从响应头里捞新的 Admin-Token（Set-Cookie / Authorization）。</summary>
    internal static void BugCaptureNewToken(HttpResponseMessage res)
    {
        try
        {
            if (res.Headers.TryGetValues("Set-Cookie", out var cookies))
                foreach (var c in cookies)
                {
                    int i = c.IndexOf("Admin-Token=", StringComparison.OrdinalIgnoreCase);
                    if (i < 0) continue;
                    string v = c.Substring(i + "Admin-Token=".Length);
                    int end = v.IndexOf(';');
                    if (end >= 0) v = v.Substring(0, end);
                    if (v.Trim().Length > 8) { BugNoteNewToken(v.Trim()); return; }
                }
            if (res.Headers.TryGetValues("Authorization", out var auths))
                foreach (var a in auths)
                    if (a.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) { BugNoteNewToken(a.Substring(7)); return; }
        }
        catch { }
    }

    /// <summary>是不是“token 失效”类错误（而不是接口 / 网络错误）。</summary>
    internal static bool BugIsAuthError(int code, string msg)
    {
        if (code == 401 || code == 403) return true;
        string m = (msg ?? "").ToLowerInvariant();
        if (m.Length == 0) return false;
        return m.Contains("登录") || m.Contains("登陆") || m.Contains("token") || m.Contains("令牌")
               || m.Contains("认证失败") || m.Contains("未授权") || m.Contains("unauthorized") || m.Contains("forbidden");
    }

    /// <summary>列表接口 + token 失效时自动续期重试一次。</summary>
    List<BugRow> BugFetchListWithRelogin(BugPullCfg cfg, Action<string> progress, Action<string> log)
    {
        try
        {
            return BugFetchListJson(cfg, progress, log);
        }
        catch (BugTokenExpiredException ex)
        {
            log?.Invoke("token 失效：" + ex.Message + " → 尝试自动续期");
            string nt = BugTryRelogin(cfg, log ?? (_ => { }));
            if (nt.Length == 0) throw;
            cfg.BearerToken = nt;
            log?.Invoke("已换到新 token（长度 " + nt.Length + "），重试拉取");
            return BugFetchListJson(cfg, progress, log);
        }
    }

    /* ================= 自动续期（账号口令换 token） ================= */

    /// <summary>
    /// 用保存的账号口令调平台的登录接口换新 token；平台若启用验证码则换不到（返回空并写日志）。
    /// 成功会把新 token 写回 bug_config（共享审核库，其他人也不用再粘）。
    /// </summary>
    string BugTryRelogin(BugPullCfg cfg, Action<string> log)
    {
        string baseUrl = (cfg.BaseUrl ?? "").Trim().TrimEnd('/');
        string user = cfg.LoginUser ?? "", pwd = cfg.LoginPwd ?? "";
        if (baseUrl.Length == 0 || user.Length == 0 || pwd.Length == 0)
        {
            log("自动续期：没有配置自动登录账号/口令，跳过（可在「内网拉取」里填上，之后可自动续期）");
            return "";
        }
        try
        {
            using var http = BugHttpClient(60);
            // ① 若依系平台：先问验证码开关，开了就没法自动登录
            bool captcha = true;
            try
            {
                using var capReq = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/prod-api/captchaImage");
                capReq.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                using var capRes = http.Send(capReq);
                string cap = capRes.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                using var cd = JsonDocument.Parse(cap);
                if (cd.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in cd.RootElement.EnumerateObject())
                        if (string.Equals(p.Name, "captchaEnabled", StringComparison.OrdinalIgnoreCase))
                            captcha = p.Value.ValueKind == JsonValueKind.True
                                      || (p.Value.ValueKind == JsonValueKind.String &&
                                          string.Equals(p.Value.GetString(), "true", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e) { log("自动续期：读验证码配置失败（按“需要验证码”处理）：" + e.Message.Split('\n')[0]); }
            if (captcha)
            {
                log("自动续期：平台启用了验证码，无法用账号口令自动登录 → 请在浏览器登录后重新粘贴 curl/token");
                return "";
            }

            // ② 登录
            string payload = JsonSerializer.Serialize(new { username = user, password = pwd, rememberMe = true });
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/prod-api/login");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            using var res = http.Send(req);
            string text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            BugCaptureNewToken(res);
            string tok = "";
            try
            {
                using var d = JsonDocument.Parse(text);
                foreach (var p in d.RootElement.EnumerateObject())
                    if (string.Equals(p.Name, "token", StringComparison.OrdinalIgnoreCase))
                        tok = p.Value.ValueKind == JsonValueKind.String ? (p.Value.GetString() ?? "") : p.Value.ToString();
            }
            catch { }
            if (tok.Length == 0) tok = BugTakeNewToken();
            if (tok.Length == 0)
            {
                log("自动续期失败：登录接口没返回 token。应答：" + Clip(text, 240));
                return "";
            }

            // ③ 写回配置
            cfg.BearerToken = tok;
            try
            {
                using var cn = Store.Open();
                EnsureBugConfigColumns(cn);
                AuditStore.Exec(cn, "update bug_config set token_enc=@t, updated_at=@at where id='pull'",
                    ("@t", Secrets.ProtectShared(tok)), ("@at", Now()));
            }
            catch (Exception e) { log("自动续期成功但写库失败：" + e.Message.Split('\n')[0]); }
            log("自动续期成功：已换到新 token（长度 " + tok.Length + "）");
            return tok;
        }
        catch (Exception ex)
        {
            log("自动续期异常：" + ex.Message.Split('\n')[0]);
            return "";
        }
    }

    /* ================= 开机自启（当前用户 Run 键，不需要管理员） ================= */

    const string BugRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string BugRunValueName = "demo_sqlcr_autopull";

    /// <summary>
    /// 自动拉取要“常驻”才保得住 token（平台会话是滑动过期：请求越密越不会掉）。
    /// 仅靠 DBX 启动时拉起不够——重启电脑 / 关闭 DBX 之后就没人拉了。这里写进当前用户的开机自启。
    /// </summary>
    public void BugSyncAutostart(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(BugRunKeyPath);
            if (key == null) return;
            if (!enabled)
            {
                if (key.GetValue(BugRunValueName) != null) key.DeleteValue(BugRunValueName, false);
                return;
            }
            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) return;
            string cmd = "\"" + exe + "\" --auto-pull --dbx-data \"" + Store.DataDir + "\"";
            object? cur = key.GetValue(BugRunValueName);
            if (cur == null || !string.Equals(cur.ToString(), cmd, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(BugRunValueName, cmd, Microsoft.Win32.RegistryValueKind.String);
                BugLog("autostart: 已登记开机自启（" + cmd + "）");
            }
        }
        catch (Exception ex) { BugLog("autostart 设置失败：" + ex.Message.Split('\n')[0]); }
    }

    /* ================= 单实例互斥体（Global 没权限就降级 Local） ================= */

    internal const string BugDaemonMutexGlobal = @"Global\demo_sqlcr_autopull";
    internal const string BugDaemonMutexLocal = @"Local\demo_sqlcr_autopull";

    internal static Mutex? BugOpenDaemonMutex(out bool alreadyRunning)
    {
        alreadyRunning = false;
        foreach (var name in new[] { BugDaemonMutexGlobal, BugDaemonMutexLocal })
        {
            try
            {
                var m = new Mutex(false, name);
                bool got;
                try { got = m.WaitOne(0); }
                catch (AbandonedMutexException) { got = true; }
                if (got) return m;
                m.Dispose();
                alreadyRunning = true;
                return null;
            }
            catch (UnauthorizedAccessException) { /* 普通用户建不了 Global\，换 Local\ */ }
            catch (Exception) { }
        }
        return null;
    }

    /// <summary>界面上的「立即续期」：用保存的账号口令换一次 token（没配账号口令会明确报错）。</summary>
    public object BugPullRelogin(Session s)
    {
        RequireAdmin(s);
        using var cn = Store.Open();
        EnsureBugConfigColumns(cn);
        var cfg = BugLoadPullCfg(cn);
        if (cfg.LoginUser.Length == 0 || cfg.LoginPwd.Length == 0)
            throw new InvalidOperationException("还没配自动登录账号/口令：先在上面填平台账号与口令并保存，才能自动续期");
        var logs = new List<string>();
        string tok = BugTryRelogin(cfg, m => logs.Add(m));
        Audit(cn, s.User.Username, "bugPullRelogin", cfg.BaseUrl, tok.Length > 0 ? "自动续期成功" : "自动续期失败");
        return new { ok = tok.Length > 0, tokenLen = tok.Length, logs };
    }

    /// <summary>开机自启是否已登记、指向哪个 exe（界面显示用）。</summary>
    public object BugAutostartState()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return new { registered = false, command = "" };
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(BugRunKeyPath);
            object? v = key?.GetValue(BugRunValueName);
            string cmd = v?.ToString() ?? "";
            return new { registered = cmd.Length > 0, command = cmd };
        }
        catch { return new { registered = false, command = "" }; }
    }
}
