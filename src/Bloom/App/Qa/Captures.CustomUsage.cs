using System;
using System.Threading.Tasks;
using Bloom.Ai;
using Bloom.Core;
using Bloom.Ui;

namespace Bloom.App;

/// `--qa-set customusage`: the home's AI usage cards over made-up numbers, with the custom Antigravity, OpenCode,
/// Duet and Muse cards beside Claude and ChatGPT: used and remaining, dark and light, then the Muse card failed
/// beside the rest.
internal static partial class Captures
{
    private static async Task CustomUsageScreens(Host host, Launcher w, string dir)
    {
        Settings.Current.Home = null;
        var resets = DateTime.Now.AddHours(3);
        AiUsage.SetForQa(
            new UsageAccount("Claude", "Max", new() { new("5시간", 32, resets, UsageLimit.SessionMins), new("주간", 47, resets, UsageLimit.WeekMins) }, DateTime.Now) { Id = AiAccounts.DefaultClaude, Who = "work@example.com" },
            new UsageAccount("ChatGPT", "Pro 200", new() { new("주간", 21, resets, UsageLimit.WeekMins) }, DateTime.Now) { Id = AiAccounts.DefaultChatGpt, Who = "work@example.com" },
            new UsageAccount("Gemini", null, new() { new("5시간", 30, resets, UsageLimit.SessionMins), new("주간", 62, resets, UsageLimit.WeekMins) }, DateTime.Now) { Id = AiAccounts.DefaultGemini },
            new UsageAccount("OpenCode", "Go", new() { new("5시간", 10, resets, UsageLimit.SessionMins), new("주간", 25, resets, UsageLimit.WeekMins), new("월간", 55, DateTime.Now.AddDays(12), 30 * 1440) }, DateTime.Now) { Id = OpenCodeUsage.Id },
            new UsageAccount("Claude Duet", null, new() { new("Duet 크레딧", 15.8, resets, UsageLimit.WeekMins) }, DateTime.Now) { Id = DuetUsage.Id, Balance = new UsageBalance("사용", "$78.90 / $500.00", "Claude Duet credit") },
            new UsageAccount("Muse", "무료 요금제", new() { new("주간", 30, resets, UsageLimit.WeekMins) }, DateTime.Now) { Id = MuseAiUsage.Id, Balance = new UsageBalance("추가 토큰", "300억개 남음", "Additional tokens") });
        foreach (bool left in new[] { false, true })
        {
            Settings.Current.UsageLeft = left;
            foreach (string theme in new[] { "dark", "light" })
            {
                Theme.Apply(theme);
                await Shot(w, dir, $"{theme}-customusage-{(left ? "left" : "used")}", Mode.Root, "", 900);
            }
        }
        Settings.Current.UsageLeft = false;
        AiUsage.FailForQa(AiAccounts.DefaultGemini);
        AiUsage.FailForQa(OpenCodeUsage.Id);
        AiUsage.FailForQa(MuseAiUsage.Id);
        Theme.Apply("dark");
        await Shot(w, dir, "dark-customusage-failed", Mode.Root, "", 900);
    }
}
