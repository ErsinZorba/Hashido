using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using Apfs.Windows.Tray;
using static Apfs.Tray.Native;

namespace Apfs.Tray.Ui;

/// <summary>
/// Programın açık pencereleri (ana pencere, panel, kutular): kalıcı kutu açılınca görünenler kilitlenir (WinForms'un
/// <c>ShowDialog</c>'u gibi: yalnız o an GÖRÜNEN pencereler; sonradan açılan panel kilitli olmaz — Ek A E8).
/// </summary>
internal static class OpenWindows
{
    private static readonly HashSet<Window> Open = [];
    private static readonly Dictionary<IntPtr, int> Locks = [];

    public static void Add(Window w)
    {
        Open.Add(w);
        w.Closed += (_, _) => Open.Remove(w);
    }

    /// <summary>Görünen öbür pencereleri kilitler; dönen işlem kilitleri açar (iç içe kutularda sayaçla).</summary>
    public static Action Lock(Window except)
    {
        var locked = new List<IntPtr>();
        foreach (var w in Open)
        {
            if (w == except) continue;
            IntPtr h = Handle(w);
            if (h == IntPtr.Zero || !IsWindowVisible(h)) continue;
            Locks[h] = Locks.GetValueOrDefault(h) + 1;
            if (Locks[h] == 1) EnableWindow(h, false);
            locked.Add(h);
        }
        return () =>
        {
            foreach (var h in locked)
            {
                int n = Locks.GetValueOrDefault(h) - 1;
                if (n <= 0)
                {
                    Locks.Remove(h);
                    EnableWindow(h, true);
                }
                else Locks[h] = n;
            }
        };
    }

    /// <summary>Pencere tutamacı (henüz kurulmadıysa sıfır).</summary>
    public static IntPtr Handle(Window w) => new WindowInteropHelper(w).Handle;

    /// <summary>Pencerenin ekran ölçeği (96 DPI = 1).</summary>
    public static double Scale(IntPtr h) => h == IntPtr.Zero ? 1 : GetDpiForWindow(h) / 96.0;

    /// <summary>Yer ölçümünün taklit imleci (yalnız düzenek; gerçek imleç oynatılmaz).</summary>
    internal static POINT? ProbeCursor { get; set; }

