using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Apfs.Tray.Ui;
using Apfs.Windows.Tray;
using static Apfs.Tray.Native;

namespace Apfs.Tray.Dev;

/// <summary>
/// Pencere yeri ölçümü (1.9.9; yalnız geliştirme kanalı, görüntü düzeneğinin <c>--view place</c> görünümü): kutular ve ana pencere her ekranda bir
/// kez açılır, orta noktalarının beklenen yerden sapması ve görünürken aldıkları bütün yerler yazılır. İmleç oynatılmaz, yeri taklit edilir
/// (<see cref="OpenWindows.ProbeCursor"/>). ⚠️ Öbür görünümlerin tersine pencereler kullanıcının EKRANINDA görünür: önce haber verilir.
/// Çıktı: <c>--shot</c> yolundaki metin dosyası (İngilizce: geliştirme çıktısı).
/// </summary>
internal static class PlaceProbe
{
    private const int SW_MINIMIZE = 6;

    private delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumProc proc, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr l);

    private delegate bool MonitorProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr l);

    private sealed record Screen(RECT Work, double Scale)
    {
        public POINT Middle => new() { X = Work.Left + Work.Width / 2, Y = Work.Top + Work.Height / 2 };
        public override string ToString() => $"{Work.Left},{Work.Top} {Work.Width}x{Work.Height} @{Scale * 100:0}%";
    }

    /// <summary>Görünen pencerelerin yerlerini ayrı iş parçacığında ~1 ms'de bir izler: ilk gösterildiği yer ve sonraki her değişiklik.</summary>
    private sealed class Watcher : IDisposable
    {
        private readonly Dictionary<IntPtr, List<string>> _seen = [];
        private readonly Thread _thread;
        private volatile bool _stop;

        public Watcher()
        {
            uint ui = GetCurrentThreadId();
            _thread = new Thread(() =>
            {
                var clock = Stopwatch.StartNew();
                var last = new Dictionary<IntPtr, RECT>();
                while (!_stop)
                {
                    EnumThreadWindows(ui, (h, _) =>
                    {
                        if (!IsWindowVisible(h) || !GetWindowRect(h, out var r) || r.Width < 100) return true;
                        if (last.TryGetValue(h, out var old) && old.Equals(r)) return true;
                        last[h] = r;
                        lock (_seen)
                        {
                            if (!_seen.TryGetValue(h, out var steps)) _seen[h] = steps = [];
                            steps.Add($"{clock.ElapsedMilliseconds}ms {r.Left},{r.Top} {r.Width}x{r.Height}");
                        }
                        return true;
                    }, IntPtr.Zero);
                    Thread.Sleep(1);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        public string Steps(IntPtr h)
        {
            lock (_seen) return _seen.TryGetValue(h, out var s) ? string.Join(" > ", s) : "-";
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    public static async Task RunAsync(AppController app, WpfUiHost host, Func<string, Task> open, string outPath)
    {
        var lines = new List<string>();
        var screens = new List<Screen>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (m, _, _, _) =>
        {
            screens.Add(new Screen(WorkArea(m), GetDpiForMonitor(m, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 ? dpi / 96.0 : 1));
            return true;
        }, IntPtr.Zero);
        TaskCompletionSource<Window> shown = new();
        DialogWindow.Shown += w => shown.TrySetResult(w);

        IntPtr taken = IntPtr.Zero; // son kutu gösterilince ön planda olan pencere ve klavye odağı
        IInputElement? focused = null;

        async Task DialogAsync(string name, Func<Task> show, RECT expected, Screen screen)
        {
            shown = new TaskCompletionSource<Window>();
            using var watch = new Watcher();
            _ = show();
            var w = await shown.Task;
            (taken, focused) = (GetForegroundWindow(), Keyboard.FocusedElement);
            await Task.Delay(350);
            lines.Add(Line(name, w, expected, screen, watch));
            w.Close();
            await Task.Delay(120);
        }

        foreach (var screen in screens)
        {
            var other = screens.FirstOrDefault(s => s != screen) ?? screen;
            lines.Add($"== {screen}");
            OpenWindows.ProbeCursor = screen.Middle;
            foreach (string view in new[] { "unlock", "unlock-long-hint", "problem", "consent", "write", "problem-write" })
                await DialogAsync($"cursor here: {view}", () => open(view), screen.Work, screen);
            await DialogAsync("cursor here: hello", () => HelloOwnerWindow.ShowAsync("Hello"), screen.Work, screen);
            await DialogAsync("cursor here: recover", () => app.RecoverAsync(), screen.Work, screen);

            // Kurtarma penceresinin sayfası simge durumundayken değişir, sonra pencere geri getirilir
            shown = new TaskCompletionSource<Window>();
            await app.RecoverAsync();
            var recovery = await shown.Task;
            await app.Recovery.SelectDiskAsync(app.Recovery.Disks![0].Id);
            await app.Recovery.SetTargetAsync(FakeChannel.RecoveryTarget);
            await Task.Delay(200);
            using (var watched = new Watcher())
            {
                ShowWindow(OpenWindows.Handle(recovery), SW_MINIMIZE);
                await Task.Delay(300);
                await app.Recovery.StartAsync();
                await Task.Delay(300);
                ShowWindow(OpenWindows.Handle(recovery), SW_RESTORE);
                await Task.Delay(500);
                lines.Add(Line("recover, page changed while minimized", recovery, screen.Work, screen, watched));
            }
            await app.Recovery.StopAsync();
            recovery.Close();
            await Task.Delay(300);

            using var watch = new Watcher();
            var main = new MainWindow(app, null);
            main.ShowAndActivate();
            await Task.Delay(900);
            lines.Add(Line("cursor here: main window", main, screen.Work, screen, watch));

            OpenWindows.ProbeCursor = other.Middle;
            GetWindowRect(main.Handle, out var box);
            await DialogAsync("main here, cursor elsewhere: unlock", () => open("unlock"), screen.Work, screen);
            await DialogAsync("main here, cursor elsewhere: consent", () => ConsentWindow.AskAsync(main, ConsentAsk.First), screen.Work, screen);
            // Kendiliğinden açılan pencere klavyeyi almaz: etkin ana pencere öbür ekranda da olsa ön plan değişmez
            SetForegroundWindow(main.Handle);
            await Task.Delay(100);
            main.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            var focus = Keyboard.FocusedElement;
            IntPtr active = GetForegroundWindow();
            await DialogAsync("main active: problem", () => open("problem"), screen.Work, screen);
            bool kept = GetForegroundWindow() == active && taken == active && ReferenceEquals(focused, focus) && ReferenceEquals(Keyboard.FocusedElement, focus);
            lines.Add($"{(kept ? "OK " : "BAD")} unattended window leaves the foreground and the focus alone (main active: {active == main.Handle}, focus: {focus?.GetType().Name ?? "none"})");
            await DialogAsync("owned by main: inform", () => host.InformAsync(main, null, "Text", InformIcon.Info), box, screen);
            ShowWindow(main.Handle, SW_MINIMIZE);
            await Task.Delay(300);
            await DialogAsync("main minimized, cursor on the other screen: unlock", () => open("unlock"), other.Work, other);
            main.CloseForExit();
            await Task.Delay(200);
        }
        OpenWindows.ProbeCursor = null;
        await File.WriteAllLinesAsync(outPath, lines);
    }

    private static string Line(string name, Window w, RECT expected, Screen screen, Watcher watch)
    {
        IntPtr h = OpenWindows.Handle(w);
        GetWindowRect(h, out var r);
        double dx = r.Left + r.Width / 2.0 - (expected.Left + expected.Width / 2.0), dy = r.Top + r.Height / 2.0 - (expected.Top + expected.Height / 2.0);
        bool inside = r.Left >= screen.Work.Left && r.Top >= screen.Work.Top && r.Right <= screen.Work.Right && r.Bottom <= screen.Work.Bottom;
        bool good = inside && Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2;
        return $"{(good ? "OK " : "BAD")} {name}: off {dx:0.#},{dy:0.#} px; {r.Left},{r.Top} {r.Width}x{r.Height} = {r.Width / screen.Scale:0}x{r.Height / screen.Scale:0} DIP; " +
            $"dpi {GetDpiForWindow(h)} (WPF {System.Windows.Media.VisualTreeHelper.GetDpi(w).DpiScaleX * 96:0}); inside {inside}; {watch.Steps(h)}";
    }
}
