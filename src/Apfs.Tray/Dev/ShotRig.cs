using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Apfs.Tray.Ui;
using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;
using Apfs.Windows.Reporting;
using Apfs.Windows.Tray;
using static Apfs.Tray.Native;

namespace Apfs.Tray.Dev;

/// <summary>Görüntü düzeneğinin seçenekleri: <c>--shot &lt;png&gt; --view &lt;ad&gt; [--fake &lt;senaryo&gt;] [--lang &lt;dil&gt;] [--switch-theme]</c>.</summary>
/// <param name="Lang">Arayüz dili (tüm diller turu; kayıt defterine yazılmaz); null = kayıtlı seçim / Windows dili.</param>
/// <param name="SwitchTheme">Çekimden sonra aynı süreçte açık ↔ koyu değiştirilip ikinci çekim (<c>&lt;ad&gt;-switched.png</c>).</param>
internal sealed record ShotOptions(string Png, string View, string Fake, string? Lang, bool SwitchTheme)
{
    /// <summary>Komut satırında <c>--shot</c> yoksa null (Program yalnız geliştirme kanalında çağırır).</summary>
    public static ShotOptions? Parse(string[] args)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        return Arg("--shot") is { } png
            ? new ShotOptions(png, Arg("--view") ?? "main", Arg("--fake") ?? "mixed", Arg("--lang"), args.Contains("--switch-theme"))
            : null;
    }
}

/// <summary>
/// Görüntü düzeneği (wpfPlan 2.1; WinUI'deki winuiPlan P2.7 düzeneğiyle aynı komut satırı; yalnız <c>--pipe</c> varsayılandan
/// farklıyken, kurulu programda etkisiz — Ek A S5): gerçek <see cref="AppController"/> sahte kanal ve sahte boş alanla kurulur,
/// istenen pencere/kutu EKRAN DIŞINDA ve etkinleşmeden gösterilir (sanal ekranın sağı, görev çubuğunda yok), <c>PrintWindow</c>
/// (PW_RENDERFULLCONTENT) ile PNG'ye çekilir, program çıkar. Tasarım/tema ortam değişkenleriyle (<c>APFS_DEV_DESIGN</c>,
/// <c>APFS_DEV_THEME</c>), dil <c>--lang</c> ya da <c>HKCU</c> seçimi / Windows diliyle. Odak kullanıcının penceresinde kalır (Guard).
/// <c>--switch-theme</c>: ilk çekimden sonra tema ortam değişkeni ters çevrilip tepsinin Windows teması değişiminde kullandığı yol
/// (<see cref="Look.Refresh"/>) çağrılır, aynı pencere yeniden çekilir (açık/koyu yeniden başlatmadan; Ek A R2 ⟳).
/// <para>Görünümler: main, settings, settings-update (Güncellemeler kartında "Kur"; -narrow: en dar pencere), flyout, write, write-many, eject-busy, update, inform, details, about, unlock, unlock-wrong,
/// unlock-saved-invalid, hello, consent, consent-again, consent-sample, sent, problem(-part|-many|-save|-crash|-service|-write|-report), settings-reports. Senaryolar: mixed, multi, busy, empty, down (hizmeti başlat düğmesi), down-off (düğmesiz),
/// broken (hiçbir birimi açılamayan disk), hfs, hfs-only (APFS'siz HFS+ disk satırı), model (aygıt adlı başlık), connecting, readme (README görselleri:
/// adlar ve sayılar dile göre; <c>localization-tool/v180/readme-shots.ps1</c>).</para>
/// </summary>
internal static class ShotRig
{
    private static IntPtr _user; // kullanıcının ön plandaki penceresi

