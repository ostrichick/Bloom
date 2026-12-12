using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Bloom.Core;

namespace Bloom.Ai;

/// Claude Duet's promotional credit ($500 a week for eligible accounts) from claude.ai's own web usage response: the
/// credit pool the Settings > Usage page shows as a dollar bar with the weekly reset. Claude Code's `/usage` and the
/// OAuth usage API do not carry it (checked on an eligible Pro account: every credit block there is null), so the
/// card asks the web endpoint with a claude.ai `sessionKey` cookie the user pastes in 설정 > AI 계정 (stored through
/// ApiKeys, DPAPI-encrypted like an API key, sent only to claude.ai). Not an official API, so it may change.
/// The pool is the `maple_sundial` block of the web response (verified live 2026-12-12: limit_dollars 500,
/// used_dollars 78.899, resets_at the weekly reset, ends_at the promo's end); a block is accepted only as that
/// pool, a `duet` block, or a $500 pool — any other dollar block is some other pool's, not this credit's — and
/// every organization of the account is asked until one carries it. A response with no pool anywhere (the promo
/// is over, or the account is not eligible) sets Absent: the card goes away instead of failing forever. A
/// transient failure (429/5xx) on the way anywhere keeps Absent off, so a hiccup shows the failure line for one
/// interval instead of hiding the card; a 403 is permanent for that organization (an API-only org), not a hiccup.
internal static class DuetUsage
{
    public const string Id = "duet";

    /// The ApiKeys slot holding the pasted claude.ai cookie (never a Settings value: settings.json is plaintext).
    public const string KeyId = "web-claude";

    private const string Api = "https://claude.ai/api";

    private static readonly HttpClient Http = MakeClient();

    /// A claude.ai cookie is stored: the card is wanted (and the usage block shows for it alone).
    public static bool Wanted => ApiKeys.Has(KeyId);

    /// The last look answered (200) but no organization carried the credit pool: the card is absent, not failed.
    public static bool Absent { get; private set; }