    /// <summary>
    /// Sahipsiz pencerenin ve ana pencerenin ilk açılışının ekranı (1.9.9; kural <see cref="WindowPlace.Pick"/>): ana pencere açıksa onunki, değilse
    /// imlecinki. Önceden ön plandaki pencerenin (herhangi bir programın) ekranıydı.
    /// </summary>
    public static ScreenArea TargetScreen()
    {
        IntPtr main = Open.OfType<MainWindow>().Select(Handle).FirstOrDefault(h => h != IntPtr.Zero);
        bool shown = main != IntPtr.Zero && IsWindowVisible(main);
        POINT? cursor = ProbeCursor ?? (GetCursorPos(out var p) ? p : null);
        return WindowPlace.Pick(shown ? ScreenOf(main) : null, shown, shown && IsIconic(main),
            cursor is { } c ? AreaOf(MonitorFromPoint(c, MONITOR_DEFAULTTONEAREST)) : null, AreaOf(MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY)));
    }

    /// <summary>Pencerenin bulunduğu ekran (simge durumundaysa geri geleceği ekran).</summary>
    public static ScreenArea ScreenOf(IntPtr h) => AreaOf(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST));

    /// <summary>Ekranın çalışma alanı ve KENDİ ölçeği (pencereninki değil: tutamak başka ölçekli bir ekranda kurulmuş olabilir).</summary>
    private static ScreenArea AreaOf(IntPtr monitor) => new(ToRectangle(WorkArea(monitor)),
        GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 ? dpi / 96.0 : 1);

    public static System.Drawing.Rectangle ToRectangle(RECT r) => System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);

    /// <summary>
    /// Pencerenin tutamağını kurar ve gösterilmeden açılacağı ekrana geçirir: tutamak ana ekranda ve onun ölçeğinde kurulur, Windows ölçeği ancak pencere öbür
    /// ekrana geçince değiştirir. Gösterilirken geçerse Windows onu yeniden boylayıp kaydırıyordu (iki monitörde kutular köşede açılıyordu; 1.9.9).
    /// </summary>
    public static IntPtr CreateOn(Window w, ScreenArea screen)
    {
        IntPtr front = GetForegroundWindow();
        IntPtr h = new WindowInteropHelper(w).EnsureHandle();
        Move(h, screen.Work.Left, screen.Work.Top);
        // Ölçek değişince WPF gizli pencereyi etkinleştiriyor (yalnız Hashido öndeyken): kendiliğinden açılan pencere klavyeyi almasın
        if (front != IntPtr.Zero && front != h && GetForegroundWindow() == h) SetForegroundWindow(front);
        return h;
    }

    /// <summary>Noktanın bulunduğu ekranın çalışma alanı.</summary>
    public static RECT WorkAreaAt(POINT p) => WorkArea(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST));

    /// <summary>Bütün ekranların sağı: pencere orada hazırlanır, kullanıcının ekranına girmez.</summary>
    public static POINT OffScreen => new()
    {
        X = GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN) + 200, Y = GetSystemMetrics(SM_YVIRTUALSCREEN),
    };

    /// <summary>Pencereyi fiziksel piksel konumuna taşır (etkinleştirmeden, sırasını değiştirmeden).</summary>
    public static void Move(IntPtr h, int x, int y) => SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

    /// <summary>Pencereyi fiziksel piksel konumuna ve boyuna getirir (etkinleştirmeden).</summary>
    public static void MoveResize(IntPtr h, int x, int y, int width, int height) =>
        SetWindowPos(h, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);

    /// <summary>
    /// Enter varsayılan düğmeye mi gider: odak bir düğmede (onay kutusu sayılmaz) ya da bağlantıda değilse evet. Düğme ve bağlantı
    /// Enter'la kendisi basılır (<see cref="PressFocused"/>).
    /// </summary>
    public static bool EnterGoesToDefault(object? focused) =>
        focused is not (Hyperlink or ButtonBase) || focused is ToggleButton && !IsExpanderHeader(focused);

    /// <summary>Açılır kartın (Expander) başlığı: Enter onu açıp kapatır (1.9.0; önceden Ayarlar'ın Tamam'ını uyguluyordu).</summary>
    private static bool IsExpanderHeader(object? focused) => focused is ToggleButton { TemplatedParent: Expander };

    /// <summary>Enter odaktaki düğmeyi ya da bağlantıyı basar (WPF'in kendi Enter davranışına bırakılmaz: tek ve belirli tık).</summary>
    public static void PressFocused(object? focused)
    {
        if (focused is ToggleButton { IsEnabled: true, TemplatedParent: Expander e }) e.IsExpanded = !e.IsExpanded;
        else if (focused is ButtonBase { IsEnabled: true } b) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, b));
        else if (focused is Hyperlink { IsEnabled: true } h) h.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, h));
    }
}

/// <summary>
/// Kutuların ortak penceresi (1.8.0'a kadar WinForms MessageDialog/PasswordForm/ConsentForm; WinUI'deki DialogWindow sözleşmesi): içerik
/// koddan kurulur, pencere içeriğe göre boylanır, Windows 11 kutusu düzeni (üstte içerik, altta eşit genişlikte düğmeler). Sahipli kutu
/// sahibin ortasında, görev çubuğunda değil; sahipsiz kutu ekranın ortasında, en üstte, görev çubuğunda (Ek A S3). Kalıcı kutu açıkken
/// programın görünen öbür pencereleri kilitli (<c>ShowDialog</c>'un iç içe döngüsü YOK: gösterilir, kapanması beklenir). Esc,
/// kapatma ve <see cref="Cancel"/> aynı sonuç. Enter odaktaki düğmeyi basar; odak düğmede değilse <see cref="OnEnter"/>.
/// </summary>
internal class DialogWindow : Window
{
    protected readonly Grid Root = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Window? _owner;
    private readonly bool _modal;
    private readonly bool _centerOnScreen;
    private Action? _unlock;
    private bool _refitOnRestore;
    private ScrollViewer? _bodyScroll; // üst alan: kutu ekrana sığmazsa yalnız o kaydırılır, düğmeler görünür kalır

    /// <summary>İçeriğin genişliği (DIP; pencerenin iç genişliği).</summary>
    protected double ContentWidth { get; set; } = 448;

