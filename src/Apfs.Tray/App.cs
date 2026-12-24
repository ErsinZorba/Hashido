using System.IO;
using System.Windows;
using Apfs.Windows.Reporting;

namespace Apfs.Tray;

/// <summary>Açılış seçenekleri (Program'dan: komut satırı, tek örnek "göster" olayı, rapor kuyruğu).</summary>
/// <param name="ShowEvent">Başka bir örnek (Başlat menüsü kısayolu) "pencereyi göster" dediğinde işaretlenir.</param>
/// <param name="Show">Açılışta ana pencere (<c>--show</c>).</param>
/// <param name="Updated">Setup güncelleme kipinin sonunda açtı (<c>--updated</c>, 1.8.0).</param>
/// <param name="Shot">Görüntü düzeneği (yalnız geliştirme kanalında; <see cref="Dev.ShotRig"/>); programda null.</param>
/// <param name="UpdatedByService">1.9.5: <c>--updated=service</c> (hizmetin sessiz kurulumundan sonra; olayın tetiği).</param>
/// <param name="Images">1.9.8: açılacak disk görüntüleri (<c>--open-image</c>).</param>
/// <param name="Reopen">1.9.8: onları kullanıcı değil, yeniden başlayan tepsi istedi (<c>--reopen</c>): sürücüleri Gezgin'de gösterilmez.</param>
internal sealed record LaunchOptions(EventWaitHandle? ShowEvent, bool Show, ReportRecorder Reports, bool Updated, Dev.ShotOptions? Shot,
    bool UpdatedByService = false, IReadOnlyList<string>? Images = null, bool Reopen = false);

/// <summary>
/// WPF uygulaması (XAML'siz; Main <see cref="Program"/>'da). Pencereler kapansa da süreç sürer (<see cref="ShutdownMode.OnExplicitShutdown"/>;
/// Ek A A12): programdan çıkış yalnız tepsi menüsündeki "Çıkış"tan (A11). Görünüm <see cref="Look"/>'ta (Fluent teması + palet).
/// </summary>
internal sealed class App : Application
{
    private readonly LaunchOptions _options;

    internal App(LaunchOptions options)
    {
        _options = options;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (options.Shot is { } shot)
        {
            // Düzenek: hata görüntünün yanına yazılır (programda yok)
            void Log(object? e) => File.AppendAllText(shot.Png + ".error.txt", e + Environment.NewLine);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject);
            DispatcherUnhandledException += (_, e) => Log(e.Exception);
        }
        // Arayüz iş parçacığındaki istisna: rapor yazılır, istisna YUTULMAZ (Handled false → süreç çöker; A9)
        DispatcherUnhandledException += (_, e) => Crash.Record(e.Exception);
        // Dağıtıcı Program.Run'da kendi döngüsüyle çalışır (Application.Run değil): Shutdown pencereleri kapatıp Exit'i verir,
        // döngüyü bitirmek bize kalır
        Exit += (_, _) => Dispatcher.InvokeShutdown();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (_options.Shot is not null) Dev.ShotRig.FakeContrast();
        Look.Install(this); // hiçbir pencereden önce: Fluent teması, palet, rol fırçaları
        // Korece arayüzde satır sözcük arasından kırılsın (1.9.0; temadan SONRA, hiçbir pencereden önce)
        if (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko")
            Ui.KoreanLines.Install();
        if (_options.Shot is { } shot)
        {
            Dev.ShotRig.Run(shot);
            return;
        }
        _ = new TrayHost(_options);
    }
}

/// <summary>Çökme raporu (eşzamanlı): onay varsa tepsinin kendi kuyruğuna, yoksa yeniden açılınca sorulmak üzere <c>problem.json</c>'a (1.9.9). Bir istisna bir kez yazılır.</summary>
internal static class Crash
{
    private static ReportRecorder? _reports;
    private static int _recorded;

    public static void Install(ReportRecorder reports)
    {
        _reports = reports;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Record(e.ExceptionObject as Exception);
            Apfs.Windows.Tray.CrashRestart.Try(); // 1.9.9; Record'un içinde DEĞİL: o ikinci girişte (WPF önce yazdıysa) hemen döner
        };
    }

    public static void Record(Exception? e)
    {
        if (Interlocked.Exchange(ref _recorded, 1) == 1) return; // WPF ve AppDomain olayları aynı çöküşü iki kez vermesin
        _reports?.RecordCrash(e, "tray");
    }
}
