using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Bloom.Core;

namespace Bloom.Ai;

/// OpenCode Go's plan usage from OpenCode's own Console sign-in: the account and session token OpenCode keeps in its
/// local database, then one HTTPS request to the endpoint its Console billing panel reads. Read-only: nothing is
/// refreshed or saved here, and the token never leaves this process except to opencode.ai.
/// Not an official API, so it may change (the card then keeps its last numbers until OpenCode's own sign-in is read
/// again).
internal static class OpenCodeUsage
{
    public const string Id = "opencode";
    private const string StatusUrl = "https://opencode.ai/console/api/go/status";
    private const string LoginQuery =
        "SELECT a.access_token, a.email, s.active_org_id FROM account_state s " +
        "JOIN account a ON a.id = s.active_account_id WHERE a.access_token IS NOT NULL LIMIT 1";

    private static readonly HttpClient Http = MakeClient();

    internal sealed record Login(string Token, string? Email, string Org);

    /// OpenCode v2's auth file or the older CLI, whichever is there.
    public static bool Available => FindAuthKey() is not null || FindCli() is not null;

    /// The auth files in the order Bloom trusts them. XDG_DATA_HOME is the profile the user (or the opencode shim)
    /// chose, so only that file is read; without it, the shim's own data folder comes first, then the conventional
    /// XDG one, then a Windows-local one.
    internal static List<string> AuthFiles(string? xdg, string home, string local)
    {
        var files = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(xdg))
        {
            files.Add(Path.Combine(xdg.Trim(), "opencode", "auth.json"));
            return files;
        }
        files.Add(Path.Combine(home, @".local\opencode-v2-home\data\opencode\auth.json"));
        files.Add(Path.Combine(home, @".local\share\opencode\auth.json"));
        files.Add(Path.Combine(local, "opencode", "auth.json"));
        return files;
    }

    /// The first file with a usable OpenCode Go entry. A file that exists but holds another provider is skipped.
    internal static string? PickAuth(IEnumerable<string> files)
    {
        foreach (string file in files)
            if (ReadKey(file) is { } key) return key;
        return null;
    }

    internal static string? FindAuthKey() =>
        PickAuth(AuthFiles(Environment.GetEnvironmentVariable("XDG_DATA_HOME"), Paths.Home, Paths.LocalAppData));

    private static string? ReadKey(string file)
    {
        try
        {
            return ParseAuthKey(File.ReadAllText(file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// OpenCode v2's `auth.json`: the `opencode-go` entry of type `api` and its key. Anything else is not a Go login.
    internal static string? ParseAuthKey(string json)
    {
        try
        {
            var root = JsonNode.Parse(json) as JsonObject;
            if (root?["opencode-go"] is not JsonObject go) return null;
            if (Str(go, "type") != "api") return null;
            string? key = Str(go, "key");
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? FindCli()
    {
        foreach (string candidate in new[]
        {
            Path.Combine(Paths.AppData, @"npm\node_modules\opencode-ai\bin\opencode.exe"),
            Path.Combine(Paths.AppData, @"npm\node_modules\opencode-ai\node_modules\opencode-windows-x64\bin\opencode.exe"),
            Path.Combine(Paths.AppData, @"npm\node_modules\opencode-ai\node_modules\opencode-windows-x64-baseline\bin\opencode.exe"),
            Path.Combine(Paths.Home, @".local\bin\opencode.exe"),
        })
            if (File.Exists(candidate)) return candidate;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try
            {
                if (dir.Length == 0) continue;
                string p = Path.Combine(dir.Trim(), "opencode.exe");
                if (File.Exists(p)) return p;
            }
            catch
            {
                /* a bad PATH entry */
            }
        }
        return null;
    }

    /// One look: the v2 auth file first (the current OpenCode), else the older CLI's database. Null when neither gives
    /// a usable sign-in, or the server refuses; the reason goes to the log without the credential.
    public static Task<UsageAccount?> Ask() => Ask(FindAuthKey, FindCli, RunV1, Http);

    /// The same with the sources passed in (tests): a valid v2 key is used without running the v1 CLI at all.
    internal static async Task<UsageAccount?> Ask(
        Func<string?> auth, Func<string?> cli,
        Func<string, Task<(int Code, string Output, string Error)>> run,
        HttpClient http, DateTime? at = null)
    {
        if (auth() is { } key)
            return await AskStatus(http, key, null, null, "v2", at).ConfigureAwait(false);
        if (cli() is { } exe)
            return await AskV1(run, exe, http, at).ConfigureAwait(false);
        return null;
    }

    private static Task<(int Code, string Output, string Error)> RunV1(string cli)
    {
        var psi = OneShot.Psi(cli);
        foreach (string a in new[] { "db", LoginQuery, "--format", "json" })
            psi.ArgumentList.Add(a);
        return OneShot.RunCli(psi, "", CancellationToken.None);
    }

    private static async Task<UsageAccount?> AskV1(Func<string, Task<(int Code, string Output, string Error)>> run,
        string cli, HttpClient http, DateTime? at)
    {
        try
        {
            var (code, output, _) = await run(cli).ConfigureAwait(false);
            if (code != 0 || ParseLogin(output) is not { } login)
            {
                Log.Write($"ai usage: opencode could not read its v1 login (exit {code})");
                return null;
            }
            return await AskStatus(http, login.Token, login.Org, login.Email, "v1", at).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Write("ai usage: opencode v1 - " + e.GetType().Name);
            return null;
        }
    }

    /// The fixed status endpoint: Bearer only for a v2 key, the v1 session's workspace header too. Status codes and
    /// exception types are logged; the token, headers and body never are.
    internal static async Task<UsageAccount?> AskStatus(HttpClient http, string token, string? org, string? email,
        string source, DateTime? at = null)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, StatusUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (org is { Length: > 0 }) req.Headers.TryAddWithoutValidation("x-org-id", org);
            using var res = await http.SendAsync(req).ConfigureAwait(false);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Log.Write($"ai usage: opencode {source} auth failed ({(int)res.StatusCode})");
                return null;
            }
            if (!res.IsSuccessStatusCode)
            {
                Log.Write($"ai usage: opencode {source} answered {(int)res.StatusCode}");
                return null;
            }
            return ParseStatus(await res.Content.ReadAsStringAsync().ConfigureAwait(false), email, at);
        }
        catch (Exception e)
        {
            Log.Write($"ai usage: opencode {source} - {e.GetType().Name}");
            return null;
        }
    }

    /// OpenCode's local database answer: the active account's session token, its e-mail and workspace id.
    internal static Login? ParseLogin(string json)
    {
        try
        {
            var rows = JsonNode.Parse(json) as JsonArray;
            if (rows is not { Count: > 0 } || rows[0] is not JsonObject row) return null;
            string? token = Str(row, "access_token"), org = Str(row, "active_org_id");
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(org)) return null;
            return new Login(token, Str(row, "email"), org);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// The Console answer → the card: product ("go" or "go-plus") and access.meters.fiveHour / week / month, each
    /// { limitMicroCents, usedMicroCents, resetsAt }. Money is US cents × 10,000 (1e8 per dollar).
    internal static UsageAccount? ParseStatus(string json, string? email = null, DateTime? at = null)
    {
        var now = at ?? DateTime.Now;
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        if (root?["access"] is not JsonObject access || access["meters"] is not JsonObject meters) return null;
        var limits = new List<UsageLimit>(3);
        if (Meter(meters, "fiveHour") is { } five)
            limits.Add(new UsageLimit(Tr("5시간", "5h"), five.Percent, five.Resets, UsageLimit.SessionMins));
        if (Meter(meters, "week") is { } week)
            limits.Add(new UsageLimit(Tr("주간", "Weekly"), week.Percent, week.Resets, UsageLimit.WeekMins));
        if (Meter(meters, "month") is { } month)
            limits.Add(new UsageLimit(Tr("월간", "Monthly"), month.Percent, month.Resets, 43200));
        if (limits.Count == 0) return null;
        string plan = Str(root, "product") == "go-plus" ? "Go Plus" : "Go";
        return new UsageAccount("OpenCode", plan, limits, now) { Id = Id, Who = email };
    }

    private static (double Percent, DateTime? Resets)? Meter(JsonObject meters, string name)
    {
        if (meters[name] is not JsonObject meter) return null;
        if (Num(meter, "limitMicroCents") is not { } limit || !double.IsFinite(limit) || limit <= 0) return null;
        // a meter without its used value (a changed schema, a half answer) is no meter: 0 would read as "nothing used"
        if (Num(meter, "usedMicroCents") is not { } used || !double.IsFinite(used) || used < 0) return null;
        DateTime? resets = DateTimeOffset.TryParse(Str(meter, "resetsAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var r)
            ? r.LocalDateTime : null;
        return (Math.Clamp(used / limit * 100, 0, 100), resets);
    }

    private static HttpClient MakeClient()
    {
        // a fixed authenticated endpoint: a redirect would forward the credential somewhere Bloom did not name
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Bloom");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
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