    /// <param name="owner">Sahip pencere; null = sahipsiz (ekranın ortası, en üstte, görev çubuğunda).</param>
    /// <param name="modal">Kalıcı: açıkken öbür pencereler kilitli, açık-pencere sayacı çağıranda (Hello sahibi kalıcı değil).</param>
    /// <param name="titleBar">Başlık çubuğu (Hello sahibinde yok: kapatma düğmesi olmasın).</param>
    /// <param name="topmost">Sahipsiz kutu en üstte (rapor onayı DEĞİL: Ek A M2).</param>
    /// <param name="inTaskbar">Görev çubuğunda (sahipsiz kutular; rapor onayı sahipliyken de).</param>
    /// <param name="centerOnScreen">Sahipliyken de ekranın ortasında (rapor onayı: Ek A M2).</param>
    protected DialogWindow(string title, Window? owner, bool modal = true, bool titleBar = true, bool? topmost = null, bool? inTaskbar = null,
        bool centerOnScreen = false)
    {
        _owner = owner;
        _modal = modal;
        _centerOnScreen = centerOnScreen;
        Title = title;
        Icon = Look.AppIcon;
        Content = Root;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = titleBar ? WindowStyle.SingleBorderWindow : WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        Topmost = topmost ?? owner is null;
        ShowInTaskbar = inTaskbar ?? owner is null;
        if (owner is not null && OpenWindows.Handle(owner) != IntPtr.Zero) Owner = owner; // sahiplik
        Look.Frame(this);
        if (!titleBar)
            SourceInitialized += (_, _) =>
            {
                int round = 2; // DWMWCP_ROUND: çerçevesiz pencere de Windows 11'de yuvarlak köşeli ve gölgeli
                _ = DwmSetWindowAttribute(OpenWindows.Handle(this), DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            };
        OpenWindows.Add(this);
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += (_, e) =>
        {
            OnClosing();
            // Kilitler pencere YOK EDİLMEDEN açılır: Windows etkinliği kapanan kutudan sonra kilitsiz bir pencereye verir; kilit
            // Closed'da (WM_DESTROY) açılınca sahip/ana pencere hâlâ kilitliydi ve etkinlik başka bir programa gidiyordu (bağımsız
            // denetçi, wpfPlan 2.7; WPF'in kendi ShowDialog'u da kapatmadan önce açar)
            if (!e.Cancel) Release();
        };
        Closed += (_, _) =>
        {
            IsClosed = true;
            Release(); // kapanış olayı atlanırsa (yedek; ikinci çağrı etkisiz)
            _closed.TrySetResult();
        };
    }

    /// <summary>Kilitli pencereleri açar ve (kalıcı, sahipli kutuda) sahibi öne alır; bir kez.</summary>
    private void Release()
    {
        if (_unlock is null) return;
        _unlock();
        _unlock = null;
        if (_owner is not null && _modal && OpenWindows.Handle(_owner) is var h && h != IntPtr.Zero) SetForegroundWindow(h);
    }

    /// <summary>Pencere kapandı (kapatma düğmesi, Alt+F4 ya da <see cref="Window.Close"/>).</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Pencere kapanıyor (kapatma düğmesi, Alt+F4 ya da <see cref="Window.Close"/>): sonuç verilmediyse vazgeçmiş sayılır.</summary>
    protected virtual void OnClosing() { }

    /// <summary>Enter, odak bir düğmede değilken (metin alanı, onay kutusu…): kutunun varsayılan düğmesi (WinForms AcceptButton).</summary>
    protected virtual void OnEnter() { }

    /// <summary>Esc: kutu vazgeçilerek kapanır.</summary>
    protected virtual void Cancel() => Close();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
        else if (e.Key == Key.Enter)
        {
            // Önizlemede: onay kutusu Enter'ı kendisi işlemesin (Enter varsayılan düğmeye gider)
            e.Handled = true;
            var focused = Keyboard.FocusedElement;
            if (OpenWindows.EnterGoesToDefault(focused)) OnEnter();
            else OpenWindows.PressFocused(focused);
        }
    }

    /// <summary>Görüntü düzeneği: pencere ekran dışında kalır, etkinleşmez (kullanıcının odağı alınmaz).</summary>
    internal static bool Offscreen { get; set; }