    public static void Run(ShotOptions o) => UiKit.Later(async () =>
    {
        _user = GetForegroundWindow();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.Png))!); // .fit.txt ve hata dosyası da oraya
        Look.Plain = true;
        DialogWindow.Offscreen = true;
        FlyoutWindow.Offscreen = true;
        Motion.Off = true;
        int code = 0;
        try { await ShootAsync(o); }
        catch (Exception e)
        {
            await File.WriteAllTextAsync(o.Png + ".error.txt", e.ToString());
            code = 1;
        }
        Environment.ExitCode = code;
        Application.Current.Shutdown(code);
    });

    /// <summary>
    /// <c>APFS_DEV_CONTRAST=1</c>: WPF de karşıtlık teması açık sansın ("Gece gökyüzü" renkleriyle; <see cref="ContrastColors.NightSky"/>), Windows'un
    /// ayarına dokunulmadan. WPF'in kendi önbelleği doldurulur; temadan önce çağrılır.
    /// </summary>
    public static void FakeContrast()
    {
        if (Palette.ReadInputs().Contrast is not { } c) return;
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        _ = SystemParameters.HighContrast; // önbelleğe alınsın, sonra değiştirilsin
        typeof(SystemParameters).GetField("_highContrast", Hidden)!.SetValue(null, true);
        var colors = (Color[])typeof(SystemColors).GetField("_colorCache", Hidden)!.GetValue(null)!;
        var valid = (System.Collections.BitArray)typeof(SystemColors).GetField("_colorCacheValid", Hidden)!.GetValue(null)!;
        var slots = typeof(SystemColors).GetNestedType("CacheSlot", Hidden)!;
        void Set(System.Drawing.Color color, params string[] names)
        {
            foreach (string name in names)
            {
                int i = Convert.ToInt32(Enum.Parse(slots, name), CultureInfo.InvariantCulture);
                colors[i] = Color.FromRgb(color.R, color.G, color.B);
                valid[i] = true;
            }
        }
        Set(c.Window, "Window", "Control", "ControlLightLight", "Menu");
        Set(c.WindowText, "WindowText", "MenuText", "ActiveCaptionText");
        Set(c.HotTrack, "HotTrack");
        Set(Palette.Hex(0xFFEE32), "ControlText");
        Set(Palette.Hex(0xD6B4FD), "Highlight");
        Set(Palette.Hex(0x2B2B2B), "HighlightText");
        Set(Palette.Hex(0xA6A6A6), "GrayText");
    }

    /// <summary>Görsel ağaçta en yakın <typeparamref name="T"/> türündeki üst öğe (yoksa null).</summary>
    private static T? Ancestor<T>(DependencyObject o) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(o); p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is T t) return t;
        return null;
    }

    /// <summary>Görsel ağaçtaki bütün alt öğeler (önce derinlik).</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    private static async Task ShootAsync(ShotOptions o)
    {
        var channel = new FakeChannel(o.Fake) { Recovery = o.View };
        var services = new TrayServices(channel, new CredentialStore($"HashidoShot/{Guid.NewGuid():N}/"),
            () => Task.FromResult(HelloAvailability.Available), (_, _) => Task.FromResult(HelloResult.Canceled), _ => { },
            drive => channel.Space(drive),
            // 1.9.6: "down" hizmeti başlatılabilir gösterir; "down-off" devre dışı ya da kurulum sürüyor (düğme yok)
            ServiceStartable: () => o.Fake == "down", NewImageHost: () => new FakeImage());
        var host = new WpfUiHost();
        // Mantığın kendiliğinden açtığı parola penceresi (sahte kilitli birim) beklemesin: düzenekte hemen vazgeçilir
        var app = new AppController(new NoPrompts(host), SynchronizationContext.Current!, services);
        if (o.Fake != "connecting") await app.PollAsync();
        // 1.9.8: açık disk görüntüleri (disklerin altında; "images-only": takılı disk yok; "down" + görüntü: hizmet kapalı)
        if (o.Fake.StartsWith("images", StringComparison.Ordinal))
            foreach (string path in FakeImage.Paths) _ = app.OpenImageAsync(path, null, reveal: false);
        app.WatchSpace(host, true);
        await Task.Delay(300); // alan sorguları (arka planda) dönsün

        var dialogShown = new TaskCompletionSource<Window>();
        DialogWindow.Shown += w => dialogShown.TrySetResult(w);
        var disk = app.Status?.Disks.FirstOrDefault(d => d.Writable) ?? app.Status?.Disks.FirstOrDefault();
        var locked = app.Status?.Disks.SelectMany(d => d.Volumes).FirstOrDefault(v => v.State == VolumeStatus.NeedsPassword);
        Window target;
        switch (o.View)
        {
            case "probe": // hareket ölçümü: görüntü yok, metin (MotionProbe)
                var probed = new MainWindow(app, null);
                OffScreen(probed);
                await Task.Delay(800);
                Motion.Off = false;
                await MotionProbe.RunAsync(probed, o.Png);
                return;
            case "min-width": // simge durumundayken en küçük genişlik (1.9.9): görüntü yok, metin; pencere ekran dışında
                var shrunk = new MainWindow(app, null);
                OffScreen(shrunk);
                await Task.Delay(800);
                double before = shrunk.MinWidth;
                shrunk.WindowState = WindowState.Minimized;
                await Task.Delay(300);
                shrunk.EnsureMinimumWidth(before - 16);
                await File.WriteAllTextAsync(o.Png, $"{(shrunk.MinWidth <= before ? "OK " : "BAD")} minimum width while minimized: {before:0.#} > {shrunk.MinWidth:0.#} DIP");
                Guard();
                return;
            case "place": // pencere yeri ölçümü: görüntü yok, metin (PlaceProbe); pencereler gerçek ekranlarda açılır
                DialogWindow.Offscreen = false;
                await PlaceProbe.RunAsync(app, host, view => Dialog(view, app, host, disk, locked), o.Png);
                Guard();
                return;
            case "main":
            case "main-update":   // 1.9.5 P2: "Güncellemeyi yükle" düğmesi + alt çubukta "9.9.9 sürümü çıktı"
            case "main-update-narrow": // 1.9.5 P2: en dar pencerede düğme sığmazsa başlığın altına iner
            case "main-current":  // 1.9.5 P2: alt çubukta "Hashido güncel"
            case "main-support":  // 1.9.5 P2: destek satırı (sorunsuz liste için --fake readme)
            case "settings":
            case "settings-support":
            case "settings-damaged": // 1.9.8: "Bozuk disk" kartı
            case "settings-reports": // 1.9.9: "Otomatik raporlar" kartı
            case "settings-notify":
            case "settings-update":
            case "settings-update-narrow":
            case "settings-narrow": // 1.9.0: başlık en dar pencerede sarılır, kesilmez
                // settings-update: Güncellemeler kartında bilinen yeni sürüm + "Kur" (1.9.0). Kullanıcı ayarları geçici bir HKCU anahtarında
                // (gerçek Update* değerlerine dokunulmaz; çıkışta silinir), güncelleme hizmeti sahte (ağ yok, setup başlamaz)
                TrayFeatures? features = o.View.StartsWith("settings-update", StringComparison.Ordinal) || o.View.StartsWith("main-update", StringComparison.Ordinal) ? ShotFeatures(host, "update")
                    : o.View is "main-current" or "main-support" or "settings" or "settings-support" ? ShotFeatures(host, o.View == "main-support" ? "support" : "current")
                    : null;
                var main = new MainWindow(app, features);
                if (o.View is "settings-update-narrow" or "settings-narrow" or "main-update-narrow") main.Width = main.MinWidth;
                if (o.Fake == "readme") main.Height = main.Height * 107 / 100; // README: üç disk kaydırma çubuğusuz sığsın
                OffScreen(main);
                await Task.Delay(800);
                if (!o.View.StartsWith("main", StringComparison.Ordinal))
                {
                    main.OpenSettings();
                    await Task.Delay(900);
                }
                if (o.View == "settings-notify") // Ayarlar › Bildirimler kartı açık, görünür yere kaydırılmış (bildirimAyarPlan)
                {
                    var expander = Descendants(main).OfType<Expander>().First();
                    expander.IsExpanded = true;
                    await Task.Delay(300);
                    expander.BringIntoView();
                    await Task.Delay(500);
                }
                if (o.View == "settings-support") // 1.9.5 P2.3: "Geliştiriciyi destekle" kartı görünür yere kaydırılır
                {
                    Descendants(main).OfType<ActionButton>().First(b => b.IsVisible && AutomationName(b) == WinText.U("Action.Sponsor")).BringIntoView();
                    await Task.Delay(500);
                }
                if (o.View == "settings-damaged")
                {
                    Descendants(main).OfType<ActionButton>().First(b => b.IsVisible && AutomationName(b) == WinText.U("Action.RecoverFiles")).BringIntoView();
                    await Task.Delay(500);
                }
                if (o.View == "settings-reports")
                {
                    ((FrameworkElement)Descendants(main).OfType<CheckBox>().ElementAt(1).Parent).BringIntoView(); // Geri Dönüşüm Kutusu, otomatik raporlar (metinle aranmaz: Korecede KoreanLines değiştirir)
                    await Task.Delay(500);
                }
                if (o.View.StartsWith("settings-update", StringComparison.Ordinal)) // Güncellemeler kartı görünür yere kaydırılır
                {
                    Descendants(main).OfType<ActionButton>().First(b => b.IsVisible && AutomationName(b) == WinText.U("Action.Install")).BringIntoView();
                    await Task.Delay(500);
                }
                target = main;
                break;
            case "flyout":
                var flyout = new FlyoutWindow(app, () => { });
                flyout.ShowForShot();
                await Task.Delay(900);
                target = flyout;
                break;
            case "recover":         // 1.9.8: kurtarma penceresinin sayfaları (akış gerçek, hizmet sahte)
            case "recover-empty":
            case "recover-problem":
            case "recover-scan":
            case "recover-decide":
            case "recover-done":
                var recovery = RecoverAsync(app, o.View);
                if (await Task.WhenAny(recovery, dialogShown.Task) == recovery) await recovery; // hata yutulup zaman aşımına dönmesin
                target = await dialogShown.Task;
                await Task.Delay(o.View switch { "recover-scan" => 7500, "recover-decide" or "recover-done" => 3000, _ => 900 }); // kalan süre 5 sn sonra yazılır
                break;
            case "hello":
                target = await HelloOwnerWindow.ShowAsync(WinText.U("Hello.Unlock", "Archive, Vault"));
                await Task.Delay(500);
                break;
            default:
                _ = Dialog(o.View, app, host, disk, locked);
                target = await dialogShown.Task;
                await Task.Delay(700);
                break;
        }
        await CaptureAsync(target, o.Png);
        if (o.SwitchTheme)
        {
            // Tepsinin Windows teması değişiminde izlediği yol: palet yeniden okunur, açık/koyu yerinde uygulanır
            Environment.SetEnvironmentVariable("APFS_DEV_THEME", Look.IsDark ? "light" : "dark");
            Look.Refresh();
            await Task.Delay(900);
            await CaptureAsync(target, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(o.Png))!, Path.GetFileNameWithoutExtension(o.Png) + "-switched.png"));
        }
    }

    private static async Task RecoverAsync(AppController app, string view)
    {
        await app.RecoverAsync();
        if (app.Recovery.Disks is not [var first, ..]) return;
        await app.Recovery.SelectDiskAsync(first.Id);
        if (view == "recover") return;
        // Hedef gerçek bir klasör: "recover-problem"da sahte disk o klasörün diskidir (ret metni), öbürlerinde başka bir numara
        await app.Recovery.SetTargetAsync(FakeChannel.RecoveryTarget);
        if (view != "recover-problem") await app.Recovery.StartAsync();
    }

    private static string AutomationName(DependencyObject o) => System.Windows.Automation.AutomationProperties.GetName(o);

    /// <summary>
    /// "settings-update"/"main-update" için ("9.9.9 sürümü çıktı" bilinir), "main-current"/"settings" için (bu sürüm az önce "güncel"
    /// dedi), "main-support" için (güncel + destek satırının koşulları: 30 gün, 9 kullanım günü): ayarlar geçici HKCU anahtarında,
    /// güncelleme hizmetleri sahte (ağ yok, setup başlamaz). Geçici anahtar süreç çıkarken silinir.
    /// </summary>
    private static TrayFeatures ShotFeatures(IUiHost host, string kind)
    {
        string old = LanguageSetting.KeyPath, temp = old + " Shot " + Guid.NewGuid().ToString("N")[..8];
        LanguageSetting.KeyPath = temp;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(temp, throwOnMissingSubKey: false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        };
        if (kind == "update")
        {
            UserSettings.UpdateNotifiedVersion = "9.9.9";
            UserSettings.UpdateUrl = "https://github.com/ErsinZorba/Hashido/releases/tag/v9.9.9";
        }
        else
        {
            UserSettings.UpdateCheckedBy = "1.9.0";
            UserSettings.UpdateLastCheckUtc = DateTime.UtcNow;
        }
        if (kind == "support")
        {
            UserSettings.FirstRunUtc = DateTime.UtcNow.AddDays(-30);
            UserSettings.UsageDays = "9;2000-01-01";
        }
        string dir = Path.Combine(Path.GetTempPath(), "hashido-shot-" + Guid.NewGuid().ToString("N")[..8]);
        var services = new UpdateServices((_, _) => null, () => new Version(1, 9, 0), _ => Task.FromResult(new UpdateCheckResult(true, null)),
            Path.Combine(dir, "updates"), d => new UpdateDownloader(d), () => true, () => false, (_, _) => null, _ => { }, _ => { });
        return new TrayFeatures(SynchronizationContext.Current!, host, new Apfs.Windows.Reporting.ReportRecorder(Path.Combine(dir, "reports")),
            () => Task.FromResult<int?>(0), services);
    }

    private static async Task CaptureAsync(Window target, string png)
    {
        Guard();
        IntPtr h = OpenWindows.Handle(target);
        // Pencere hiçbir ekranla kesişmiyor mu (kullanıcının ekranına gelmedi; shots.ps1 "ekranla kesişen" sayar)
        GetWindowRect(h, out var r);
        bool onScreen = MonitorFromRect(ref r, 0 /* MONITOR_DEFAULTTONULL */) != IntPtr.Zero;
        await File.WriteAllTextAsync(png + ".fit.txt", Fit(target) + Environment.NewLine + $"screen: {(onScreen ? 1 : 0)}");
        // Pencere yeniden boylandıktan hemen sonra WPF yeni kareyi henüz sunmamış olabilir: çekim tek renkse kısa bekleyip yeniden
        // (2.4'te 104 çekimin 2'sinde panel boş beyazdı)
        for (int attempt = 0; attempt < 5 && !Save(h, png); attempt++) await Task.Delay(400);
        RenderIfBlank(target, h, png);
    }

    /// <summary>
    /// PrintWindow yalnız çerçeveyi verip istemci alanını boş bıraktıysa (2026-12-11'den beri bu makinede ekran dışı WPF penceresinde, eski
    /// derlemelerde de; ekran açıkken de), istemci alanı WPF'in kendi çizicisiyle (<see cref="RenderTargetBitmap"/>) çizilip çerçevenin
    /// içine konur. Pencere yine ekran dışında kalır; Mica yok (düzenekte zemin zaten düz, <see cref="Look.Plain"/>).
    /// </summary>
    private static void RenderIfBlank(Window target, IntPtr hwnd, string png)
    {
        BitmapSource shot;
        using (var s = File.OpenRead(png)) shot = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        GetWindowRect(hwnd, out var r);
        var origin = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) == 0 ? (frame.Left, frame.Top) : (r.Left, r.Top);
        var client = target.PointToScreen(new Point(0, 0));
        int x = (int)Math.Round(client.X) - origin.Item1, y = (int)Math.Round(client.Y) - origin.Item2;
        var dpi = VisualTreeHelper.GetDpi(target);
        int w = Math.Min((int)Math.Ceiling(target.ActualWidth * dpi.DpiScaleX), shot.PixelWidth - x), hgt = Math.Min((int)Math.Ceiling(target.ActualHeight * dpi.DpiScaleY), shot.PixelHeight - y);
        if (x < 0 || y < 0 || w <= 0 || hgt <= 0) return;
        // Boşluk sınaması istemci alanının ortasında (kenardaki çerçeve çizgisi sayılmasın)
        int sw = w * 8 / 10, sh = hgt * 8 / 10;
        var px = new byte[sw * sh * 4];
        new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x + w / 10, y + hgt / 10, sw, sh), px, sw * 4, 0);
        // Yazı onlarca ara ton bırakır; birkaç düz renk yalnız zemindir (sayfası değişen pencerenin yazısız karesi, 1.9.8)
        var colors = new HashSet<int>();
        for (int i = 0; i < px.Length; i += 4)
            if (colors.Add(px[i] | px[i + 1] << 8 | px[i + 2] << 16) && colors.Count > 8) return; // istemci alanı çizilmiş
        var content = new RenderTargetBitmap(w, hgt, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        content.Render(target);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(shot, new Rect(0, 0, shot.PixelWidth, shot.PixelHeight));
            dc.DrawImage(content, new Rect(x, y, w, hgt));
        }
        var all = new RenderTargetBitmap(shot.PixelWidth, shot.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        all.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(all));
        using var stream = File.Create(png);
        enc.Save(stream);
    }

    /// <summary>
    /// Sığma denetimi (tüm diller turu; 1.6.0'daki <c>Fit</c>'in karşılığı): kırpılan (üç noktalı) ya da tek satırda yerine sığmayan
    /// her metin satır olarak yazılır; hiçbiri yoksa "fit: 0". Kaydırılan metin sığar sayılır.
    /// </summary>
    private static string Fit(Window w)
    {
        var problems = new List<string>();
        void Walk(DependencyObject o)
        {
            if (o is TextBlock t && t.IsVisible && t.ActualWidth > 0 && t.TextWrapping == TextWrapping.NoWrap
                && string.Join("", t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)) is var text && (t.Text.Length > 0 || text.Length > 0))
            {
                string shown = t.Text.Length > 0 ? t.Text : text;
                var natural = new FormattedText(shown, CultureInfo.CurrentUICulture, t.FlowDirection,
                    new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(t).PixelsPerDip);
                if (natural.WidthIncludingTrailingWhitespace > t.ActualWidth + 1.5)
                    problems.Add($"{(t.TextTrimming != TextTrimming.None ? "trimmed" : "clipped")}: \"{shown}\" ({t.ActualWidth:0} px)");
            }
            // Düğmenin metni düğmeye sığıyor mu (1.9.6: metnin kendi genişliği sığar görünürken düğme onu kesiyordu)
            if (o is ButtonBase { Content: not TextBlock { TextWrapping: TextWrapping.Wrap } } cb && cb.IsVisible && cb.ActualWidth > 0 && (cb.Content as string ?? (cb.Content as TextBlock)?.Text) is { Length: > 0 } label)
            {
                var natural = new FormattedText(label, CultureInfo.CurrentUICulture, cb.FlowDirection,
                    new Typeface(cb.FontFamily, cb.FontStyle, cb.FontWeight, cb.FontStretch), cb.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(cb).PixelsPerDip);
                double room = cb.ActualWidth - cb.Padding.Left - cb.Padding.Right - cb.BorderThickness.Left - cb.BorderThickness.Right;
                if (natural.WidthIncludingTrailingWhitespace > room + 1.5)
                    problems.Add($"clipped button: \"{label}\" ({room:0} px)");
            }
            // Düğme kaydırma alanının yanından taşıyor mu: taşan kısım kesilir, üstüne gelince çıkan yuvarlak zeminin o yandaki köşeleri
            // düz görünür (kullanıcı 2026-11-22: panelde "Yazmaya izin ver" Margin -8 ile sağdan taşıyordu)
            if (o is ButtonBase b && b.IsVisible && b.ActualWidth > 0 && Ancestor<ScrollContentPresenter>(b) is { } viewport)
            {
                var box = b.TransformToAncestor(viewport).TransformBounds(new Rect(0, 0, b.ActualWidth, b.ActualHeight));
                double over = Math.Max(-box.Left, box.Right - viewport.ActualWidth);
                if (over > 0.5)
                    problems.Add($"overflow: \"{System.Windows.Automation.AutomationProperties.GetName(b)}\" {over:0.#} px outside the scroll area");
            }
            int n = VisualTreeHelper.GetChildrenCount(o);
            for (int i = 0; i < n; i++) Walk(VisualTreeHelper.GetChild(o, i));
        }
        Walk(w);
        return problems.Count == 0 ? "fit: 0" : $"fit: {problems.Count}\n" + string.Join("\n", problems);
    }

    /// <summary>Diskin ilk yazma düğmesinin onay etiketi (görünüm modelinden).</summary>
    private static string? WriteLabel(AppController app, DiskStatus? disk) =>
        DiskViewModel.From(app).Disks.FirstOrDefault(d => d.Disk.Id == disk?.Id)?.Partitions.Select(p => p.Toggle?.Label).FirstOrDefault(l => l is not null);

    /// <summary>Kilitli komşusu olan ilk bölümün onayı, adları görünüm modelinden (sahnede yoksa örnek adlarla).</summary>
    private static Task LockedChoice(AppController app, WpfUiHost host)
    {
        var t = DiskViewModel.From(app).Disks.SelectMany(d => d.Partitions).Select(p => p.Toggle).FirstOrDefault(t => t?.Locked is not null);
        string label = t?.Label ?? "Disk 3 (298 GB) · \"C1-Plain\", \"C3-Sensitive\"";
        List<string> names = t?.Locked?.Select(v => v.Name).ToList() ?? ["C2-Vault"];
        return host.ChooseAsync(null, WinText.U("Write.ConfirmHeading"), TrayModel.WriteConfirmText(label, UserSettings.RecycleBin, names),
            WinText.U("Action.Unlock"), WinText.U("Action.AllowWriting"), ConfirmTone.Caution);
    }

    /// <summary>Kutuyu açar (sonucu beklenmez: görüntü alınınca program çıkar).</summary>
    private static Task Dialog(string view, AppController app, WpfUiHost host, DiskStatus? disk, VolumeStatus? locked) => view switch
    {
        // 1.9.6: onayın adı görünüm modelinden (tek birimde de birim adı)
        "write" => host.ConfirmAsync(null, WinText.U("Write.ConfirmHeading"), TrayModel.WriteConfirmText(WriteLabel(app, disk) ?? "Disk 2 (931 GB) · \"Photos\"", UserSettings.RecycleBin), WinText.U("Action.AllowWriting"), ConfirmTone.Caution),
        "write-many" => host.ConfirmAsync(null, WinText.U("Write.ConfirmHeading"), TrayModel.WriteConfirmText("Disk 3 (465 GB) · \"Projects\", \"Music\"", UserSettings.RecycleBin), WinText.U("Action.AllowWriting"), ConfirmTone.Caution),
        // 1.9.6: kilitli komşusu olan bölümün üç seçenekli onayı (--fake multi-ro)
        "onay-kilitli" => LockedChoice(app, host),
        "eject-busy" => host.ConfirmAsync(null, WinText.U("Eject.BusyHeading"), FakeChannel.BusyText, WinText.U("Action.EjectAnyway"), ConfirmTone.Alert),
        "update" => host.ConfirmAsync(null, WinText.U("Update.ConfirmHeading", Branding.ProductName, "1.8.1"), WinText.U("Update.ConfirmText"), WinText.U("Action.Install"), ConfirmTone.Caution),
        // 1.9.6: düğmeyle güncellemenin hizmet yolu (izin penceresi yok)
        "update-quiet" => host.ConfirmAsync(null, WinText.U("Update.ConfirmHeading", Branding.ProductName, "1.9.6"), WinText.U("Update.ConfirmTextService"), WinText.U("Action.Install"), ConfirmTone.Caution),
        "inform" => host.InformAsync(null, null, WinText.U("Unlock.ReadOnlyFirst"), InformIcon.Info),
        // 1.9.6: sonraki adımı söyleyen hata kutuları (en uzunları)
        "inform-write-failed" => host.InformAsync(null, WinText.U("Write.EnableFailedTitle"), WinText.U("Write.EnableFailed", CoreText.U("Error.ChecksumMismatch")), InformIcon.Info),
        "inform-eject-failed" => host.InformAsync(null, null, WinText.U("Eject.Failed"), InformIcon.Warning),
        // 1.9.8: açılamayan disk görüntüsü ve güncellemenin onayı (görüntüler de kapanır)
        "inform-image" => host.InformAsync(null, WinText.U("Image.OpenFailed", "Installer 2027.dmg"), new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.NewBundle")).Message, InformIcon.Warning),
        "eject-image" => host.ConfirmAsync(null, WinText.U("Eject.BusyHeading"), WinText.U("Image.Busy", "Installer 2027.dmg", "M: \"Installer\""), WinText.U("Action.EjectAnyway"), ConfirmTone.Alert),
        "update-images" => host.ConfirmAsync(null, WinText.U("Update.ConfirmHeading", Branding.ProductName, "1.9.9"), WinText.U("Update.ConfirmTextService") + "\n\n" + WinText.U("Update.ConfirmImages"), WinText.U("Action.Install"), ConfirmTone.Caution),
        "details" => app.ShowDetailsAsync(null, new VolumeStatus(1, "System data", VolumeStatus.Failed, null, null, FakeChannel.FailedText)),
        // 1.9.8: bozuk birimin Ayrıntı'sında "Dosyaları kurtar…"; kurtarma sürerken pencereyi kapatma sorusu
        "details-recover" => app.ShowDetailsAsync(null, new VolumeStatus(1, "System data", VolumeStatus.Failed, null, null, FakeChannel.FailedText, Damaged: true), disk),
        "recover-close" => host.ChooseAsync(null, WinText.U("Recovery.RunningHeading"), WinText.U("Recovery.CloseText", WinText.U("Action.RecoverFiles")), WinText.U("Action.ContinueInBackground"), WinText.U("Action.StopRecovery"), ConfirmTone.Caution),
        // 1.9.4: Mac'in çipiyle şifrelenmiş birimin Ayrıntı'sı
        "details-chip" => app.ShowDetailsAsync(null, FakeChannel.ChipVolume()),
        "about" => MessageWindow.AboutAsync(null, "1.8.0"),
        "unlock" => host.AskPasswordAsync(new PasswordRequest(locked?.Name ?? "Archive", locked?.Hint ?? "first holiday", null, false, true)),
        // 1.9.0: Mac'te yazılmış çok uzun ipucu: kutu ekrana sığar, üst alan kaydırılır, düğmeler görünür
        "unlock-long-hint" => host.AskPasswordAsync(new PasswordRequest("Archive", string.Join(" ", Enumerable.Repeat("first holiday by the sea, the blue house", 120)), null, true, true)),
        "unlock-wrong" => host.AskPasswordAsync(new PasswordRequest("Archive", "first holiday", WinText.U("Unlock.Failed"), true, true)),
        "unlock-saved-invalid" => host.AskPasswordAsync(new PasswordRequest("Archive", null, WinText.U("Password.SavedInvalid"), true, false)), // gerçek akışta kayıt var: kutu işaretli
        "consent" => ConsentWindow.AskAsync(null, ConsentAsk.First),
        "consent-again" => ConsentWindow.AskAsync(null, ConsentAsk.Again), // 1.9.9: eskiden "Hayır" diyene bir kez daha
        "consent-sample" => SentWindow.ShowSampleAsync(null),
        // 1.9.9: "Sorunu bildir" (başlık ve neden gerçek karardan; "problem-write" kullanıcının başlattığı işin hatası)
        "problem" => Problem(host, "PhysicalDrive3#0", WinText.U("Notice.ContainerOpenFailed", "Samsung T7 (931 GB)", CoreText.U("Error.ChecksumMismatch")), ReportEvents.Sample()),
        "problem-part" => Problem(host, "PhysicalDrive3#0", WinText.U("Notice.MountFailed", "Projects", CoreText.U("Error.ChecksumMismatch")), ReportEvents.Sample().WithVolumeCounts(1, 0, 0, 1)),
        "problem-many" => host.AskProblemAsync(null, new ProblemPrompt(WinText.U("Problem.SaveHeading"), WinText.U("Notice.CloseWriteFailed", "Samsung T7 (931 GB)", CoreText.U("Error.IoError")), [ReportEvents.Sample(), ReportEvents.Sample()]), true),
        "problem-save" => Problem(host, "PhysicalDrive3#0", WinText.U("Notice.CloseWriteFailed", "Samsung T7 (931 GB)", CoreText.U("Error.IoError")),
            ReportEvents.Create("write-session", "abandoned", "service").WithCode("Win1117").WithWrite("failed", null)),
        "problem-crash" => Problem(host, HeldProblems.CrashScope, null, ReportEvents.Crash(new InvalidOperationException(), "tray")),
        "problem-service" => Problem(host, HeldProblems.CrashScope, null, ReportEvents.Crash(new InvalidOperationException(), "service")),
        "problem-write" => host.AskProblemAsync(null, new ProblemPrompt(WinText.U("Write.EnableFailedTitle"), WinText.U("Write.EnableFailed", CoreText.U("Error.ChecksumMismatch")), [ReportEvents.Sample()]), false),
        "problem-report" => SentWindow.ShowProblemAsync(null, [ProblemPolicy.Approved(System.Text.Json.JsonSerializer.SerializeToElement(ReportEvents.Sample()))]),
        "sent" => SentWindow.ShowAsync(null, new Apfs.Windows.Reporting.SentLog(Path.Combine(Path.GetTempPath(), "hashido-shot-sent.jsonl"))),
        _ => throw new ArgumentException("unknown view: " + view),
    };

    private static Task Problem(WpfUiHost host, string scope, string? text, System.Text.Json.Nodes.JsonObject report)
    {
        var held = new HeldProblem(1, scope, text, System.Text.Json.JsonSerializer.SerializeToElement(report));
        var (heading, reason) = ProblemDesk.Describe(held);
        return host.AskProblemAsync(null, new ProblemPrompt(heading, reason, [ProblemPolicy.Approved(held.Event)]), unattended: true);
    }

    /// <summary>Ana pencereyi ekran dışında, etkinleştirmeden gösterir.</summary>
    private static void OffScreen(Window w)
    {
        IntPtr h = new WindowInteropHelper(w).EnsureHandle();
        double s = OpenWindows.Scale(h);
        var off = OpenWindows.OffScreen;
        w.Left = off.X / s;
        w.Top = off.Y / s;
        w.ShowActivated = false;
        w.Show();
    }

    /// <summary>Pencerelerimizden biri ön plana geçtiyse odağı kullanıcının penceresine geri verir (kurallar/arayuz.md 🔴 düzenek).</summary>
    private static void Guard()
    {
        IntPtr fg = GetForegroundWindow();
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId && _user != IntPtr.Zero) SetForegroundWindow(_user);
    }

    /// <summary>
    /// Pencereyi (DWM içeriğiyle) PNG'ye çeker; görünmez boyutlandırma kenarı (PrintWindow'da siyah) kırpılır. Görüntü tek renkse
    /// (pencere henüz çizilmemiş) false döner; dosya yine yazılır.
    /// </summary>
    private static bool Save(IntPtr hwnd, string path)
    {
        GetWindowRect(hwnd, out var r);
        int left = 0, top = 0;
        bool framed = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) == 0;
        if (framed)
        {
            left = Math.Max(0, frame.Left - r.Left);
            top = Math.Max(0, frame.Top - r.Top);
        }
        int width = r.Width, height = r.Height;
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr dc = CreateCompatibleDC(screen);
        var bi = new BITMAPINFO { biSize = 40, biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
        IntPtr bmp = CreateDIBSection(dc, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        IntPtr old = SelectObject(dc, bmp);
        PrintWindow(hwnd, dc, 2); // PW_RENDERFULLCONTENT
        var all = new byte[width * height * 4];
        Marshal.Copy(bits, all, 0, all.Length);
        int cw = width - left, ch = height - top;
        if (framed && frame.Width > 0 && frame.Height > 0)
        {
            cw = Math.Min(cw, frame.Width);
            ch = Math.Min(ch, frame.Height);
        }
        var pixels = new byte[cw * ch * 4];
        for (int y = 0; y < ch; y++) Buffer.BlockCopy(all, ((y + top) * width + left) * 4, pixels, y * cw * 4, cw * 4);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        bool drawn = false;
        for (int i = 4; i < pixels.Length && !drawn; i += 4)
            drawn = pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2];
        SelectObject(dc, old);
        DeleteObject(bmp);
        DeleteDC(dc);
        ReleaseDC(IntPtr.Zero, screen);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var image = BitmapSource.Create(cw, ch, 96, 96, PixelFormats.Bgra32, null, pixels, cw * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        enc.Save(stream);
        return drawn;
    }
}

