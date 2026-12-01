using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Bloom.Core;

namespace Bloom.Ai;

/// The plan usage on the home (AI 사용량), one card per account (Core\AiAccounts): Claude through Claude Code's own
/// `/usage` (ClaudeUsage), ChatGPT through Codex's app-server (CodexUsage) or, if picked, one HTTPS request with the
/// account's Codex sign-in (ChatGptLight). Each CLI runs only while it is asked, with no window, and is closed after
/// it. The default accounts are asked every 5 or 10 minutes (설정 > 홈 화면), added ones every ExtraMinutes; the block's
/// ↻ asks all of them. Claude accounts go one after another, ChatGPT ones beside them.
internal static class AiUsage
{
    /// Added accounts are asked this rarely: each Claude look costs ~470 MB for 4 s, and an account not in use moves little.
    public const int ExtraMinutes = 30;

    private static readonly Dictionary<string, UsageAccount> known = new();
    private static readonly Dictionary<string, DateTime> asked = new();
    private static readonly HashSet<string> failed = new();
    private static List<UsageAccount>? madeUp; // SetForQa: the numbers stay as set
    private static DispatcherTimer? timer;
    private static int busy;
    private static bool tried, again, againAll;
    private static bool? available;
    private static bool? synthetic; // Antigravity running or OpenCode installed: looked up once, again on each refresh

    /// A look started or ended, or one account answered (the numbers may have changed).
    public static event Action? Updated;

    public static bool Busy => busy == 1;

    /// QA pictures and the recording mode: the numbers are made up (SetForQa).
    public static bool IsMadeUp => madeUp is not null;

    public static DateTime? Fetched { get; private set; }

    /// Claude Code, Codex, Antigravity or OpenCode is around, or an API key has a balance card (ApiBalances): the block
    /// shows only then. The CLIs are looked up once, again on each refresh (the lookups scan folders, and the home asks
    /// on every draw).
    public static bool Available => (available ??= Find() is not (null, null)) ||
        (madeUp is null && (ApiBalances.Wanted || Synthetic));

    /// Antigravity and OpenCode are not CLIs AiUsage.Find looks up: their own lookups are cached here, once and then
    /// again on each refresh (the home asks on every draw, and process and folder scans are not free).
    private static bool Synthetic => known.ContainsKey(AntigravityUsage.Id) || known.ContainsKey(OpenCodeUsage.Id) ||
        (synthetic ??= AntigravityUsage.Running || AntigravityUsage.FindCli() is not null || OpenCodeUsage.Available);

    /// The last look at this account gave nothing (signed out, or the CLI failed); its card keeps the old numbers.
    public static bool Failed(string id) => failed.Contains(id);

    /// What is known so far, in the accounts' order; a limit whose reset time has passed starts again from 0.
    /// The line under a card's name: the user's own words for the account (홈 편집 ✎), else its e-mail when one kind
    /// has more than one card (`all`: the cards shown); null = none. The card and the limit notices say the same.
    public static string? Who(UsageAccount a, List<UsageAccount> all) =>
        AiAccounts.Find(a.Id)?.Alias is { Length: > 0 } alias ? alias
        : all.Count(o => o.Name == a.Name) > 1 && a.Who is { Length: > 0 } mail ? mail : null;

    public static List<UsageAccount> Accounts
    {
        get
        {
            var now = DateTime.Now;
            // the API keys' balance cards after the accounts' (the recording mode's made-up cards have none)
            var source = madeUp ?? AiAccounts.All.Where(a => !a.Hidden).Select(a => known.GetValueOrDefault(a.Id)).OfType<UsageAccount>()
                .Concat(SyntheticCard(AntigravityUsage.Id, "Gemini"))
                .Concat(SyntheticCard(OpenCodeUsage.Id, "OpenCode"))
                .Concat(ApiBalances.Cards);
            return source.Select(a => a with { Limits = a.Limits.ConvertAll(l => l.Resets is { } r && r <= now ? l with { Percent = 0, Resets = null } : l) }).ToList();
        }
    }

    /// A synthetic card: its last numbers, or (when its first look failed) an empty one that carries the failure line,
    /// so a provider that never answered is not silent while the others have cards.
    private static IEnumerable<UsageAccount> SyntheticCard(string id, string name) =>
        known.TryGetValue(id, out var card) ? new[] { card }
        : failed.Contains(id) ? new[] { new UsageAccount(name, null, new(), DateTime.Now) { Id = id } }
        : Array.Empty<UsageAccount>();

