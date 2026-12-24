using System.Diagnostics;
using System.Globalization;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Windows.Tray;

/// <summary>
/// Çöken tepsinin kendini yeniden açması (1.9.9): simge kaybolmasın, çökme sorulabilsin. En çok <see cref="Interval"/>'de bir: açılır açılmaz
/// yine çöken program döngüye girmez. Yeni örnek eskisinin çıkmasını bekler (<see cref="RestartHandoff"/>), ana pencereyi açmaz.
/// </summary>
public static class CrashRestart
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>Yeni örneğin argümanı.</summary>
    public const string Argument = "--after-crash";

    /// <summary>Yeni örnek arayüzü bu kadar sonra kurar: çökmenin nedeni Windows'un masaüstü çizicisiyse (dwm) o da yeni toparlanıyordur.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    /// <summary>Kullanıcı "Çıkış" dedi ya da yeni örnek zaten başlatıldı: kapanırken çöken tepsi geri açılmaz.</summary>
    public static bool Exiting { get; set; }

    /// <param name="last">Son yeniden açılış; saat geri alınmışsa (gelecekte görünüyorsa) geçti sayılır.</param>
    public static bool Allowed(DateTime? last, DateTime nowUtc, bool shuttingDown, bool setupRunning) =>
        !shuttingDown && !setupRunning && !(last is { } t && t <= nowUtc && nowUtc - t < Interval);

    /// <summary>İşlenmeyen istisna kancasından, çökme kaydından SONRA. İstisna yutulmaz: bu süreç yine çöker.</summary>
    public static void Try()
    {
        if (Exiting) return;
        try
        {
            var now = DateTime.UtcNow;
            if (!Allowed(UserSettings.CrashRestartUtc, now, ReportRecorder.WindowsShuttingDown, UpdatePolicy.AnySetupRunning())) return;
            if (!UserSettings.SetCrashRestart(now)) return; // damga ÖNCE; yazılamıyorsa döngüyü durduracak bir şey yok
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (string arg in Arguments(Environment.ProcessId, PipeProtocol.PipeName)) info.ArgumentList.Add(arg);
            Process.Start(info)?.Dispose();
        }
        catch (Exception) { } // asıl istisnanın üstünü örtmesin
    }

    internal static List<string> Arguments(int pid, string pipe)
    {
        List<string> args = ["--restart", Argument, RestartHandoff.FromArg, pid.ToString(CultureInfo.InvariantCulture)];
        if (pipe != PipeProtocol.DefaultPipeName) args.AddRange(["--pipe", pipe]);
        return args;
    }
}