/// <summary>Düzenekte mantığın kendi parola isteklerini iptal eden arayüz (kutular gerçek).</summary>
internal sealed class NoPrompts(IUiHost inner) : IUiHost
{
    public Task<bool> ConfirmAsync(object? owner, string heading, string text, string proceed, ConfirmTone tone) => inner.ConfirmAsync(owner, heading, text, proceed, tone);
    public Task<int?> ChooseAsync(object? owner, string heading, string text, string first, string second, ConfirmTone tone) => inner.ChooseAsync(owner, heading, text, first, second, tone);
    public Task InformAsync(object? owner, string? heading, string text, InformIcon icon) => inner.InformAsync(owner, heading, text, icon);
    public Task<bool> InformWithActionAsync(object? owner, string? heading, string text, string action) => inner.InformWithActionAsync(owner, heading, text, action);
    public Task<bool> AskProblemAsync(object? owner, ProblemPrompt prompt, bool unattended) => inner.AskProblemAsync(owner, prompt, unattended);
    public void ShowRecovery(RecoveryFlow flow) => inner.ShowRecovery(flow);
    public Task<PasswordAnswer?> AskPasswordAsync(PasswordRequest request) => Task.FromResult<PasswordAnswer?>(null);
    public Task<T> RunWithHelloOwnerAsync<T>(string message, Func<IntPtr, Task<T>> verify) => verify(IntPtr.Zero);
    public void Notify(string text, NoticeLevel level) { }
}

