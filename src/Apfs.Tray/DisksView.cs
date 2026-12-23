using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using Apfs.Localization;
using Apfs.Tray.Ui;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Tray;

namespace Apfs.Tray;

/// <summary>
/// Ana pencerenin Diskler içeriği: üstte "Diskler" + (bilinen daha yeni sürüm varken) vurgulu "Güncellemeyi yükle" + yeniden tara /
/// ayarlar (simge düğmeleri; metinleri araç ipucu), disk listesi, (bir kez) destek satırı, altta dil + "Hashido güncel" ya da "X sürümü
/// çıktı" ve 橋戸 imzası (Ek A C2–C5; 1.9.5 surum195Plan P2: önceki alt bağlantı kalktı).
/// </summary>
internal sealed class DisksView
{
    private readonly MainWindow _main;
    private readonly DiskList _list;
    private readonly ActionButton _rescan;
    private readonly ActionButton _install;
    private readonly FrameworkElement _status;
    private readonly TextBlock _statusIcon;
    private readonly TextBlock _statusText;
    private readonly FrameworkElement _support;
    private readonly FrameworkElement _foot;
    private readonly Thickness _rootMargin;

    public DisksView(MainWindow main)
    {
        _main = main;
        var app = main.Controller;
        var root = new Grid { Margin = new Thickness(24, 8, 20, 12) };
        _rootMargin = root.Margin;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        View = root;

        // Üst: "Diskler" + "Güncellemeyi yükle" + simge düğmeleri. Izgara + sarılan panel: güncelleme düğmesi kalan genişliğe sığmazsa
        // (uzun dil, en dar pencere) başlığın altına iner (Ayarlar başlığının deseni); simge düğmeleri ilk satırın hizasında kalır
        var head = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        _rescan = new ActionButton(WinText.U("Action.Rescan"), ButtonKind.Quiet, "", iconOnly: true, iconSize: 17) { BusyText = WinText.U("Action.Rescanning") };
        _rescan.Invoked += async () => await app.RescanAsync();
        // Disk görüntüsü (1.9.8): dosya mı paket klasörü mü (Windows'un penceresi ikisini birden seçtirmez) küçük menüden
        var image = new ActionButton(WinText.U("Action.OpenImage"), ButtonKind.Quiet, "\uE8E5", iconOnly: true, iconSize: 17);
        var imageMenu = new ContextMenu
        {
            PlacementTarget = image, Placement = PlacementMode.Bottom, FontFamily = Look.BodyFont, FontSize = 14,
            Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
        };
        imageMenu.Items.Add(ImageItem(WinText.U("Image.MenuFile"), () => ImagePicker.OpenFilesAsync(app, _main)));
        imageMenu.Items.Add(ImageItem(WinText.U("Image.MenuFolder"), () => ImagePicker.OpenFoldersAsync(app, _main)));
        image.Invoked += () => imageMenu.IsOpen = true;
        var settings = new ActionButton(WinText.U("Action.Settings"), ButtonKind.Quiet, "", iconOnly: true, iconSize: 17);
        settings.Invoked += main.OpenSettings;
        buttons.Children.Add(image);
        buttons.Children.Add(_rescan);
        buttons.Children.Add(settings);
        Grid.SetColumn(buttons, 1);
        head.Children.Add(buttons);
        var title = new WrapPanel { Orientation = Orientation.Horizontal };
        var heading = UiKit.Heading(WinText.U("Main.Disks"), 30);
        heading.VerticalAlignment = VerticalAlignment.Center;
        heading.Margin = new Thickness(0, 0, 16, 0);
        title.Children.Add(heading);
        // Yeni sürüm bilindiği sürece HEP görünür (P2.1); tıklama = "şimdi güncelle" akışı (onay yalnız takılı disk varken). Kendi animasyonumuz yok
        _install = new ActionButton(WinText.U("Action.InstallUpdate"), ButtonKind.Accent, "\uE896")
        {
            Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 2),
        };
        _install.Invoked += async () => { if (main.Features is { } f) await f.UpdateNowAsync(app, _main); };
        title.Children.Add(_install);
        head.Children.Add(title);
        double line = heading.FontFamily.LineSpacing * heading.FontSize;
        buttons.Margin = new Thickness(8, Math.Max(0, (line - _rescan.Height) / 2), 0, 0);
        root.Children.Add(head);

