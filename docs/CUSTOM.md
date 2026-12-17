# This fork's custom changes

`upstream` is the official repository (`hyeon1035298/Bloom`); `origin` is this fork. This checkout carries a few
local features on top of the official tag, so an upstream update stays a short rebase:

```
3467217  official 1.17.0
    └── Custom: usage pace, OpenCode usage card, River and Inception providers, Win key hook diagnostics
          └── Custom: 1.17.0-custom.1 identification and notes
                └── Fix OpenCode failure card and home edit tools
                └── Custom: Claude Duet and Muse usage cards, export, diagnostics
```

## What is custom

- **AI usage pace**: each limit shows how far use sits from the straight-line pace ("10%p under", "+8%p over",
  "on the 20% pace") and a tick on the bar marks where the line is. Used and remaining modes both work; the tick's
  over/under colour is decided from actual use, never from the mirrored marker position.
- **OpenCode usage card**: OpenCode through its v2 `auth.json` (`opencode-go`, type `api`) first, then the older CLI
  database. It is a synthetic card: no rename or reorder controls, and a failure says how to refresh it instead of
  offering a sign-in button.
  - The v2 auth file is chosen in this order: `XDG_DATA_HOME\opencode\auth.json` when `XDG_DATA_HOME` is set (that
    profile only), else `%USERPROFILE%\.local\opencode-v2-home\data\opencode\auth.json` (the opencode shim used on
    this PC), then `%USERPROFILE%\.local\share\opencode\auth.json`, then `%LOCALAPPDATA%\opencode\auth.json`. A file
    without a usable `opencode-go` entry is skipped. A v2 HTTP failure does not fall back to v1 (no silent account
    switch); the card keeps its last numbers.
- **River and Inception API providers**: River's own inference endpoint with the current DeepSeek release preferred,
  and Inception's `mercury-3`.
- **Claude Duet credit card**: the Duet promotional credit ($500/week) from claude.ai's web usage response. Neither
  `claude -p /usage` nor the OAuth usage API carries it on an eligible Pro account (every credit block there is null),
  so the card asks `claude.ai/api/organizations/{org}/usage?cedar_ember=1` with a `sessionKey` cookie the user pastes
  in 설정 > AI 계정 > 웹 사용량 카드 (DPAPI-encrypted through `ApiKeys` under `web-claude`, sent only to claude.ai).
  The dollar pool is found by scanning the response for a `limit_dollars` block (a `duet` block first, then the $500
  pool), shown as a weekly limit row plus a "$used / $limit" balance line. A card whose limit is not $500 is named
  Claude Credits instead of Claude Duet. The promo ends 2027-01-09 (UTC); a response with no pool gives no numbers.
- **Muse (muse.ai) card**: the Free plan's weekly allowance and additional tokens, read the way muse.ai's settings
  dialog reads them — a POST of its `fetchSubscriptionAction` server action with the pasted muse.ai Cookie header
  (DPAPI-encrypted through `ApiKeys` under `web-muse`). The action id changes on every deploy: it is kept from the
  last accepted answer and rediscovered from the page chunks when muse.ai refuses it. Protocol mirrors CodexBar's
  bundled `museai.js` provider.
- **Usage export includes the synthetic cards**: `ai-usage.json` now also carries OpenCode, Duet and Muse entries
  (limits, sign-in state, and the balance label/amount text) beside the account cards, so other programs on this PC
  can show them too. Feeds the Paseo Usage Monitor plugin's `bloom` file-source provider registered in
  `~/.paseo/usage-limits.json`.
- **Win key hook diagnostics**: `win-key: consumed=… posted=… post-failed=… fired=… requested=…` is logged every 15 s
  while the ordinary hook is on. `requested` counts only the hook's own taps, not the Alt+Space hotkey. A failed
  handoff passes the key through instead of swallowing it. The elevated helper is not counted.

Antigravity usage is no longer a custom file: official 1.8.6 added the `agy` CLI card, and 1.14.4 owns that
implementation (including Gemini and third-party model pages). The old custom language-server client was dropped
during this rebase so the two do not fight over the same card.

## Version and updates

- `<Version>` stays `1.17.0` so the official release notes and update check keep working. The custom build is marked
  only by `<InformationalVersion>1.17.0-custom.1</InformationalVersion>` (no `+<commit>` suffix).
- 설정 › 정보 still shows `1.17.0`, because `ReleaseNotes.Current` reads the numeric assembly version.
- **Do not install this build with the setup file if the custom features must survive**: the installed app updates
  itself from the official repository and an official release would replace it. Development runs with
  `Bloom.exe --data <folder>` do not update themselves.
- Releasing this fork would need a separate review of the updater and release-note source.

## Updating from upstream

1. `git fetch upstream`
2. `git switch -c update/upstream-<version> upstream/main`
3. Apply the custom patch with both endpoints pinned (never `HEAD` after switching):

   ```powershell
   git diff --binary --full-index --output="$env:TEMP\custom.patch" <last-base> <custom-head> -- . ':(exclude)tests' ':(exclude)CHANGELOG.md' ':(exclude)src/Bloom/Bloom.csproj'
   git apply --3way "$env:TEMP\custom.patch"
   ```

4. Resolve conflicts in `AiUsage.cs`, `HomeViews.cs`, `Core/Home.cs`, `Host.cs`, `SettingsView.Accounts.cs` and
   `Bloom.csproj` (River/Inception and the Win key hook have been stable).
5. Keep the custom commits above; bump `1.17.0-custom.N` when the custom side changes.
6. Build and test (below), then switch `main` only after the result is verified.

## Tests and QA

Upstream keeps `tests/` out of the repository. This checkout keeps two untracked copies (both in `.git/info/exclude`):
`tests-local/` (adapted to the current APIs) and `tests-original/` (pristine, from the last custom base).

```powershell
dotnet build src\Bloom\Bloom.csproj -c Debug
dotnet run --project tests-local\Bloom.Tests      # "all N passed", exit code = failures
```

Usage-card pictures over made-up numbers only (safe to look at and share):

```powershell
Bloom.exe --capture <folder> --qa-set customusage --data <temp> --lang en
Bloom.exe --capture <folder> --qa-set usagecards --data <temp> --lang en
```

The `home` and `usage` sets read this PC's real home data and collectors; their screenshots and `usage.txt` can hold
account information, so do not share them.