/// <summary>Düzeneğin sahte görüntü süreci (1.9.8): dosya adına göre bağlı, içeriği değişen ya da hâlâ açılan görüntü.</summary>
internal sealed class FakeImage : Apfs.Windows.Images.IImageHost
{
    public static readonly string[] Paths = [@"C:\Downloads\Installer 2027.dmg", @"Z:\Backups\MacBook.sparsebundle", @"Z:\Backups\Old.sparseimage"];

    public event Action<Apfs.Windows.Images.ImageReply?>? Received;
    public void Start() { }
    public void Dispose() { }
    public bool WaitForExit(TimeSpan limit) => true;

    public void Send(Apfs.Windows.Images.ImageRequest r)
    {
        if (r.Op != Apfs.Windows.Images.ImageRequest.Open || r.Path == Paths[2]) return;
        Received?.Invoke(new(Apfs.Windows.Images.ImageReply.Mounted, r.Seq, r.Path == Paths[0]
            ? [new(0, "Installer", VolumeStatus.Mounted, "M:", null, null, Format: VolumeStatus.HfsPlus)]
            : [new(0, "Time Machine Backups", VolumeStatus.Mounted, "L:", null, null, Snapshots: 24, SnapshotFolder: VolumeStatus.TimeMachineFolder), new(1, "Vault", VolumeStatus.NeedsPassword, null, null, null)]));
    }
}

