using System.Windows;
using System.Windows.Controls;
using Apfs.Windows;
using Apfs.Windows.Tray;

namespace Apfs.Tray.Ui;

/// <summary>
/// "Sorunu bildir" (1.9.9): otomatik raporlara izin vermemiş kullanıcıya tek bir sorun. Ne olduğu, geliştiricinin isteği, gidecek raporun aynısı
/// ("Raporu göster"). İki düğme aynı boyda; otomatik raporlara izin isteyen kutu YOK. Kendiliğinden açılınca klavyeyi almaz, varsayılan
/// düğmesi yoktur, en üstte değildir ve öbür pencereleri kilitlemez; kullanıcının başlattığı işin hatasında uyarı kutusunun yerine gelir, odak
/// "Sorunu bildir"dedir (Enter yalnız odaktaki düğmeyi basar). Esc ve kapatma "Bildirme"dir.
/// </summary>
internal sealed class ProblemWindow : DialogWindow
{
    private bool _report;
    private readonly Button _yes;

    private ProblemWindow(Window? owner, ProblemPrompt prompt, bool unattended)
        : base(Branding.ProductName, owner, modal: !unattended, topmost: unattended ? false : null, inTaskbar: unattended ? true : null, centerOnScreen: unattended)
    {
        ContentWidth = 512;
        var texts = new StackPanel();
        texts.Children.Add(UiKit.Heading(prompt.Heading, 20));
        if (!string.IsNullOrEmpty(prompt.Text)) texts.Children.Add(UiKit.Margin(UiKit.Text(prompt.Text), 0, 8, 0, 0));
        // Aynı sıralarda çıkan sorunlar tek pencerede: hepsi gider, metin bunu söyler
        bool many = prompt.Reports.Count > 1;
        if (many) texts.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Problem.Count", prompt.Reports.Count)), 0, 8, 0, 0));
        texts.Children.Add(UiKit.Margin(UiKit.Text(many ? WinText.U("Problem.AskMany", Branding.ProductName) : WinText.U("Problem.Ask", Branding.ProductName)), 0, 12, 0, 0));
        var links = new WrapPanel();
        links.Children.Add(UiKit.Margin(UiKit.Link(WinText.U("Problem.ShowReport"), () => UiKit.Later(async () => await SentWindow.ShowProblemAsync(this, prompt.Reports))), 0, 0, 16, 0));
        links.Children.Add(ConsentWindow.PrivacyLink());
        texts.Children.Add(UiKit.Margin(links, 0, 10, 0, 0));

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = MessageWindow.WarningIcon();
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 2, 16, 0);
        body.Children.Add(icon);
        Grid.SetColumn(texts, 1);
        body.Children.Add(texts);

        _yes = Button(WinText.U("Problem.Report"), ButtonKind.Accent, () => { _report = true; Close(); });
        Layout(body, _yes, Button(WinText.U("Problem.DontReport"), ButtonKind.Secondary, Close));
    }

    /// <returns>"Sorunu bildir"e basıldı.</returns>
    public static async Task<bool> AskAsync(Window? owner, ProblemPrompt prompt, bool unattended)
    {
        var w = new ProblemWindow(owner, prompt, unattended);
        await w.ShowAndWaitAsync(w._yes, activate: !unattended);
        return w._report;
    }
}
