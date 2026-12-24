using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Windows;
using Apfs.Windows.Reporting;
using Apfs.Windows.Tray;

namespace Apfs.Tray.Ui;

/// <summary>
/// Raporlama onayı (Ek A M2; 1.8.0'a kadar WinForms ConsentForm); ne zaman ve kime sorulduğu <see cref="ConsentPrompt"/>. Ne gönderildiği
/// ve neyin asla gönderilmediği listelenir, örnek bir rapor gösterilebilir. "Evet" ile "Hayır" AYNI boyda; "Evet" programın öbür birincil
/// düğmeleri gibi vurgu dolgulu (kullanıcı 2026-12-24; önceden ikisi de çerçeveliydi), "Hayır" olağan düğme. Ana
/// pencere öndeyken açılırsa "Evet" varsayılan odaktır (kullanıcı kararı 2026-11-07); kendiliğinden açılırsa (1.9.9) pencere klavyeyi
/// almaz ve varsayılan düğmesi yoktur: başka yere yazarken basılan Enter izin sayılmasın. Ekranın ortasında, görev çubuğunda, en
/// üstte DEĞİL (sahipliyken de). Kapatılırsa (Esc, X) cevap verilmemiş sayılır ve hiçbir şey toplanmaz.
/// </summary>
internal sealed class ConsentWindow : DialogWindow
{
    private bool? _answer;
    private readonly Button _yes;
    private readonly bool _unattended;

    private ConsentWindow(Window? owner, ConsentAsk ask, bool unattended) : base(Branding.ProductName, owner, topmost: false, inTaskbar: true, centerOnScreen: true)
    {
        _unattended = unattended;
        ContentWidth = 512;
        var body = new StackPanel();
        body.Children.Add(UiKit.Heading(WinText.U("Consent.Heading", Branding.ProductName), 20));
        if (ask == ConsentAsk.Again) body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.Again", WinText.U("Consent.No"))), 0, 8, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.Text", Branding.ProductName)), 0, 8, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.SentHeading"), strong: true), 0, 14, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.SentList"), role: Role.InkSoft), 0, 4, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.NeverHeading"), strong: true), 0, 10, 0, 0));
        body.Children.Add(UiKit.Margin(UiKit.Text(WinText.U("Consent.NeverList"), role: Role.InkSoft), 0, 4, 0, 0));
        var links = new WrapPanel();
        links.Children.Add(UiKit.Margin(UiKit.Link(WinText.U("Consent.Sample"), () => UiKit.Later(async () => await SentWindow.ShowSampleAsync(this))), 0, 0, 16, 0));
        links.Children.Add(PrivacyLink());
        body.Children.Add(UiKit.Margin(links, 0, 10, 0, 0));
        _yes = Button(WinText.U("Consent.Yes"), ButtonKind.Accent, () => { _answer = true; Close(); });
        var no = Button(WinText.U("Consent.No"), ButtonKind.Secondary, () => { _answer = false; Close(); });
        Layout(body, _yes, no);
    }

    /// <summary>Varsayılan düğme "Evet" (odak bir düğmede değilken Enter); kendiliğinden açılan pencerede yok.</summary>
    protected override void OnEnter()
    {
        if (_unattended) return;
        _answer = true;
        Close();
    }

    /// <summary>Gizlilik açıklaması bağlantısı (Ayarlar da kullanır, kendi metniyle).</summary>
    public static TextBlock PrivacyLink(string? text = null) => UiKit.Link(text ?? WinText.U("Consent.Privacy"), ReportClient.PrivacyUrl);

    /// <param name="owner">Ana pencere görünürse o, değilse null.</param>
    /// <returns>true: evet, false: hayır, null: cevaplanmadı (kapatıldı).</returns>
    public static async Task<bool?> AskAsync(Window? owner, ConsentAsk ask)
    {
        bool unattended = owner is not { IsActive: true };
        var w = new ConsentWindow(owner, ask, unattended);
        await w.ShowAndWaitAsync(w._yes, activate: !unattended);
        return w._answer;
    }
}

/// <summary>
/// Gönderilen son raporlar, gönderildiği biçimiyle (en yenisi başta; salt okunur) ya da onay sorusunun örnek raporu (1.9.9). "Kapat" ve
/// Esc kapatır (Ek A N5). Sorulan bir sorunun raporu da böyle gösterilir.
/// </summary>
internal sealed class SentWindow : DialogWindow
{
    private readonly Button _close;

    private SentWindow(Window? owner, string title, string intro, IReadOnlyList<string> lines) : base(title, owner)
    {
        ContentWidth = 600;
        var body = new StackPanel();
        body.Children.Add(UiKit.Text(intro));
        var pretty = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var text = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 360, Margin = new Thickness(0, 12, 0, 0),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join("\r\n\r\n", Enumerable.Reverse(lines).Select(l =>
            {
                try { return JsonNode.Parse(l)!.ToJsonString(pretty).Replace("\n", "\r\n"); } catch (JsonException) { return l; }
            })),
        };
        if (lines.Count > 0) body.Children.Add(text);
        _close = Button(WinText.U("Action.Close"), ButtonKind.Secondary, Close);
        Layout(body, _close);
    }

    public static Task ShowAsync(Window? owner, SentLog sent)
    {
        var lines = sent.Read();
        var w = new SentWindow(owner, WinText.U("Sent.Title"), lines.Count == 0 ? WinText.U("Sent.None") : WinText.U("Sent.Intro"), lines);
        return w.ShowAndWaitAsync(w._close); // açılışta seçim yok: odak "Kapat"ta
    }

    /// <summary>"Sorunu bildir"e basılırsa gönderilecek olanın aynısı (1.9.9).</summary>
    public static Task ShowProblemAsync(Window? owner, IReadOnlyList<JsonObject> reports)
    {
        var w = new SentWindow(owner, WinText.U("Problem.ShowReport"), WinText.U("Problem.ShowIntro", WinText.U("Problem.Report")), [.. reports.Select(r => r.ToJsonString()).Reverse()]);
        return w.ShowAndWaitAsync(w._close);
    }

    /// <summary>Örnek rapor: bu bilgisayarın gerçek sürüm bilgileri, uydurma bir disk; hiçbir yere kaydedilmez ve gönderilmez.</summary>
    public static Task ShowSampleAsync(Window? owner)
    {
        var w = new SentWindow(owner, WinText.U("Consent.Sample"), WinText.U("Consent.SampleIntro"), [ReportEvents.Sample().ToJsonString()]);
        return w.ShowAndWaitAsync(w._close);
    }
}