/// <summary>Düzeneğin sahte hizmet kanalı: senaryoya göre durum; öbür istekler yanıtsız.</summary>
internal sealed class FakeChannel(string scenario) : ITrayChannel
{
    public const string BusyText = "A file on this disk is open or being copied. If you eject now, the copy stops; your Mac disk is not harmed.";
    public const string FailedText = "A block checksum on the disk does not match; this part may be damaged. Nothing was written to your disk.";

    public static VolumeStatus ChipVolume() =>
        new(1, "Macintosh HD - Data", VolumeStatus.HardwareEncrypted, null, null, WinText.U("Volume.HardwareEncrypted"), Uuid: Guid.Empty.ToString());

    public Task<T?> SendAsync<T>(Request request, TimeSpan timeout)
    {
        if (scenario is "down" or "down-off" or "images-down") throw new TimeoutException();
        if (request.Op.StartsWith("recover-", StringComparison.Ordinal)) return Task.FromResult((T?)Recover(request));
        if (request.Op != "status") return Task.FromResult<T?>(default);
        object status = new StatusResponse(Disks(), [], 0);
        return Task.FromResult((T?)status);
    }

    /// <summary>Kurtarma penceresinin görünümü (1.9.8; <c>--view recover…</c>).</summary>
    public string Recovery { get; init; } = "";