        // Liste
        _list = new DiskList(app, compact: false, () => _main);
        _list.View.Margin = new Thickness(0, 0, 4, 0);
        var scroll = new ScrollViewer { Content = _list.View, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 4, 0), Focusable = false };
        Motion.SmoothWheel(scroll);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // Destek satırı (P2.4, bir kez): kart görünümlü sakin satır; "Sponsor ol" ya da × bir daha göstermez
        _support = SupportLine();
        Grid.SetRow(_support, 2);
        root.Children.Add(_support);

        // Alt: geçerli dilin kendi dilindeki adı (tıklayınca seçim menüsü), sağda küçük 橋戸 imzası
        var foot = new DockPanel { Margin = new Thickness(0, 8, 4, 0) };
        var signature = new TextBlock
        {
            Text = "橋戸", FontFamily = new FontFamily("Yu Gothic UI"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Look.Brush(Role.InkSoft), Margin = new Thickness(12, 0, 0, 0),
        };
        DockPanel.SetDock(signature, Dock.Right);
        foot.Children.Add(signature);
        string current = Languages.Supported.FirstOrDefault(l => l.Name == CultureInfo.CurrentUICulture.Name).NativeName ?? "English";
        var language = UiKit.Quiet(new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, 0, 0, 0) });
        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new TextBlock { Text = current, VerticalAlignment = VerticalAlignment.Center });
        label.Children.Add(UiKit.Margin(UiKit.Icon("", 10), 8, 2, 0, 0));
        language.Content = label;
        System.Windows.Automation.AutomationProperties.SetName(language, current);
        language.Foreground = Look.Brush(Role.Ink);
        var menu = LanguageMenu(language);
        Motion.PressOnlyCloses(language, menu);
        language.Click += (_, _) =>
        {
            FillLanguages(menu); // her açılışta kayıtlı seçimle
            Motion.PrepareMenuReveal(menu);
            menu.IsOpen = true;
        };
        // Dilin sağında soluk durum: "✓ Hashido güncel" (araç ipucu sürüm) ya da "X sürümü çıktı" (P2.2); bilinmiyorsa boş
        _statusIcon = UiKit.Icon("\uE73E", 11);
        _statusIcon.Margin = new Thickness(0, 1, 6, 0);
        _statusText = UiKit.Text("", 13, Role.InkSoft, wrap: false);
        _statusText.VerticalAlignment = VerticalAlignment.Center;
        var status = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Visibility = Visibility.Collapsed };
        status.Children.Add(_statusIcon);
        status.Children.Add(_statusText);
        _status = status;
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(language);
        left.Children.Add(status);
        foot.Children.Add(left);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);
        _foot = foot;
        foot.Loaded += (_, _) => FitFoot();

        app.Changed += OnChanged;
        if (main.Features is { } features) features.UpdateChanged += RefreshUpdate;
        OnChanged();
        RefreshUpdate();
    }

    public FrameworkElement View { get; }

    /// <summary>Ayarlar'dan dönüş: bildirim seçimi değişmiş olabilir.</summary>
    public void Returned() => RefreshUpdate();

    private void OnChanged()
    {
        _rescan.Busy = _main.Controller.Rescanning;
        _list.Rebuild();
        RefreshSupport();
    }

    /// <summary>Düğme ve alt çubuktaki durum: her denetim yanıtında, indirme ilerleyince, kurulum başlayıp bitince (<c>UpdateChanged</c>).</summary>
    private void RefreshUpdate()
    {
        var f = _main.Features;
        var u = f?.AvailableUpdate;
        _install.Visibility = UiKit.Vis(u is not null);
        if (f is not null && u is not null)
        {
            _install.BusyText = f.DownloadPercent is { } p ? WinText.U("Update.DownloadingShort", p) : WinText.U("Update.InstallingNow");
            _install.Busy = f.Updating || f.SetupRunning || f.ServiceInstalling || f.DownloadPercent is not null;
        }
        bool upToDate = u is null && f?.UpToDate == true;
        _status.Visibility = UiKit.Vis(u is not null || upToDate);
        _statusIcon.Visibility = UiKit.Vis(upToDate);
        _statusText.Text = u is not null ? WinText.U("Update.Link", u.Version.ToString(3)) : upToDate ? WinText.U("Main.UpToDate", Branding.ProductName) : "";
        _status.ToolTip = upToDate ? WinText.U("Main.Version", CurrentVersion) : null;
        RefreshSupport();
        FitFoot();
    }

    /// <summary>Alt çubuk en dar pencereye de sığsın: dil + durum + imza ölçülür, pencerenin en küçük genişliği gerekirse büyür.</summary>
    private void FitFoot()
    {
        if (!_foot.IsLoaded) return;
        _foot.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _main.EnsureMinimumWidth(_foot.DesiredSize.Width + _rootMargin.Left + _rootMargin.Right);
    }

    private static MenuItem ImageItem(string text, Func<Task> open)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text } };
        System.Windows.Automation.AutomationProperties.SetName(item, text);
        item.Click += (_, _) => UiKit.Later(async () => await open());
        return item;
    }

    private static string CurrentVersion =>
        (typeof(DisksView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0];

    /// <summary>Destek satırı: <see cref="SupportPrompt.ShouldShow"/> (sorun satırı ya da güncelleme düğmesi varken gizli).</summary>
    private void RefreshSupport()
    {
        var app = _main.Controller;
        bool problem = app.Status?.Disks.Any(d => d.Volumes.Any(v => v.State == VolumeStatus.Failed || app.Space(v.MountPoint)?.Low == true)) ?? true;
        bool show = app.Status is not null && SupportPrompt.ShouldShow(SupportPrompt.Current(problem, _install.Visibility == Visibility.Visible), DateTime.UtcNow);
        _support.Visibility = UiKit.Vis(show);
    }

    private FrameworkElement SupportLine()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = UiKit.Text(WinText.U("Support.Prompt", Branding.ProductName), 13, Role.InkSoft);
        text.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(text);
        var sponsor = new ActionButton(WinText.U("Action.Sponsor"), ButtonKind.SponsorSoft, "\uEB52") { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        Grid.SetColumn(sponsor, 1);
        grid.Children.Add(sponsor);
        var close = new ActionButton(WinText.U("Action.Close"), ButtonKind.Quiet, "\uE711", iconOnly: true, iconSize: 12) { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, -6, 0) };
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);
        var card = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(14, 6, 8, 6),
            Margin = new Thickness(0, 8, 4, 0), Visibility = Visibility.Collapsed,
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        sponsor.Invoked += () =>
        {
            SupportPrompt.Finish();
            card.Visibility = Visibility.Collapsed;
            UiKit.Open(SupportPrompt.SponsorUrl);
        };
        close.Invoked += () =>
        {
            SupportPrompt.Finish();
            card.Visibility = Visibility.Collapsed;
        };
        return card;
    }

    /// <summary>"Windows dili" + desteklenen diller (kendi dillerindeki adlarıyla); FARKLI dil seçilince kaydedilir, program HEMEN yeniden açılır (C3).</summary>
    private static ContextMenu LanguageMenu(Button button)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = button, Placement = PlacementMode.Top, FontFamily = Look.BodyFont, FontSize = 14,
            Language = XmlLanguage.GetLanguage(CultureInfo.CurrentUICulture.IetfLanguageTag),
        };
        Motion.AttachMenuReveal(menu); // WinUI MenuFlyout gibi düğmeden yukarı açılır
        return menu;
    }

    private void FillLanguages(ContextMenu menu)
    {
        var saved = LanguageSetting.Load();
        menu.Items.Clear();
        menu.Items.Add(Item(WinText.U("Language.Windows"), saved is null, null));
        menu.Items.Add(new Separator());
        foreach (var (name, native) in Languages.Supported)
            menu.Items.Add(Item(native, saved?.Name == name, CultureInfo.GetCultureInfo(name)));
    }

    private MenuItem Item(string text, bool on, CultureInfo? culture)
    {
        var item = new MenuItem { Header = new TextBlock { Text = text }, IsCheckable = false, IsChecked = on };
        System.Windows.Automation.AutomationProperties.SetName(item, text);
        item.Click += (_, _) =>
        {
            if (TrayModel.ChooseLanguage(culture)) _main.RequestRestart();
        };
        return item;
    }
}