    /// <summary>Gösterildi (düzenek görüntüyü bu andan sonra alır).</summary>
    internal static event Action<DialogWindow>? Shown;

    /// <summary>Pencereyi içeriğe göre boylar, yerine koyar, gösterir ve kapanana kadar bekler.</summary>
    /// <param name="activate">false: kullanıcı istemeden açılan pencere (rapor onayı, 1.9.9) klavyeyi almaz; önde görünür ama yazılan
    /// yazı ya da basılan Enter ona gitmez.</param>
    protected async Task ShowAndWaitAsync(IInputElement? focus = null, bool activate = true)
    {
        await PresentAsync(focus, activate);
        await _closed.Task;
    }

    /// <summary>Pencereyi gösterir (kapanmasını beklemez).</summary>
    protected async Task PresentAsync(IInputElement? focus = null, bool activate = true)
    {
        IntPtr h;
        if (Offscreen)
        {
            // Görüntü düzeneği: ekran dışında, etkinleştirmeden göster, içerik yüklenince ölç
            h = new WindowInteropHelper(this).EnsureHandle();
            var made = OpenWindows.ScreenOf(h);
            double scale = OpenWindows.Scale(h);
            FitSize(made);
            var off = OpenWindows.OffScreen;
            Left = off.X / scale;
            Top = off.Y / scale;
            ShowActivated = false;
            Show();
            await LoadedAsync();
            FitSize(made);
            (focus as FrameworkElement)?.BringIntoView();
            if (_modal) _unlock = OpenWindows.Lock(this);
            Shown?.Invoke(this);
            return;
        }
        // Windows açılış animasyonunu bir pencerenin yalnız İLK gösterilişinde oynatıyor: kutu ekran dışında ölçülüp ortaya
        // taşınınca animasyon sağdan kayarak, gizlenip yeniden gösterilince hiç oynamıyordu (WinUI kabul turu 2026-11-18). Bu yüzden
        // kutu GÖSTERİLMEDEN ölçülür, boyu ve yeri ona göre verilip ilk kez yerinde gösterilir; içerik yüklenince boy gerekirse
        // ortası sabit kalarak düzeltilir.
        if (_modal) _unlock = OpenWindows.Lock(this);
        // Yer: sahipliyse sahibin ortası, değilse hedef ekranın ortası. Yer ve boy fiziksel pikselle ve HEDEF ekranın ölçeğiyle
        IntPtr ownerHandle = _owner is null ? IntPtr.Zero : OpenWindows.Handle(_owner);
        ScreenArea screen;
        System.Drawing.Rectangle over;
        if (ownerHandle != IntPtr.Zero && !_centerOnScreen && IsWindowVisible(ownerHandle) && !IsIconic(ownerHandle) && GetWindowRect(ownerHandle, out var box))
        {
            screen = OpenWindows.ScreenOf(ownerHandle);
            over = OpenWindows.ToRectangle(box);
        }
        else
        {
            screen = OpenWindows.TargetScreen();
            over = screen.Work;
        }
        h = OpenWindows.CreateOn(this, screen);
        FitSize(screen);
        Center(h, over, screen);
        // Önde ve etkin (sahipsiz kutu arkada kalmasın); etkinleştirilmeyen pencere yalnız öne konur
        ShowActivated = activate;
        Show();
        if (activate)
        {
            Activate();
            SetForegroundWindow(h);
        }
        else SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE); // HWND_TOP
        await LoadedAsync();
        FitSize(screen);
        Center(h, over, screen);
        if (focus is not null && activate) Keyboard.Focus(focus); // varsayılan düğme odakta (Enter/Esc); halkası yalnız klavye kullanılırken (FocusRing)
        (focus as FrameworkElement)?.BringIntoView(); // üst alan kaydırılıyorsa (uzun ipucu) parola alanı görünsün
        Shown?.Invoke(this);
    }

    /// <summary>Pencereyi <see cref="Window.Width"/> × <see cref="Window.Height"/> boyuyla alanın ortasına koyar (fiziksel piksel, ekranın ölçeğiyle).</summary>
    private void Center(IntPtr h, System.Drawing.Rectangle over, ScreenArea screen)
    {
        var r = WindowPlace.Center(Width, Height, over, screen);
        if (GetWindowRect(h, out var now) && OpenWindows.ToRectangle(now) == r) return;
        OpenWindows.MoveResize(h, r.Left, r.Top, r.Width, r.Height);
    }

    private async Task LoadedAsync()
    {
        if (Root.IsLoaded) return;
        var loaded = new TaskCompletionSource();
        Root.Loaded += (_, _) => loaded.TrySetResult();
        await loaded.Task;
    }

    /// <summary>Pencere boyu içeriğe göre (iç genişlik sabit <see cref="ContentWidth"/>; çerçeve kurulu pencereden ölçülür).</summary>
    /// <param name="screen">Pencerenin yerleştiği (ya da yerleşeceği) ekran: kutu onun çalışma alanından uzun olmaz.</param>
    private void FitSize(ScreenArea screen)
    {
        IntPtr h = OpenWindows.Handle(this);
        double scale = OpenWindows.Scale(h);
        double frameW = 0, frameH = 0;
        if (h != IntPtr.Zero && GetWindowRect(h, out var outer) && GetClientRect(h, out var inner))
        {
            frameW = (outer.Width - inner.Width) / scale;
            frameH = (outer.Height - inner.Height) / scale;
        }
        SetBodyMaxHeight(double.PositiveInfinity);
        Root.Measure(new Size(ContentWidth, double.PositiveInfinity));
        double content = Root.DesiredSize.Height > 0 ? Root.DesiredSize.Height : 160;
        // Çalışma alanından uzun kutu (ör. Mac'te yazılmış çok uzun parola ipucu): üst alan kısalır ve kaydırılır; önceden pencere
        // ekrandan taşıyor, düğmeler görünmüyordu (1.9.0).
        double room = Math.Floor(screen.Work.Height / screen.Scale - frameH);
        if (_bodyScroll is not null && room > 0 && content > room)
        {
            SetBodyMaxHeight(Math.Max(120, _bodyScroll.DesiredSize.Height - (content - room)));
            Root.Measure(new Size(ContentWidth, double.PositiveInfinity));
            content = Root.DesiredSize.Height;
        }
        Width = ContentWidth + frameW;
        Height = Math.Ceiling(content) + frameH;
    }

    /// <summary>
    /// İçerik değişti (kurtarma penceresinin sayfaları): boy yeniden hesaplanır, pencerenin ortası yerinde kalır. Simge durumunda pencerenin çerçevesi
    /// ölçülemez (yanlış boyla geri geliyordu): geri getirilince hesaplanır.
    /// </summary>
    protected void Refit()
    {
        IntPtr h = OpenWindows.Handle(this);
        if (h == IntPtr.Zero || IsClosed || !IsLoaded) return;
        _refitOnRestore = IsIconic(h);
        if (_refitOnRestore || !GetWindowRect(h, out var r)) return;
        var screen = OpenWindows.ScreenOf(h);
        double before = Height;
        UpdateLayout(); // içerideki değişiklik köke yansısın: yoksa kökün ölçüsü önbellekten eski hâliyle gelir
        FitSize(screen);
        if (Offscreen || Math.Abs(Height - before) < 1) return;
        var place = WindowPlace.Center(Width, Height, OpenWindows.ToRectangle(r), screen);
        OpenWindows.MoveResize(h, r.Left, place.Top, place.Width, place.Height); // yana oynamaz: kullanıcı kenara çekmiş olabilir
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (_refitOnRestore && WindowState != WindowState.Minimized) Dispatcher.BeginInvoke(Refit); // ilk çizimden önce
    }

    /// <summary>
    /// Üst alanın en çok boyu; kaydırma alanından köke kadar ölçü geçersiz kılınır (yalnız alan geçersiz kalırsa aynı boyutla
    /// yapılan <c>Root.Measure</c> eski ölçüyü döndürüyordu).
    /// </summary>
    private void SetBodyMaxHeight(double value)
    {
        if (_bodyScroll is null || _bodyScroll.MaxHeight.Equals(value)) return;
        _bodyScroll.MaxHeight = value;
        // Yalnız gerçekten kaydırılırken Tab ile odak alır (klavyeyle oklarla kaydırılsın); sığan kutuda fazladan sekme durağı yok
        _bodyScroll.Focusable = !double.IsPositiveInfinity(value);
        for (DependencyObject? e = _bodyScroll; e is not null; e = System.Windows.Media.VisualTreeHelper.GetParent(e) ?? LogicalTreeHelper.GetParent(e))
        {
            if (e is UIElement u) u.InvalidateMeasure();
            if (ReferenceEquals(e, Root)) break;
        }
    }

    // ---- Windows 11 kutusu düzeni ----

    /// <summary>Üst alan (içerik) + alt alan (düğmeler eşit genişlikte; tek düğme sağ yarıda).</summary>
    protected void Layout(UIElement body, params Button[] buttons)
    {
        Root.Children.Clear(); // sayfaları değişen pencerede (kurtarma) önceki sayfanın yerine
        Root.RowDefinitions.Clear();
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _bodyScroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        var top = new Border { Padding = new Thickness(24, 22, 24, 22), BorderThickness = new Thickness(0, 0, 0, 1), Child = _bodyScroll };
        top.SetResourceReference(Border.BackgroundProperty, "LayerFillColorAltBrush");
        top.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        Root.Children.Add(top);
        if (buttons.Length > 2)
        {
            // Üç seçenekli kutu (1.9.6): yan yana; bir düğmenin metni sütununa sığmazsa alt alta (iki düğmeli kutular değişmez)
            var choices = new ChoiceButtons { Margin = new Thickness(24, 20, 24, 24) };
            foreach (var b in buttons)
            {
                b.HorizontalAlignment = HorizontalAlignment.Stretch;
                choices.Children.Add(b);
            }
            Grid.SetRow(choices, 1);
            Root.Children.Add(choices);
            return;
        }
        var footer = new Grid { Margin = new Thickness(24, 20, 24, 24) };
        int columns = Math.Max(2, buttons.Length);
        for (int i = 0; i < columns; i++)
        {
            if (i > 0) footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        int start = columns - buttons.Length;
        for (int i = 0; i < buttons.Length; i++)
        {
            buttons[i].HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(buttons[i], (start + i) * 2);
            footer.Children.Add(buttons[i]);
        }
        Grid.SetRow(footer, 1);
        Root.Children.Add(footer);
    }

    /// <summary>Düğme: kutunun düğmesi metniyle (eylem kutuyu kapatır).</summary>
    protected static Button Button(string text, ButtonKind kind, Action onClick) => UiKit.Button(text, kind, onClick);
}