    /// The timer (Host, once): the first look a little after start, then every Settings.UsageMinutes.
    public static void Start(Dispatcher ui)
    {
        timer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(20) };
        timer.Tick += (_, _) =>
        {
            Schedule();
            if (Wanted) _ = Refresh(all: false);
        };
        timer.Start();
    }

    /// Someone needs the numbers: the home block, the limit notices (App\Notices) or the usage file (UsageExport).
    private static bool Wanted
    {
        get
        {
            var s = Settings.Current;
            return Home.IsOn("usage") || (s.Notices && (s.NoticeLimit || s.NoticeRecover)) || UsageExport.On;
        }
    }

    /// The interval picked in the settings, counted from now.
    public static void Schedule()
    {
        if (timer is not null) timer.Interval = TimeSpan.FromMinutes(Settings.Current.UsageMinutes == 5 ? 5 : 10);
    }

    /// The home shows the block before the first timed look: ask now (QA runs have no timer and never ask).
    public static void FirstLook()
    {
        if (!tried && timer is not null) _ = Refresh();
    }

    /// `all` false (the timer): added accounts only when ExtraMinutes have passed since their last look. Asked while a
    /// look runs (a sign-in just ended, the ChatGPT way changed), one more pass follows it — over every account when
    /// any of those asks wanted all.
    public static async Task Refresh(bool all = true)
    {
        if (madeUp is not null)
        {
            Fetched = DateTime.Now; // the ↻ still answers, with the same numbers
            Updated?.Invoke();
            return;
        }
        if (Interlocked.Exchange(ref busy, 1) == 1)
        {
            again = true;
            againAll |= all;
            return;
        }
        tried = true;
        Updated?.Invoke();
        try
        {
            do
            {
                again = false;
                try
                {
                    await Pass(all);
                }
                catch (Exception e)
                {
                    Log.Error("ai usage", e); // this pass ends; one asked for while it ran still follows
                }
                all = againAll;
                againAll = false;
            }
            while (again);
        }
        finally
        {
            busy = 0;
            Updated?.Invoke();
        }
    }

    /// One look at the due accounts. The bookkeeping (asked, failed, known) happens on the UI thread only: here before
    /// the asks start and in Done after each; the asks themselves run on pool threads, Claude and ChatGPT side by side.
    private static async Task Pass(bool all)
    {
        var (claudeCli, codexCli) = Find();
        available = claudeCli is not null || codexCli is not null; // installed or removed since the last look
        bool antigravityOn = AntigravityUsage.Running || AntigravityUsage.FindCli() is not null;
        string? opencodeCli = OpenCodeUsage.FindCli();
        synthetic = antigravityOn || opencodeCli is not null; // and the two whose CLIs are looked up here
        if (!antigravityOn && (known.ContainsKey(AntigravityUsage.Id) || failed.Contains(AntigravityUsage.Id))) Forget(AntigravityUsage.Id);
        if (opencodeCli is null && (known.ContainsKey(OpenCodeUsage.Id) || failed.Contains(OpenCodeUsage.Id))) Forget(OpenCodeUsage.Id);
        var now = DateTime.Now;
        var due = AiAccounts.All.Where(a => !a.Hidden && (all || a.IsDefault || now - asked.GetValueOrDefault(a.Id) >= TimeSpan.FromMinutes(ExtraMinutes))).ToList();
        foreach (var a in due) asked[a.Id] = now;
        Func<AiAccount, Task<UsageAccount?>>? claude = claudeCli is null ? null : a => ClaudeUsage.Ask(claudeCli, a);
        bool light = Settings.Current.ChatGptUsage == "light";
        Func<AiAccount, Task<UsageAccount?>>? chatgpt = !light && codexCli is null ? null : a => AskChatGpt(a, codexCli, light);
        var c = Task.Run(() => Each(due.Where(a => a.Kind == "claude").ToList(), claude));
        var g = Task.Run(() => Each(due.Where(a => a.Kind == "chatgpt").ToList(), chatgpt));
        var antigravity = Task.Run(() => Each(new List<AiAccount> { new() { Id = AntigravityUsage.Id, Kind = AntigravityUsage.Id } },
            antigravityOn ? _ => AntigravityUsage.Ask() : null));
        var opencode = Task.Run(() => Each(new List<AiAccount> { new() { Id = OpenCodeUsage.Id, Kind = OpenCodeUsage.Id } },
            opencodeCli is null ? null : _ => OpenCodeUsage.Ask(opencodeCli)));
        var b = Task.Run(() => Balances()); // the API keys' balances beside them: one HTTPS request each, no CLI
        if (await c | await g | await antigravity | await opencode | await b) Fetched = DateTime.Now;
    }

    /// The API balance cards asked again; one provider's failure keeps its old card and the others'.
    private static async Task<bool> Balances()
    {
        try
        {
            return await ApiBalances.RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Error("api balances", e);
            return false;
        }
    }

    /// An API key was added, replaced or removed: only the balance cards are asked again (no CLI runs for that).
    public static async Task RefreshBalances()
    {
        if (madeUp is not null) return;
        if (await Task.Run(() => Balances())) Fetched = DateTime.Now;
        Updated?.Invoke();
    }

    /// If picked, the light way first; when it gives nothing (a token Bloom may not refresh ran out, the endpoint changed) Codex's
    /// own app-server, which refreshes its sign-in itself — not while tokens the light way refreshed still wait to be
    /// saved (CodexAuth.Unsaved), since Codex would send the spent refresh token.
    private static async Task<UsageAccount?> AskChatGpt(AiAccount a, string? codexCli, bool light)
    {
        if (light && await ChatGptLight.Ask(a) is { } answer) return answer;
        return codexCli is null || CodexAuth.Unsaved(a.Home) ? null : await CodexUsage.Ask(codexCli, a);
    }

    /// One account after another (a second CLI never runs beside the first); true when any answered. No CLI for the
    /// kind (`ask` null): nothing is asked and no account is called signed out.
    private static async Task<bool> Each(List<AiAccount> accounts, Func<AiAccount, Task<UsageAccount?>>? ask)
    {
        if (ask is null) return false;
        bool any = false;
        foreach (var a in accounts)
        {
            UsageAccount? r = null;
            if (AiAccounts.SignedIn(a))
            {
                try
                {
                    r = await ask(a);
                }
                catch (Exception e)
                {
                    Log.Error("ai usage " + a.Kind, e); // one account's failure leaves the others asked
                }
            }
            System.Windows.Application.Current?.Dispatcher.Invoke(() => Done(a, r));
            any |= r is not null;
        }
        return any;
    }

    /// An account's answer, on the UI thread: its card, or its sign-in marked as needed.
    private static void Done(AiAccount a, UsageAccount? r)
    {
        if (r is null)
        {
            failed.Add(a.Id);
            Updated?.Invoke();
            return;
        }
        failed.Remove(a.Id);
        known[a.Id] = r with { Id = a.Id };
        if (r.Who is { Length: > 0 } who && who != a.Email)
        {
            a.Email = who;
            Settings.Save();
        }
        Updated?.Invoke();
    }

    /// A sign-in just finished: the account is due at once (its last failed look no longer counts); the other added ones
    /// wait for their own time.
    public static void SignedIn(string id)
    {
        asked.Remove(id);
        failed.Remove(id);
        _ = Refresh(all: false);
    }

    /// An account left the list: its card goes too.
    public static void Forget(string id)
    {
        known.Remove(id);
        asked.Remove(id);
        failed.Remove(id);
        Updated?.Invoke();
    }

    /// QA pictures and the recording mode: made-up numbers instead of the PC's own; nothing is asked from then on.
    public static void SetForQa(params UsageAccount[] accounts)
    {
        madeUp = accounts.Select((a, i) => a.Id.Length > 0 ? a : a with { Id = "qa" + i }).ToList();
        available = true;
        tried = true;
        Fetched = DateTime.Now;
    }

    /// A QA picture of a signed-out card: the account counts as failed (SetForQa's accounts only).
    public static void FailForQa(string id) => failed.Add(id);

    private static (string? claude, string? codex) Find() => (ClaudeSession.FindCli(Settings.Current.ClaudePath), CodexSession.FindCli(Settings.Current.CodexPath));
}
