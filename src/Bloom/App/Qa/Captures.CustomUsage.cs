using System;
using System.Threading.Tasks;
using Bloom.Ai;
using Bloom.Core;
using Bloom.Ui;

namespace Bloom.App;

/// `--qa-set customusage`: the home's AI usage cards over made-up numbers, with the custom Antigravity and OpenCode
/// cards beside Claude and ChatGPT: used and remaining, dark and light, then both synthetic cards failed.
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
            new UsageAccount("OpenCode", "Go", new() { new("5시간", 10, resets, UsageLimit.SessionMins), new("주간", 25, resets, UsageLimit.WeekMins), new("월간", 55, DateTime.Now.AddDays(12), 30 * 1440) }, DateTime.Now) { Id = OpenCodeUsage.Id });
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
        Theme.Apply("dark");
        await Shot(w, dir, "dark-customusage-failed", Mode.Root, "", 900);
    }
}
