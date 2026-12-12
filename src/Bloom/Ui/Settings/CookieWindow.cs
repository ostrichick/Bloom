using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Bloom.Search;

namespace Bloom.Ui;

/// 설정 > AI 계정's web-card cookie entry (DuetUsage, MuseAiUsage), on the same surface as ApiKeyWindow: a masked
/// field (the cookie is never shown, not even while pasted), a link to the site, 저장 · 취소. Enter saves, Esc cancels.
internal sealed class CookieWindow : Window
{
    private readonly PasswordBox field;
    private string? result;

    private CookieWindow(Window? owner, string title, string body, string linkText, string linkUrl)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = owner is null;
        if (owner is { IsVisible: true }) Owner = owner;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        Background = Theme.P.Solid;
        Shots.TrackIcon(this);

        var stack = new StackPanel { Margin = new Thickness(28, 22, 28, 20) };
        stack.Children.Add(Theme.T(Title, 17, Theme.P.Text, Theme.Semi));
        var how = Theme.T(body, 13.5, Theme.P.TextDim, Theme.Regular, false);
        how.TextWrapping = TextWrapping.Wrap;
        how.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(how);
        field = new PasswordBox
        {
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(10, 7, 10, 7),
            FontSize = 13.5,
            Background = Theme.P.Card,
            Foreground = Theme.P.Text,
            BorderBrush = Theme.P.CardLine,
            CaretBrush = Theme.P.Text,
        };
        stack.Children.Add(field);
        var page = ToolUi.TextButton(linkText, () => Launch.Open(linkUrl));
        page.HorizontalAlignment = HorizontalAlignment.Left;
        page.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(page);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var save = ActionButton.Make(Tr("저장", "Save"), true, Save);
        save.Margin = new Thickness(8, 6, 0, 0);
        buttons.Children.Add(save);
        var cancel = ActionButton.Make(Tr("취소", "Cancel"), false, Close);
        cancel.Margin = new Thickness(8, 6, 0, 0);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        Content = new Border { Background = Theme.P.Solid, Child = stack };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Enter) Save();
            else return;
            e.Handled = true;
        };
        SourceInitialized += (_, _) => Shots.SolidCaption(this);
        Loaded += (_, _) => field.Focus();
    }

    private void Save()
    {
        if (field.Password.Trim().Length == 0) return;
        result = field.Password.Trim();
        Close();
    }

    /// Asks for the cookie; null when cancelled.
    public static string? Ask(Window? owner, string title, string body, string linkText, string linkUrl)
    {
        var w = new CookieWindow(owner, title, body, linkText, linkUrl);
        w.ShowDialog();
        return w.result;
    }
}
