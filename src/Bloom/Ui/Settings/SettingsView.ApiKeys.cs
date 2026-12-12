using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Bloom.Ai;
using Bloom.Core;
using Bloom.Search;

namespace Bloom.Ui;

/// 설정 > AI 계정's API keys: a line per provider with a key (ApiProviders), a click opens its menu (test and refresh
/// the models, change the key, remove it); the ones without a key in one list (API 키 추가…) that asks for the key.
/// The key itself is never shown; the line says only that one is stored.
internal sealed partial class SettingsView
{
    private void ApiKeyRows(string filter)
    {
        Header(Tr("API 키", "API Keys"));
        var missing = new List<ApiProvider>();
        foreach (var p in ApiProviders.All)
        {
            if (collected is not null || !ApiKeys.Has(p.Id)) // collecting reads no keys
            {
                missing.Add(p);
                continue;
            }
            int count = ApiCatalog.Models(p.Id).Count;
            string status = ApiCatalog.Refreshing(p.Id) ? Tr("모델 목록 불러오는 중…", "Loading model list…")
                : ApiCatalog.Failure(p.Id) is { } failure ? failure.Split('\n')[0]
                : Tr($"키 저장됨 · 모델 {count}개 · 이 PC에만 암호화 저장", $"Key saved · {count} models · Encrypted on this PC only");
            var provider = p;
            Add(p.Name, status, null, () => ApiKeyMenu(provider), null, filter);
        }
        if (missing.Count == 0) return;
        // the providers with no key in one list: picking one asks for its key (ApiKeyWindow); their names find the line
        string sub = Tr($"키가 없는 제공자: {string.Join(", ", missing.Select(p => p.Name))}", $"Providers without a key: {string.Join(", ", missing.Select(p => p.Name))}");
        if (Record(Tr("API 키 추가…", "Add API Key…"), sub, filter)) return;
        var dd = new Dropdown(missing.Select(p => (p.Id, p.Name, (string?)null)).ToArray(), Tr("제공자 고르기", "Choose Provider"));
        dd.Picked += id =>
        {
            if (missing.Find(p => p.Id == id) is { } p) EnterApiKey(p);
            RebuildSoon(); // the list shows its prompt again (or the new key's line)
        };
        dropdowns.Add(dd);
        Add(Tr("API 키 추가…", "Add API Key…"), sub, dd, dd.Open, null, filter);
    }

    /// No key yet: the key entry. Else: test (the model list asked again), another key, or no key.
    private void ApiKeyMenu(ApiProvider p)
    {
        var owner = Window.GetWindow(this);
        if (!ApiKeys.Has(p.Id))
        {
            EnterApiKey(p);
            return;
        }
        switch (ConfirmWindow.Ask(owner, p.Name, Tr($"이 PC에만 암호화하여 저장된 키 · {p.Name}에 보내는 요청에만 사용", $"Key encrypted and stored only on this PC · Used only for requests to {p.Name}"),
            (Tr("연결 테스트 · 모델 새로 고침", "Test Connection · Refresh Models"), MessageBoxResult.OK),
            (Tr("키 바꾸기", "Change Key"), MessageBoxResult.Yes),
            (Tr("키 삭제", "Delete Key"), MessageBoxResult.No),
            (Tr("닫기", "Close"), MessageBoxResult.Cancel)))
        {
            case MessageBoxResult.OK:
                _ = RefreshApiModels(p);
                break;
            case MessageBoxResult.Yes:
                EnterApiKey(p);
                break;
            case MessageBoxResult.No:
                if (ConfirmWindow.Ask(owner, Tr("키 삭제", "Delete Key"), Tr($"이 PC에서 {p.Name} API 키와 모델 목록을 삭제합니다.", $"Delete the {p.Name} API key and model list from this PC."),
                    (Tr("삭제", "Delete"), MessageBoxResult.Yes), (Tr("취소", "Cancel"), MessageBoxResult.No)) != MessageBoxResult.Yes) break;
                ApiCatalog.Forget(p.Id); // at once: a refresh under way publishes nothing
                _ = RemoveApiKey(p);
                break;
        }
    }

    private async Task RemoveApiKey(ApiProvider p)
    {
        await ApiKeys.RemoveAsync(p.Id); // DPAPI and the file off the UI thread
        ApiBalances.Forget(p.Id); // its card on the home goes with it
        if (p.Balance != ApiBalanceWay.None) _ = AiUsage.RefreshBalances();
        Build(lastFilter);
    }

    private void EnterApiKey(ApiProvider p)
    {
        if (ApiKeyWindow.Ask(Window.GetWindow(this), p) is not { } key) return;
        _ = StoreApiKey(p, key);
    }

