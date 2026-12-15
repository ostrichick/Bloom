using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Bloom.Core;

namespace Bloom.Ai;

/// muse.ai's subscription usage (the Free plan's weekly allowance and any additional tokens) the way its settings
/// dialog reads it: one POST of the page's `fetchSubscriptionAction` server action with the browser session the user
/// pasted in 설정 > AI 계정 (stored through ApiKeys, DPAPI-encrypted like an API key, sent only to muse.ai). The
/// action id changes on every deploy, so it is kept from the last good answer and rediscovered from the page's
/// chunks when muse.ai refuses it (or first asked). Not an official API, so it may change; a refused sign-in or an
/// undiscoverable action gives nothing and the card carries the failure line. The request mirrors the bundled
/// provider of the same name in CodexBar (Sources/CodexBarCore/Resources/Plugins/museai.js).
internal static class MuseAiUsage
{
    public const string Id = "muse-ai";

    /// The ApiKeys slot holding the pasted muse.ai cookie header (never a Settings value: settings.json is plaintext).
    public const string KeyId = "web-muse";

    private const string Origin = "https://muse.ai";

    private static readonly HttpClient Http = MakeClient();

    private static readonly Regex ChunkPath = new(@"static/(?:immutable/)?chunks/[\w~.\-]+\.js", RegexOptions.None, TimeSpan.FromSeconds(5));
    private static readonly Regex SettingsModule = new(@"\.A\((\d+)\)\.then\(\(\{[^}]*Settings", RegexOptions.None, TimeSpan.FromSeconds(5));
    private static readonly Regex ActionId = new(@"""([0-9a-f]{40,})"",[^""]{0,200}""fetchSubscriptionAction""", RegexOptions.None, TimeSpan.FromSeconds(5));
    private static readonly Regex FlightRow = new(@"^[0-9a-f]+:(\{.*\})\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
    // the parenthesised tokens-left words of a row label, in English ("25B tokens left") or Korean ("토큰 300억개 남음")
    private static readonly Regex TokensLeftPattern = new(@"\(([^()]*(?:토큰|tokens?|남음|left)[^()]*)\)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5));

    private static readonly object Gate = new();
    private static string? actionId; // the last action id muse.ai accepted; a refused one is dropped at once
    private static DateTime discoveryRetryAfter; // after a failed discovery: the crawl waits this long before the next

    /// A muse.ai cookie is stored: the card is wanted (and the usage block shows for it alone).
    public static bool Wanted => ApiKeys.Has(KeyId);

    /// One look: the subscription action's answer as the card. Null when no cookie is stored, the session is signed
    /// out, or the action cannot be found; status codes only are logged, never the cookie or the body.
    public static async Task<UsageAccount?> Ask()
    {
        string? cookie = Clean(ApiKeys.Get(KeyId));
        if (cookie is null) return null;
        try
        {
            var (status, body) = await Subscription(cookie).ConfigureAwait(false);
            if (status is null) return null;
            if (status.Value != 200)
            {
                Log.Write($"ai usage: museai answered {status.Value}");
                return null;
            }
            var card = ParseFlight(body, DateTime.Now);
            if (card is null) ClearAction(); // a 200 the parser cannot use: the kept id may be spent, rediscover next look
            return card;
        }
        catch (Exception e)
        {
            Log.Write("ai usage: museai - " + e.GetType().Name);
            return null;
        }
    }

    /// The pasted text as a Cookie header: a leading `Cookie:` dropped, the rest trimmed.
    internal static string? Clean(string? pasted)
    {
        if (string.IsNullOrWhiteSpace(pasted)) return null;
        string text = pasted.Trim();
        if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) text = text[7..].Trim();
        return text.Length > 0 ? text : null;
    }

    private sealed record Answer(int Status, string Body, string? Location);

    private static bool SignedOut(Answer r) =>
        r.Status is 401 or 403
        || r.Location?.StartsWith("https://auth.muse.ai/", StringComparison.Ordinal) == true
        || r.Body.Replace("\\\"", "\"").Contains("\"prelude\":{\"user\":{\"kind\":\"loggedOut\"", StringComparison.Ordinal);

    /// muse.ai answers a stale action id with 400, 404 or 409 (a redeploy); anything else is kept as the answer.
    private static bool NeedsRediscovery(Answer r) => !SignedOut(r) && r.Status is 400 or 404 or 409;

    /// The subscription answer for this cookie: the kept action id first, a rediscovery when muse.ai refuses it.
    /// Null when the session is signed out or no working action id turns up.
    private static async Task<(int? Status, string Body)> Subscription(string cookie)
    {
        string? id;
        lock (Gate) id = actionId;
        if (id is not null)
        {
            var kept = await Post(cookie, id).ConfigureAwait(false);
            if (!NeedsRediscovery(kept))
            {
                if (SignedOut(kept))
                {
                    Log.Write($"ai usage: museai sign-in refused ({kept.Status})");
                    ClearAction();
                    return (null, "");
                }
                return (kept.Status, kept.Body);
            }
            ClearAction();
        }
        lock (Gate)
        {
            if (DateTime.Now < discoveryRetryAfter) return (null, ""); // a failed crawl is not retried every look
        }
        try
        {
            id = await Discover(cookie).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Write("ai usage: museai discovery - " + e.GetType().Name);
            id = null;
        }
        if (id is null)
        {
            Log.Write("ai usage: museai discovery gave nothing; next try in 15 min");
            lock (Gate) discoveryRetryAfter = DateTime.Now.AddMinutes(15);
            return (null, "");
        }
        lock (Gate) actionId = id;
        var fresh = await Post(cookie, id).ConfigureAwait(false);
        if (NeedsRediscovery(fresh))
        {
            ClearAction();
            Log.Write("ai usage: museai subscription action changed");
            return (null, "");
        }
        if (SignedOut(fresh))
        {
            Log.Write($"ai usage: museai sign-in refused ({fresh.Status})");
            return (null, "");
        }
        return (fresh.Status, fresh.Body);
    }

    private static void ClearAction()
    {
        lock (Gate) actionId = null;
    }

    /// One server-action POST, shaped like the browser fetch the settings dialog makes (same-origin, text/plain).
    private static async Task<Answer> Post(string cookie, string id)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Origin + "/");
        req.Content = new StringContent("[{\"includeAgreement\":true}]", Encoding.UTF8, "text/plain");
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.Accept.ParseAdd("text/x-component");
        req.Headers.TryAddWithoutValidation("Next-Action", id);
        req.Headers.TryAddWithoutValidation("Origin", Origin);
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        using var res = await Http.SendAsync(req).ConfigureAwait(false);
        string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        string? location = res.Headers.Location?.ToString();
        return new Answer((int)res.StatusCode, body, location);
    }

    /// The action id from the site itself: the home page's chunks reference the settings loader module, the loader
    /// lists its chunks, and one of them registers `fetchSubscriptionAction` under the current id. Bounded like the
    /// browser version (96 page chunks, 32 settings chunks, 8 MB of text); null when nothing turns up.
    private static async Task<string?> Discover(string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Origin + "/");
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.Accept.ParseAdd("text/html");
        using var res = await Http.SendAsync(req).ConfigureAwait(false);
        string page = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        var pageAnswer = new Answer((int)res.StatusCode, page, res.Headers.Location?.ToString());
        if (SignedOut(pageAnswer))
        {
            Log.Write($"ai usage: museai page sign-in refused ({(int)res.StatusCode})");
            return null;
        }
        if (res.StatusCode != HttpStatusCode.OK)
        {
            Log.Write($"ai usage: museai page answered {(int)res.StatusCode}");
            return null;
        }
        var paths = ChunkPaths(page).Take(96).ToList();
        var text = new StringBuilder();
        for (int i = 0; i < paths.Count; i += 8)
        {
            text.Append('\n').Append(string.Join("\n", await FetchChunks(paths.Skip(i).Take(8).ToList()).ConfigureAwait(false)));
            if (text.Length > 8 * 1024 * 1024) return null;
            var module = SettingsModule.Match(text.ToString());
            if (!module.Success) continue;
            var loader = new Regex(@"[,{\[]" + Regex.Escape(module.Groups[1].Value) + @",\w+=>\{\w+\.v\(\w+=>Promise\.all\(\[([^\]]*)", RegexOptions.None, TimeSpan.FromSeconds(5)).Match(text.ToString());
            if (!loader.Success) continue;
            foreach (string body in await FetchChunks(ChunkPaths(loader.Groups[1].Value).Take(32).ToList()).ConfigureAwait(false))
            {
                var found = ActionId.Match(body);
                if (found.Success) return found.Groups[1].Value;
            }
            break; // the loader turned up but its chunks name no action: muse.ai changed under us
        }
        Log.Write("ai usage: museai subscription action not found");
        return null;
    }

    /// Static chunks are public: fetched without the cookie, an unreachable one reads as empty.
    private static async Task<List<string>> FetchChunks(List<string> paths)
    {
        var tasks = new List<Task<string>>(paths.Count);
        foreach (string path in paths)
        {
            tasks.Add(FetchChunk(path));
        }
        return new List<string>(await Task.WhenAll(tasks).ConfigureAwait(false));
    }

    private static async Task<string> FetchChunk(string path)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Origin + path);
            req.Headers.Accept.ParseAdd("*/*");
            using var res = await Http.SendAsync(req).ConfigureAwait(false);
            if (res.StatusCode != HttpStatusCode.OK || res.Content.Headers.ContentLength is > 8 * 1024 * 1024) return "";
            return await res.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return "";
        }
    }

    /// The `_next/static/...` chunk paths a page or loader fragment names, in order, each once.
    internal static List<string> ChunkPaths(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>();
        foreach (Match m in ChunkPath.Matches(text))
        {
            string path = "/_next/" + m.Value;
            if (seen.Add(path)) paths.Add(path);
        }
        return paths;
    }

    /// The server-action answer → the card: the weekly allowance as a limit row, additional tokens as the balance
    /// line (they never expire and sit outside the allowance). The flight rows are `1:{...}` lines; the
    /// subscription is the row carrying `success`.
    internal static UsageAccount? ParseFlight(string body, DateTime? at = null)
    {
        var now = at ?? DateTime.Now;
        JsonObject? sub = null;
        foreach (string line in body.Split('\n'))
        {
            var m = FlightRow.Match(line);
            if (!m.Success) continue;
            try
            {
                if (JsonNode.Parse(m.Groups[1].Value) is JsonObject row && row["success"] is JsonValue ok && ok.TryGetValue(out bool good) && good
                    && row["subscription"] is JsonObject found)
                    sub = found;
            }
            catch (JsonException)
            {
                /* a row that is not JSON: not the subscription */
            }
        }
        if (sub?["usage"] is not JsonObject usage || Num(usage, "percentUsed") is not { } percent) return null;
        // the row label is the plan as the account's own language words it ("무료 요금제"); the tier name ("Muse Free") is the fallback
        string? plan = Str(sub, "usageRowLabel");
        if (plan is null && sub["tier"] is JsonObject tier) plan = Str(tier, "name");
        var limits = new List<UsageLimit>(1) { new(Tr("주간", "Weekly"), Math.Clamp(percent, 0, 100), UnixSeconds(usage["resetsAt"]), UsageLimit.WeekMins) };
        UsageBalance? balance = null;
        // the balance line words itself from muse.ai's own row label: its unit (tokens vs micro-dollars) is not
        // confirmed, and no label means no line rather than a guessed conversion
        if (Num(sub, "topupBalance") is { } left && Num(sub, "topupTotal") is { } total && total > 0
            && Str(sub, "topupRowValueLabel") is { } rowValue)
        {
            string label = Str(sub, "topupRowLabel") ?? Tr("추가 토큰", "Additional tokens");
            string amount = ExactTokensLeft(rowValue) ?? TokensLeft(rowValue) ?? rowValue;
            balance = new UsageBalance(label, amount, Tr("주간 한도와 별개의 추가 토큰입니다.", "Additional tokens, separate from the weekly allowance."));
        }
        return new UsageAccount("Muse", plan, limits, now) { Id = Id, Balance = balance };
    }

    /// A unix-seconds (or milliseconds, or ISO) reset time as local time; null when muse.ai gives none.
    private static DateTime? UnixSeconds(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) && d > 0)
        {
            long seconds = d > 1e11 ? (long)(d / 1000) : (long)d;
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
        if (node is JsonValue s && s.TryGetValue(out string? text) && text is not null)
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var iso)) return iso.LocalDateTime;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain)) return UnixSeconds(JsonValue.Create(plain));
        }
        return null;
    }

    /// "0% used (300억 tokens left)" → the parenthesised tokens-left words; null when the label carries none.
    private static string? TokensLeft(string? label) =>
        label is null ? null : TokensLeftPattern.Match(label) is { Success: true } m ? m.Groups[1].Value : null;

    // a count with its scale suffix ("30B", "300억", "1.5M") or a plain long number beside the token word
    private static readonly Regex TokenCount = new(@"([\d][\d,]*(?:\.\d+)?)\s*(억|만|B|M|K)\b|([\d][\d,]{3,})\s*(?:토큰|tokens?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    /// The label's count spelled out in full ("30,000,000,000 tokens left") instead of its abbreviated
    /// form ("30B tokens left", "토큰 300억개 남음"); null when the label carries no count. The server's
    /// figure is itself rounded to its suffix, so the tail digits are the suffix's, not a fresher measure.
    private static string? ExactTokensLeft(string label)
    {
        var m = TokenCount.Match(label);
        if (!m.Success) return null;
        string digits = m.Groups[3].Success ? m.Groups[3].Value : m.Groups[1].Value;
        if (!double.TryParse(digits.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value < 0) return null;
        double scale = m.Groups[3].Success ? 1 : m.Groups[2].Value switch
        {
            "억" => 100_000_000,
            "만" => 10_000,
            "B" or "b" => 1_000_000_000,
            "M" or "m" => 1_000_000,
            _ => 1_000, // K
        };
        string n = Math.Round(value * scale).ToString("N0", CultureInfo.InvariantCulture);
        return Tr($"{n} 토큰 남음", $"{n} tokens left");
    }

    private static HttpClient MakeClient()
    {
        // a fixed browser-shaped endpoint: a redirect would forward the cookie somewhere Bloom did not name.
        // 45 s: muse.ai answers slowly sometimes, and a 20 s timeout once kept the card failed for an hour
        // (each retry landed in the discovery cooldown after the first silent signed-out answer).
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36");
        return http;
    }

    private static string? Str(JsonNode? n, string key) => n?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static double? Num(JsonNode? n, string key) => n?[key] switch
    {
        JsonValue v when v.TryGetValue(out double d) => d,
        JsonValue v when v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
        _ => null,
    };
}