    /// One look: each organization's web usage until one carries the credit pool. Null when no cookie is stored, the
    /// sign-in is refused, or no response carries a pool (Absent then says which); status codes only are logged.
    public static async Task<UsageAccount?> Ask()
    {
        string? cookie = SessionCookie(ApiKeys.Get(KeyId));
        if (cookie is null)
        {
            Absent = false;
            return null;
        }
        try
        {
            var orgs = await OrgUuids(cookie).ConfigureAwait(false);
            bool answered = false, hiccup = false;
            foreach (string org in orgs)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{Api}/organizations/{org}/usage?cedar_ember=1");
                BrowserHeaders(req, cookie);
                using var res = await Http.SendAsync(req).ConfigureAwait(false);
                if (res.StatusCode is HttpStatusCode.Unauthorized)
                {
                    Log.Write($"ai usage: duet auth failed ({(int)res.StatusCode})");
                    Absent = false;
                    return null;
                }
                if (!res.IsSuccessStatusCode)
                {
                    // an API-only organization answers 403 here every time: it carries no Duet credit, ask the next
                    // one. Anything else (429, 5xx) may be a hiccup on the org that does carry it: the card must not
                    // vanish for one interval, so Absent stays off below.
                    Log.Write($"ai usage: duet answered {(int)res.StatusCode}");
                    if (res.StatusCode is not HttpStatusCode.Forbidden) hiccup = true;
                    continue;
                }
                answered = true;
                if (ParseCredit(await res.Content.ReadAsStringAsync().ConfigureAwait(false), DateTime.Now) is { } card)
                {
                    Absent = false;
                    return card;
                }
            }
            Absent = answered && !hiccup;
            if (answered) Log.Write("ai usage: duet credit pool not in any response");
            return null;
        }
        catch (Exception e)
        {
            Absent = false;
            Log.Write("ai usage: duet - " + e.GetType().Name);
            return null;
        }
    }

    /// The pasted text as a Cookie header: a bare value (no `=`) given the pair's name, anything else (a lone
    /// `sessionKey=…` pair or a whole browser Cookie header) as pasted. The web endpoint answers 403 to a lone
    /// sessionKey from a non-browser client (verified 2026-12-12) while the browser's full jar goes through, so a
    /// full header is sent whole now.
    internal static string? SessionCookie(string? pasted)
    {
        if (string.IsNullOrWhiteSpace(pasted)) return null;
        string text = pasted.Trim();
        if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) text = text[7..].Trim();
        if (!text.Contains('=') && !text.Contains(';') && !text.Contains(' ')) return "sessionKey=" + text;
        return text.Length > 0 ? text : null;
    }

    /// The browser shape of the web calls (the endpoint is behind the same bot checks as the site itself).
    private static void BrowserHeaders(HttpRequestMessage req, string cookie)
    {
        req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("Referer", "https://claude.ai/");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
    }

    /// Every organization the cookie's account belongs to: a personal account has its own beside any API one.
    private static async Task<List<string>> OrgUuids(string cookie)
    {
        var uuids = new List<string>();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Api}/organizations");
        BrowserHeaders(req, cookie);
        using var res = await Http.SendAsync(req).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            Log.Write($"ai usage: duet organizations answered {(int)res.StatusCode}");
            return uuids;
        }
        if (JsonNode.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false)) is not JsonArray orgs) return uuids;
        foreach (var o in orgs)
            if (Str(o, "uuid") is { Length: > 0 } uuid) uuids.Add(uuid);
        return uuids;
    }

    /// The web usage answer → the credit card: the best dollar pool in it as a weekly limit row (percent used, reset)
    /// plus the dollar amounts as the card's balance line, the way Settings > Usage words it ("$78.90 / $500 used").
    internal static UsageAccount? ParseCredit(string json, DateTime? at = null)
    {
        var now = at ?? DateTime.Now;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        var pools = new List<(string Path, JsonObject Pool)>();
        Collect("", root, pools);
        (string Path, JsonObject Pool)? best = null;
        double bestScore = -1;
        foreach (var (path, pool) in pools)
        {
            double limit = Num(pool, "limit_dollars") ?? 0;
            // only this credit's own pool qualifies: the verified block, a `duet` block, or a $500 pool. Any other
            // dollar block is another pool (a leftover credit of some other program), never shown as Duet.
            bool maple = path.Contains("maple_sundial", StringComparison.OrdinalIgnoreCase);
            bool duet = path.Contains("duet", StringComparison.OrdinalIgnoreCase);
            if (!maple && !duet && limit != 500) continue;
            double score = (maple ? 2000 : 0) + (duet ? 1000 : 0) + (limit == 500 ? 100 : 0);
            if (score > bestScore)
            {
                (best, bestScore) = ((path, pool), score);
            }
        }
        if (best is not { } found || Num(found.Pool, "limit_dollars") is not { } dollars || dollars <= 0) return null;
        var poolNode = found.Pool;
        if (Str(poolNode, "ends_at") is { } endsText
            && DateTimeOffset.TryParse(endsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ends)
            && ends <= DateTimeOffset.Now) return null; // the promo the pool belongs to is over
        double? usedFromRemaining = Num(poolNode, "remaining_dollars") is { } left ? dollars - left : null;
        double? usedFromUtilization = Num(poolNode, "utilization") is { } u ? u / 100 * dollars : null;
        double used = Num(poolNode, "used_dollars") ?? usedFromRemaining ?? usedFromUtilization ?? 0;
        used = Math.Clamp(used, 0, dollars);
        double remaining = Num(poolNode, "remaining_dollars") ?? dollars - used;
        remaining = Math.Clamp(remaining, 0, dollars);
        DateTime? resets = DateTimeOffset.TryParse(Str(poolNode, "resets_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var r)
            ? r.LocalDateTime : null;
        var limits = new List<UsageLimit>(1) { new(Tr("Duet 크레딧", "Duet credit"), used / dollars * 100, resets, UsageLimit.WeekMins) };
        var balance = new UsageBalance(Tr("사용", "Used"), $"{ApiBalances.Money((decimal)used, "USD")} / {ApiBalances.Money((decimal)dollars, "USD")}",
            Tr("Claude Duet 프로모션 크레딧입니다. 매주 초기화되며 쓰지 않은 크레딧은 사라집니다.", "Claude Duet promotional credit. Resets weekly; unused credit expires."));
        string name = dollars == 500 ? "Claude Duet" : Tr("Claude 크레딧", "Claude Credits");
        return new UsageAccount(name, null, limits, now) { Id = Id, Balance = balance };
    }

    /// Every object in the answer carrying a positive `limit_dollars` (the credit pools), with its JSON path.
    private static void Collect(string path, JsonNode? node, List<(string, JsonObject)> into)
    {
        switch (node)
        {
            case JsonObject obj:
                if (Num(obj, "limit_dollars") is > 0) into.Add((path, obj));
                foreach (var (key, value) in obj) Collect(path.Length == 0 ? key : path + "." + key, value, into);
                break;
            case JsonArray items:
                for (int i = 0; i < items.Count; i++) Collect($"{path}[{i}]", items[i], into);
                break;
        }
    }

    private static HttpClient MakeClient()
    {
        // a fixed browser-shaped endpoint: a redirect would forward the cookie somewhere Bloom did not name
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ko-KR,ko;q=0.9,en;q=0.8");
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