    private async Task StoreApiKey(ApiProvider p, string key)
    {
        await ApiKeys.SetAsync(p.Id, key); // stored before the look, which reads it
        ApiCatalog.ClearUnusable(p.Id); // models the old key was refused may open to this one
        Build(lastFilter);
        if (p.Balance != ApiBalanceWay.None)
        {
            ApiBalances.Forget(p.Id); // another key's balance is not this one's
            _ = AiUsage.RefreshBalances(); // its card on the home, from the new key (no CLI is asked for it)
        }
        await RefreshApiModels(p);
    }

    /// Asks the provider for its models with the stored key (the key's test) and tells how it went; a look that a newer
    /// one (another key, a removal) overtook says nothing.
    private async Task RefreshApiModels(ApiProvider p)
    {
        var (current, error) = await ApiCatalog.RefreshAsync(p);
        if (!current) return;
        Build(lastFilter);
        int count = ApiCatalog.Models(p.Id).Count;
        ConfirmWindow.Tell(Window.GetWindow(this), p.Name, error ?? Tr($"연결되었습니다. 모델 {count}개를 불러왔습니다.", $"Connected. Loaded {count} models."));
    }

    /// One web usage card's cookie line (설정 > AI 계정, after the API keys): a click opens its menu (change or remove
    /// the cookie), the ones without a cookie ask for it (CookieWindow). The cookie itself is never shown; the line
    /// says only that one is stored, encrypted on this PC like an API key (ApiKeys).
    private void WebCookieRow(string title, string missing, string keyId, string cardId, string pageUrl, string howto, string filter)
    {
        bool has = collected is null && ApiKeys.Has(keyId); // collecting reads no keys
        string status = has ? Tr("쿠키 저장됨 · 이 PC에만 암호화 저장", "Cookie saved · Encrypted on this PC only") : missing;
        Add(title, status, null, () => WebCookieMenu(title, keyId, cardId, pageUrl, howto), null, filter);
    }

    /// No cookie yet: the paste entry. Else: another cookie, or the cookie removed (the card goes with it).
    private void WebCookieMenu(string title, string keyId, string cardId, string pageUrl, string howto)
    {
        var owner = Window.GetWindow(this);
        if (!ApiKeys.Has(keyId))
        {
            EnterWebCookie(title, keyId, cardId, pageUrl, howto);
            return;
        }
        switch (ConfirmWindow.Ask(owner, title, Tr("이 PC에만 암호화하여 저장된 쿠키 · 사용량 조회에만 사용", "Cookie encrypted and stored only on this PC · Used only to read usage"),
            (Tr("쿠키 바꾸기", "Change Cookie"), MessageBoxResult.OK),
            (Tr("쿠키 삭제", "Delete Cookie"), MessageBoxResult.No),
            (Tr("닫기", "Close"), MessageBoxResult.Cancel)))
        {
            case MessageBoxResult.OK:
                EnterWebCookie(title, keyId, cardId, pageUrl, howto);
                break;
            case MessageBoxResult.No:
                if (ConfirmWindow.Ask(owner, Tr("쿠키 삭제", "Delete Cookie"), Tr("이 PC에서 저장된 쿠키를 삭제합니다. 홈의 카드도 함께 사라집니다.", "Deletes the cookie stored on this PC. Its Home card goes with it."),
                    (Tr("삭제", "Delete"), MessageBoxResult.Yes), (Tr("취소", "Cancel"), MessageBoxResult.No)) != MessageBoxResult.Yes) break;
                _ = RemoveWebCookie(keyId, cardId);
                break;
        }
    }

    private void EnterWebCookie(string title, string keyId, string cardId, string pageUrl, string howto)
    {
        if (CookieWindow.Ask(Window.GetWindow(this), title, howto, Tr("사이트 열기", "Open Site"), pageUrl) is not { } cookie) return;
        _ = StoreWebCookie(keyId, cardId, cookie);
    }

    private async Task StoreWebCookie(string keyId, string cardId, string cookie)
    {
        await ApiKeys.SetAsync(keyId, cookie); // stored before the look, which reads it
        AiUsage.Forget(cardId); // the old card (or its failure line) goes until the new look answers
        Build(lastFilter);
        _ = AiUsage.Refresh();
    }

    private async Task RemoveWebCookie(string keyId, string cardId)
    {
        await ApiKeys.RemoveAsync(keyId); // DPAPI and the file off the UI thread
        AiUsage.Forget(cardId); // its card on the home goes with it
        Build(lastFilter);
    }
}