    /// <summary>Kopyalanan sahte dosyaların hedefi; "recover-done" gerçekten birkaç küçük dosya kopyalar.</summary>
    public static string RecoveryTarget => s_target.Value;

    private static readonly Lazy<string> s_target = new(() =>
    {
        string folder = Directory.CreateTempSubdirectory("hashido-shot-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } };
        return folder;
    });

    private object? Recover(Request r)
    {
        // Hedefin bulunduğu gerçek disk: yalnız "recover-problem"da kurtarılan disk odur
        int own = 90;
        if (Recovery == "recover-problem")
            for (int n = 0; n < 32; n++)
                try { Apfs.Windows.Recovery.RecoveryTarget.Check(n, null, RecoveryTarget); }
                catch (ApfsException) { own = n; break; }
        string id = $"PhysicalDrive{own}";
        string drive = Path.Combine(RecoveryTarget, "kaynak");
        switch (r.Op)
        {
            case "recover-list":
                return new RecoveryListResponse(Recovery == "recover-empty" ? [] :
                    [new(id, id, WinText.U("Disk.PhysicalName", 6, "250 GB"), true, false), .. Recovery == "recover-problem" ? [] : new RecoverableDisk[] { new("PhysicalDrive8", "PhysicalDrive8", "SanDisk Extreme 55AE (931 GB)", false, false) }]);
            case "recover-start" when Recovery == "recover-done":
                Directory.CreateDirectory(drive);
                for (int i = 0; i < 12; i++) File.WriteAllText(Path.Combine(drive, $"{i}.txt"), "x");
                goto default;
            case "recover-folders": return new RecoveryFoldersResponse(["/a"]);
            case "recover-stop" or "recover-retry": return new UnlockResponse(false, "");
            default:
                if (Recovery == "recover-scan") return new RecoveryStatus("s", RecoveryStatus.Scanning, (long)(DateTime.UtcNow - _started).TotalSeconds * 40_000_000 + 60_000_000_000, 250_000_000_000);
                if (Recovery == "recover-done") return new RecoveryStatus("s", RecoveryStatus.Ready, Volumes: [new(0, 0, "Photos", RecoveryVolumeStatus.Ready, drive, RecordsLost: true)]);
                return new RecoveryStatus("s", RecoveryStatus.Ready, Volumes:
                    [new(0, 0, "Photos", RecoveryVolumeStatus.Ready, "R:"), new(0, 1, "Archive", RecoveryVolumeStatus.Ready, "S:", AllOld: true), new(0, 2, "Vault", RecoveryVolumeStatus.Skipped), new(0, 3, "", RecoveryVolumeStatus.Lost)],
                    CanScan: true, ScanSeconds: 7800);
        }
    }

    private readonly DateTime _started = DateTime.UtcNow;

    /// <summary>1.9.7: yalnız HFS+ birimi olan disk.</summary>
    private static DiskStatus HfsDisk() => new("PhysicalDrive7", @"\\.\PhysicalDrive7", WinText.U("Disk.PhysicalName", 7, "465 GB"),
        [new(0, "Time Machine", VolumeStatus.Mounted, "H:", null, null, Format: VolumeStatus.HfsPlus)]);

    private List<DiskStatus> Disks() => scenario switch
    {
        "empty" or "images-only" => [],
        "images" => [HfsDisk()],
        "hfs-only" => [HfsDisk()],
        // 1.9.8: hiçbir birimi açılamayan disk ("Dosyaları kurtar…" satırın altında)
        "broken" => [new("PhysicalDrive6", @"\\.\PhysicalDrive6", WinText.U("Disk.PhysicalName", 6, "250 GB"), []), HfsDisk()],
        // 1.9.8: Time Machine diski (yedek sayısı bağlantı), tek yedekli ve başka anlık görüntülü birimler
        "snapshots" =>
        [
            new("4", @"\\.\PhysicalDrive4", "Disk 4 (931 GB)",
                [new(0, "Time Machine Backups", VolumeStatus.Mounted, "T:", null, null, Snapshots: 124, SnapshotFolder: VolumeStatus.TimeMachineFolder)]),
            new("5", @"\\.\PhysicalDrive5", "Disk 5 (465 GB)",
            [
                new(0, "Macintosh HD - Data", VolumeStatus.Mounted, "S:", null, null, Snapshots: 1, SnapshotFolder: VolumeStatus.TimeMachineFolder),
                new(1, "Photos", VolumeStatus.Mounted, "F:", null, null, Snapshots: 3, SnapshotFolder: "Snapshots"),
            ]),
        ],
        // 1.9.7: karışık disk (yazmaya açılabilen APFS bölümü + düğmesiz HFS+ bölümü + açılamayan HFS+ bölümü) ve altında HFS+ disk
        "hfs" =>
        [
            new("3", @"\\.\PhysicalDrive3", "Disk 3 (298 GB)",
            [
                new(0, "Photos", VolumeStatus.Mounted, "F:", null, null, Container: 0),
                new(0, "Old Mac", VolumeStatus.Mounted, "K:", null, null, Container: 1, Format: VolumeStatus.HfsPlus),
                new(0, "Backup", VolumeStatus.Failed, null, null, FailedText, Container: 2, Format: VolumeStatus.HfsPlus),
            ]),
            HfsDisk(),
        ],
        // 1.9.6: aygıtın adı başlıkta (USB kutusu sürücünün adını geçiriyor)
        "model" =>
        [
            new("2", @"\.\PhysicalDrive2", "KIOXIA EXCERIA PLUS G2 (931 GB)", [new(0, "Photos", VolumeStatus.Mounted, "E:", null, null)]),
        ],
        "multi" =>
        [
            new("3", @"\\.\PhysicalDrive3", "Disk 3 (298 GB)",
            [
                new(0, "C1-Plain", VolumeStatus.Mounted, "F:", null, null, Writable: true, Container: 0),
                new(1, "C3-Sensitive", VolumeStatus.Mounted, "G:", null, null, Writable: true, Container: 0),
                new(2, "C2-Vault", VolumeStatus.NeedsPassword, null, "cat's name", null, Container: 0, Uuid: Guid.Empty.ToString()),
                new(0, "Backup", VolumeStatus.Mounted, "H:", null, null, Container: 1),
            ], WriteBlockReason: null),
        ],
        // 1.9.6: kullanıcının Disk 3'ü, hepsi salt okunur: tek birimli bölüm · yalnız kilitli bölüm · [bağlı, kilitli, bağlı]
        "multi-ro" =>
        [
            new("3", @"\\.\PhysicalDrive3", "Disk 3 (298 GB)",
            [
                new(0, "A-Duz", VolumeStatus.Mounted, "E:", null, null, Container: 0),
                new(0, "B-Sifreli", VolumeStatus.NeedsPassword, null, null, null, Container: 1, Uuid: Guid.Empty.ToString()),
                new(0, "C1-Duz", VolumeStatus.Mounted, "F:", null, null, Container: 2),
                new(1, "C2-Sifreli", VolumeStatus.NeedsPassword, null, null, null, Container: 2, Uuid: Guid.Empty.ToString()),
                new(2, "C3-Duyarli", VolumeStatus.Mounted, "G:", null, null, Container: 2),
            ]),
        ],
        "readme" => Readme(),
        // 1.9.4: Mac'in iç diski: sistem birimi gizli, veri birimi çipli şifreli; yanında sıradan bir disk
        "chip" =>
        [
            new("2", @"\\.\PhysicalDrive2", "Disk 2 (931 GB)", [new(0, "Photos", VolumeStatus.Mounted, "E:", null, null)]),
            new("5", @"\\.\PhysicalDrive5", "Disk 5 (500 GB)",
            [
                new(0, "Macintosh HD", VolumeStatus.Hidden, null, null, null),
                ChipVolume(),
            ]),
        ],
        "busy" =>
        [
            new("2", @"\\.\PhysicalDrive2", "Disk 2 (931 GB)", [new(0, "Photos", VolumeStatus.Mounted, "E:", null, null)]),
        ],
        _ =>
        [
            new("2", @"\\.\PhysicalDrive2", "Disk 2 (931 GB)", [new(0, "Photos", VolumeStatus.Mounted, "E:", null, null)]),
            new("4", @"\\.\PhysicalDrive4", "Disk 4 (1.81 TB)", [new(0, "Archive", VolumeStatus.NeedsPassword, null, "first holiday", null, Uuid: Guid.Empty.ToString())]),
            new("6", @"\\.\PhysicalDrive6", "Disk 6 (250 GB)",
            [
                new(0, "Old Mac", VolumeStatus.Mounted, "K:", null, null, WriteBlockReason: "This volume has snapshots; only volumes without snapshots can be opened for writing."),
                new(1, "System data", VolumeStatus.Failed, null, null, FailedText),
            ]),
        ],
    };

    /// <summary>README görselleri (eski <c>readme/readme-shots.cs</c>'in örnek verisi): salt okunur, kilitli şifreli (ipuçlu),
    /// yazılabilir; disk boyutu hizmetin biçimleyicisiyle (<see cref="Apfs.Windows.Localization.SizeText"/>). Birim adları ve ipucu
    /// README'nin dilinde, düzenek betiğinden gelir (<c>APFS_DEV_README_NAMES</c> = "ad1|ad2|ad3|ipucu"; örnek veri kodda değil,
    /// <c>ResourceTests.NoHardcodedTurkishText</c>); yoksa İngilizce.</summary>
    private static List<DiskStatus> Readme()
    {
        var names = (Environment.GetEnvironmentVariable("APFS_DEV_README_NAMES") ?? "Photos|Archive|Projects|our first trip").Split('|');
        string D(int n, long bytes) => WinText.U("Disk.PhysicalName", n, Apfs.Windows.Localization.SizeText.Format(bytes, System.Globalization.CultureInfo.CurrentCulture));
        return
        [
            new("2", @"\\.\PhysicalDrive2", D(2, 1_000_204_886_016L), [new(1, names[0], VolumeStatus.Mounted, "E:", null, null)]),
            new("4", @"\\.\PhysicalDrive4", D(4, 2_000_398_934_016L),
                [new(1, names[1], VolumeStatus.NeedsPassword, null, names[3], null, Uuid: Guid.Empty.ToString())]),
            new("3", @"\\.\PhysicalDrive3", D(3, 500_107_862_016L), [new(1, names[2], VolumeStatus.Mounted, "F:", null, null, Writable: true)], Writable: true),
        ];
    }

    /// <summary>Sahte boş alan: E: rahat, K: %10'dan az boş.</summary>
    public DriveSpace? Space(string drive) => scenario == "readme" ? ReadmeSpace(drive) : drive.ToUpperInvariant() switch
    {
        "E:" => new DriveSpace(999_653_638_144, 285_600_000_000),
        "K:" => new DriveSpace(250_685_575_168, 11_811_160_064),
        "F:" or "G:" => new DriveSpace(320_072_933_376, 172_872_933_376),
        "H:" => new DriveSpace(120_000_000_000, 80_000_000_000),
        _ => null,
    };

    private static DriveSpace? ReadmeSpace(string drive) => drive.ToUpperInvariant() switch
    {
        "E:" => new DriveSpace(1000_204_000_000L, 286_400_000_000L),
        "F:" => new DriveSpace(500_107_000_000L, 173_200_000_000L),
        _ => null,
    };
}