/// <summary>
/// Üç seçenekli kutunun düğmeleri (1.9.6): eşit sütunlarda yan yana; bir düğmenin metni sütununa sığmıyorsa (uzun dillerde) hepsi alt alta,
/// tam genişlikte, aynı sırayla. Karar ölçüm sırasında verilir (düğmelerin kendi şablonu ve yazı tipiyle).
/// </summary>
internal sealed class ChoiceButtons : Panel
{
    private const double Gap = 8;

    /// <summary>Son ölçümde alt alta dizildi (düzenek için).</summary>
    public bool Stacked { get; private set; }

    protected override Size MeasureOverride(Size available)
    {
        int n = InternalChildren.Count;
        if (n == 0) return default;
        double width = double.IsInfinity(available.Width) ? 0 : available.Width;
        double widest = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, c.DesiredSize.Width);
        }
        double column = (width - Gap * (n - 1)) / n;
        Stacked = width > 0 && widest > column + 0.5;
        double height = 0, rowWidth = 0;
        foreach (UIElement c in InternalChildren)
        {
            c.Measure(new Size(Stacked ? width : Math.Max(0, column), double.PositiveInfinity));
            height = Stacked ? height + c.DesiredSize.Height : Math.Max(height, c.DesiredSize.Height);
            rowWidth += c.DesiredSize.Width;
        }
        if (Stacked) height += Gap * (n - 1);
        return new Size(width > 0 ? width : rowWidth + Gap * (n - 1), height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        int n = InternalChildren.Count;
        double column = (final.Width - Gap * (n - 1)) / Math.Max(1, n);
        double x = 0, y = 0;
        foreach (UIElement c in InternalChildren)
        {
            if (Stacked)
            {
                c.Arrange(new Rect(0, y, final.Width, c.DesiredSize.Height));
                y += c.DesiredSize.Height + Gap;
            }
            else
            {
                c.Arrange(new Rect(x, 0, Math.Max(0, column), final.Height));
                x += column + Gap;
            }
        }
        return final;
    }
}
