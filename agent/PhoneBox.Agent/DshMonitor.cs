using System.Net;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed class DshConfig
{
    /// <summary>Polls the DSH web gateway (dsh-context plugin API) and feeds the panel's pushed values.</summary>
    public bool Enabled { get; set; }
    /// <summary>Base URL of the DSH web gateway (the GUI the browser opens).</summary>
    public string Url { get; set; } = "http://127.0.0.1:3080";
    /// <summary>
    /// Launch token from the gateway URL (http://…/?token=…). Only needed to mint the first cookie:
    /// the dsh-auth cookie is signed by a gateway-secret that persists across gateway restarts, and the
    /// cookie lasts 30 days, so the saved cookie (dsh-cookies.json) normally outlives both processes.
    /// </summary>
    public string Token { get; set; } = "";
    /// <summary>Seconds between polls; the values also reach the phone only through these rounds.</summary>
    public int PollSec { get; set; } = 30;
    /// <summary>Overview window: today | 7d | 30d.</summary>
    public string Range { get; set; } = "7d";
    /// <summary>Shared secret the dsh-phonebox-bridge plugin route expects (x-phonebox-token); empty = none set there.</summary>
    public string SendToken { get; set; } = "";
}

/// <summary>
/// Bridges a DeepSeek Harness web gateway into the panel: polls the dsh-context plugin's local API
/// (/api/dsh-context/overview and /detail) and writes the result into the pushed values, where the
/// "Pushed value" widgets (keys dsh.session, dsh.context, dsh.usage) show it.
/// Authentication: the gateway's launch token is exchanged for a dsh-auth cookie on /connect; that
/// cookie is signed with a gateway secret persisted on the gateway side, so it stays valid across
/// gateway restarts for its 30-day lifetime. The cookie is kept in dsh-cookies.json next to the config
/// and loaded first; the token is only the fallback that mints a new cookie. Failures mark the values.
/// </summary>
public sealed class DshMonitor : BackgroundService
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private readonly CookieContainer _cookies;
    private readonly HttpClient _http;

    public DshMonitor(ILogger<DshMonitor> log, ConfigStore cfg, PushStore push)
    {
        _log = log; _cfg = cfg; _push = push;
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = _cookies = new CookieContainer(),
            AllowAutoRedirect = true,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }
    private readonly ILogger<DshMonitor> _log;
    private readonly ConfigStore _cfg;
    private readonly PushStore _push;
    private readonly string _cookiePath = Path.Combine(AppPaths.ConfigDir, "dsh-cookies.json");
    private bool _cookiesLoaded;
    private bool _cookiesSaved;
    private string? _lastSessionId;

    /// <summary>
    /// Submit dictated text to the current DSH chat session through the gateway plugin route
    /// (/api/phonebox-send). Returns null on success, or an error message.
    /// </summary>
    public async Task<string?> Send(string text, CancellationToken ct = default)
    {
        var c = _cfg.Get().Dsh;
        if (!c.Enabled) return "dsh disabled";
        text = text.Trim();
        if (text.Length == 0) return "empty";
        if (text.Length > 2000) return "too long";
        var url = Trim(c.Url);
        LoadCookies(c);
        try
        {
            return await TrySend(c, url, text, ct);
        }
        catch (HttpRequestException ex) when (ex.Message == "dsh unauthorized")
        {
            if (await Authorize(c, ct))
                return await TrySend(c, url, text, ct);
            return "unauthorized";
        }
    }

    /// <summary>Transcribe WAV audio on the gateway's local speech-to-text providers. Returns (text, error).</summary>
    public async Task<(string? Text, string? Error)> Transcribe(byte[] audio, CancellationToken ct = default)
    {
        var c = _cfg.Get().Dsh;
        if (!c.Enabled) return (null, "dsh disabled");
        if (audio.Length < 44) return (null, "no-audio");
        if (audio.Length > 20 * 1024 * 1024) return (null, "too big");
        var url = Trim(c.Url);
        LoadCookies(c);
        try { return await TryTranscribe(c, url, audio, ct); }
        catch (HttpRequestException ex) when (ex.Message == "dsh unauthorized")
        {
            if (await Authorize(c, ct)) return await TryTranscribe(c, url, audio, ct);
            return (null, "unauthorized");
        }
    }

    private async Task<(string?, string?)> TryTranscribe(DshConfig c, string url, byte[] audio, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/phonebox-stt");
        req.Content = new StringContent(JsonSerializer.Serialize(new { audioBase64 = Convert.ToBase64String(audio) }, WebJson), Encoding.UTF8, "application/json");
        if (c.SendToken.Length > 0) req.Headers.Add("x-phonebox-token", c.SendToken);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new HttpRequestException("dsh unauthorized");
            return (null, $"HTTP {(int)resp.StatusCode} {Trunc2(body, 160)}");
        }
        using var doc = JsonDocument.Parse(body);
        var text = doc.RootElement.TryGetProperty("text", out var v) ? v.GetString() : null;
        return (text, null);
    }

    private async Task<string?> TrySend(DshConfig c, string url, string text, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/phonebox-send");
        req.Content = new StringContent(JsonSerializer.Serialize(new { sessionId = _lastSessionId ?? "", text }, WebJson), Encoding.UTF8, "application/json");
        if (c.SendToken.Length > 0) req.Headers.Add("x-phonebox-token", c.SendToken);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return null;
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new HttpRequestException("dsh unauthorized");
        var body = await resp.Content.ReadAsStringAsync(ct);
        return $"HTTP {(int)resp.StatusCode} {Trunc2(body, 120)}";
    }

    private static string Trunc2(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Restore the dsh-auth cookies of the configured URL from dsh-cookies.json.</summary>
    private void LoadCookies(DshConfig c)
    {
        if (_cookiesLoaded) return;
        _cookiesLoaded = true;
        try
        {
            if (!File.Exists(_cookiePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_cookiePath));
            var uri = new Uri(Trim(c.Url));
            var loaded = 0;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var expires = e.TryGetProperty("expires", out var x) && x.ValueKind == JsonValueKind.Number
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)(x.GetDouble() * 1000)) : DateTimeOffset.MaxValue;
                if (expires < DateTimeOffset.UtcNow.AddMinutes(1)) continue; // the gateway drops these too
                _cookies.Add(new Cookie(
                    e.GetProperty("name").GetString() ?? "", e.GetProperty("value").GetString() ?? "",
                    e.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : "/",
                    uri.Host)
                { Expires = expires.UtcDateTime });
                loaded++;
            }
            if (loaded > 0) _log.LogInformation("dsh: restored {N} cookie(s) from {Path}", loaded, Path.GetFileName(_cookiePath));
        }
        catch (Exception ex) { _log.LogInformation("dsh: could not read cookies: {Msg}", ex.Message); }
    }

    /// <summary>Keep the dsh-auth cookies of the configured URL in dsh-cookies.json.</summary>
    private void SaveCookies(DshConfig c)
    {
        try
        {
            var uri = new Uri(Trim(c.Url));
            var list = _cookies.GetCookies(uri).Where(k => k.Name.StartsWith("dsh-auth-", StringComparison.Ordinal))
                .Select(k => (object)new { name = k.Name, value = k.Value, path = k.Path, expires = ((DateTimeOffset)k.Expires).ToUnixTimeMilliseconds() / 1000.0 })
                .ToList();
            if (list.Count == 0) return;
            File.WriteAllText(_cookiePath, JsonSerializer.Serialize(list, WebJson));
            _cookiesSaved = true;
            _log.LogInformation("dsh: saved {N} cookie(s) to {Path}", list.Count, Path.GetFileName(_cookiePath));
        }
        catch (Exception ex) { _log.LogInformation("dsh: could not save cookies: {Msg}", ex.Message); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var told = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var c = _cfg.Get().Dsh;
            var wait = c is { Enabled: true, Url.Length: > 0 } ? Math.Max(5, c.PollSec) : 30;
            try
            {
                if (c is { Enabled: true, Url.Length: > 0 })
                {
                    told = false;
                    LoadCookies(c);
                    await PollOnce(c, stoppingToken);
                }
                else if (!told)
                {
                    told = true;
                    _log.LogInformation("dsh: disabled (settings: Dsh.Url/Token, key dsh.* on the panel)");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogInformation("dsh: {Msg}", ex.Message);
                MarkDown(ex.Message);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(wait), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Exchange the launch token for a dsh-auth cookie, and keep it on disk. The gateway answers /connect
    /// with a redirect or even a 404 when the token was seen before, but sets the cookie either way: the
    /// cookie is what counts, and it is valid for 30 days across gateway restarts.
    /// </summary>
    private async Task<bool> Authorize(DshConfig c, CancellationToken ct)
    {
        if (c.Token.Length == 0) return HasCookie(c);
        using var _ = await _http.GetAsync($"{Trim(c.Url)}/connect?token={Uri.EscapeDataString(c.Token)}", ct);
        return HasCookie(c);
    }

    private bool HasCookie(DshConfig c)
    {
        if (_cookies.GetCookies(new Uri(Trim(c.Url))).Any(k => k.Name.StartsWith("dsh-auth-", StringComparison.Ordinal)))
        {
            SaveCookies(c);
            return true;
        }
        return false;
    }

    private async Task<JsonElement?> Post(string url, object body, CancellationToken ct, bool anyExit = false)
    {
        using var resp = await _http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body, WebJson), Encoding.UTF8, "application/json"), ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new HttpRequestException("dsh unauthorized");
            if (!anyExit) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
            return null;
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = doc.RootElement.Clone();
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok) && ok.GetBoolean()
            ? (root.TryGetProperty("value", out var v) ? v.Clone() : null)
            : null;
    }

    private async Task PollOnce(DshConfig c, CancellationToken ct)
    {
        var url = Trim(c.Url);
        try
        {
            await FetchAndPush(c, url, ct);
        }
        catch (HttpRequestException ex) when (ex.Message == "dsh unauthorized")
        {
            // the saved cookie is gone or expired (or the gateway's credential store was reset): mint a new one
            if (await Authorize(c, ct))
                await FetchAndPush(c, url, ct);
            else
                MarkDown("unauthorized");
        }
    }

    private async Task FetchAndPush(DshConfig c, string url, CancellationToken ct)
    {
        // 1) cross-session totals for the configured window
        var overview = await Post($"{url}/api/dsh-context/overview", new { part = "summary", scope = new { range = Range(c.Range) } }, ct)
            ?? throw new HttpRequestException("overview unavailable");
        // 2) the most recently updated sessions, for the list and the current conversation
        var page = await Post($"{url}/api/dsh-context/overview", new { part = "page", sort = "recent", page = 0, scope = new { range = "30d" } }, ct);
        // 3) daily usage over the last ~90 days, for the activity heatmap
        var from = DateTime.Today.AddDays(-89).ToString("yyyy-MM-dd");
        var to = DateTime.Today.ToString("yyyy-MM-dd");
        var days = await Post($"{url}/api/dsh-context/overview", new { part = "days", scope = new { calendar = new { @from, to } } }, ct, anyExit: true);
        Push(c, overview, page, days);
    }

    private void Push(DshConfig c, JsonElement overview, JsonElement? page, JsonElement? days)
    {
        var s = overview.TryGetProperty("summary", out var sum) ? sum : overview;
        var tokens = Long(s, "tokens");
        var cost = D(s, "costUsd");
        var sessions = Int(s, "sessions");
        var archived = Int(s, "sessionsArchived");
        var costSessions = Int(s, "costSessions");
        var turns = Int(s, "turns");
        var cache = Cache(s);
        var timing = s.TryGetProperty("timing", out var tm) ? tm : default;
        var wallMs = Long(timing, "wallMs");
        var toolsMs = Long(timing, "toolsMs");
        var calls = Long(timing, "calls");
        var toolCalls = Long(timing, "toolCalls");

        // 左上: the insight page's summary, as single-number tiles (not a list)
        Set("dsh.k.tokens", new { value = Fmt(tokens) });
        Set("dsh.k.cost", new { value = cost is { } cu ? $"¥{Math.Round(cu / 0.15):0}" : "—", sub = $"已计价 {costSessions}/{sessions} 会话" });
        Set("dsh.k.sessions", new { value = $"{sessions}", sub = archived > 0 ? $"已归档 {archived}" : "全部会话" });
        Set("dsh.k.turns", new { value = $"{turns}", sub = $"模型调用 {Fmt1(calls)}" });
        Set("dsh.k.cache", new { value = cache is { } ch ? $"{Math.Round(ch, 1)}%" : "—", sub = $"含 {sessions} 个会话" });
        Set("dsh.k.act", new { value = Dur(wallMs), sub = $"工具执行 {Dur(toolsMs)} · {Fmt1(toolCalls)}" });

        // 右下: recent sessions, after the Recent Sessions panel (title · running · tokens)
        string? sessionTitle = null;
        if (page is { } pg && pg.TryGetProperty("page", out var pi) && pi.TryGetProperty("items", out var pitems))
        {
            var list = pitems.EnumerateArray().Take(6).ToList();
            if (list.Count > 0)
            {
                sessionTitle = list[0].TryGetProperty("title", out var tt) ? tt.GetString() : null;
                if (list[0].TryGetProperty("id", out var sid) && sid.ValueKind == JsonValueKind.String)
                    _lastSessionId = sid.GetString();
            }
            Set("dsh.sessions", new
            {
                title = "最近的对话",
                items = list.Select(it => new
                {
                    label = Trunc((it.TryGetProperty("running", out var r) && r.GetBoolean() ? "● " : "") +
                        (it.TryGetProperty("title", out var t2) ? t2.GetString() ?? "（无标题）" : "（无标题）")),
                    value = Fmt(Long(it, "tokens")),
                    level = it.TryGetProperty("running", out var rr) && rr.GetBoolean() ? "good" : (string?)null,
                }).ToList(),
            });
        }

        // 左下: the current conversation's name and state; the rest of the quadrant stays free
        Set("dsh.current", new
        {
            title = "当前对话",
            value = Trunc(sessionTitle ?? "—"),
            sub = sessionTitle is null ? "没有可读的会话" : "运行中 · " + DateTime.Now.ToString("HH:mm"),
            color = sessionTitle is null ? "#f87171" : "#34d399",
        });

        // 右上: daily activity for the heatmap (90 days, zero-filled)
        if (days is { } dd && dd.TryGetProperty("days", out var darr) && darr.ValueKind == JsonValueKind.Array)
        {
            var byDay = new Dictionary<string, long>();
            foreach (var e in darr.EnumerateArray())
                if (e.TryGetProperty("key", out var k) && e.TryGetProperty("tokens", out var v) && v.ValueKind == JsonValueKind.Number)
                    byDay[k.GetString() ?? ""] = v.GetInt64();
            var cells = new List<object>();
            long max = 0;
            for (var d = DateTime.Today.AddDays(-89); d <= DateTime.Today; d = d.AddDays(1))
            {
                var t2 = byDay.GetValueOrDefault(d.ToString("yyyy-MM-dd"));
                max = Math.Max(max, t2);
                cells.Add(new { d = d.ToString("MM-dd"), t = t2 });
            }
            Set("dsh.heat", new { days = cells, max });
        }
    }

    /// <summary>K / M units, no decimals: 199124 → "199K", 153242290 → "153M", 4319 → "4K", 780 → "780".</summary>
    private static string Fmt(long v) =>
        v >= 1_000_000 ? $"{Math.Round(v / 1_000_000.0):0}M" : v >= 1_000 ? $"{Math.Round(v / 1_000.0):0}K" : $"{v}";

    /// <summary>Counts with one decimal under 10K, like the insight page: 1379 → "1.4k", 93 → "93".</summary>
    private static string Fmt1(long v) =>
        v >= 1_000_000 ? $"{Math.Round(v / 1_000_000.0):0}M" : v >= 1_000 ? $"{v / 1_000.0:0.#}k" : $"{v}";

    /// <summary>Milliseconds as h/m: 5_378_000 → "1h29m", 320_000 → "5m".</summary>
    private static string Dur(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h{span.Minutes}m" : $"{(int)span.TotalMinutes}m";
    }

    /// <summary>Shorten a session title for the panel's list rows.</summary>
    private static string Trunc(string s, int max = 14) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    private static IEnumerable<object> Parts(JsonElement s)
    {
        if (!s.TryGetProperty("tokenParts", out var parts) || parts.ValueKind != JsonValueKind.Array) yield break;
        foreach (var p in parts.EnumerateArray())
        {
            if (!p.TryGetProperty("key", out var k) || !p.TryGetProperty("value", out var v)) continue;
            var name = k.GetString() switch
            {
                "system" => "系统提示词", "tools" => "工具定义", "user" => "用户消息", "inject" => "注入内容",
                "skill" => "技能注入", "toolCalls" => "工具调用", "thinking" => "模型思考", "answers" => "模型回复",
                _ => k.GetString(),
            };
            yield return new { label = name, value = v.ValueKind == JsonValueKind.Number ? Fmt(v.GetInt64()) : (object)"—" };
        }
    }

    private static long Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static double? D(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static double Pct(long used, long window) => window > 0 ? Math.Round(100.0 * used / window, 1) : 0;

    /// <summary>The insight page sends cacheHit as a string ("98.18"), not a number.</summary>
    private static double? Cache(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("cacheHit", out var v)
            ? (v.ValueKind == JsonValueKind.Number ? v.GetDouble() : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var p) ? p : null)
            : null;

    private static string Trim(string url) => (url ?? "http://127.0.0.1:3080").TrimEnd('/');

    private static string Range(string r) => r is "today" or "7d" or "30d" ? r : "7d";

    private void MarkDown(string why)
    {
        Set("dsh.session", new { value = "—", sub = $"DSH 不可达 · {why}", color = "#f87171" });
    }

    private void Set(string key, object data) => _push.Set(key, JsonSerializer.SerializeToElement(data, WebJson), null);
}
