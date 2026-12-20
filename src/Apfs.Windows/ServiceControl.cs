using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Apfs.Windows;

/// <summary>
/// Tepsinin "Hizmeti başlat" düğmesi (1.9.6): hizmetin başlangıç türü SCM'den okunur (yükseltilmemiş kullanıcı da sorgulayabilir),
/// başlatma Windows'un kendi imzalı aracıyla (<c>sc.exe start</c>, UAC) yapılır — yükseltilmiş kodumuz yok, hizmetin izinleri değişmez (K7).
/// </summary>
public static class ServiceControl
{
    /// <summary>UAC penceresinde "Hayır" (ERROR_CANCELLED).</summary>
    public const int Cancelled = 1223;
    /// <summary>sc.exe: hizmet zaten çalışıyor (ERROR_SERVICE_ALREADY_RUNNING).</summary>
    public const int AlreadyRunning = 1056;

    /// <summary>Hizmet kurulu ve devre dışı DEĞİL; sorgu düşerse (izin, hizmet yok) false (düğme gösterilmez).</summary>
    public static bool IsStartable(string serviceName)
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, ServiceQueryConfig);
            if (svc == IntPtr.Zero) return false;
            try
            {
                var buffer = new byte[8192]; // QUERY_SERVICE_CONFIGW + metinleri
                if (!QueryServiceConfigW(svc, buffer, buffer.Length, out _)) return false;
                uint startType = BitConverter.ToUInt32(buffer, 4); // dwServiceType, dwStartType
                return startType != ServiceDisabled;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>
    /// <c>%SystemRoot%\System32\sc.exe start &lt;ad&gt;</c>, yükseltilmiş (UAC) ve gizli pencerede; çıkış kodunu döner. UAC reddi
    /// <see cref="Cancelled"/>; başlatılamazsa Win32 hata numarası.
    /// </summary>
    public static async Task<int> StartElevatedAsync(string serviceName)
    {
        string sc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "sc.exe");
        var psi = new ProcessStartInfo(sc, $"start {serviceName}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return -1;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Win32Exception e) { return e.NativeErrorCode; }
    }

    private const uint ScManagerConnect = 0x0001, ServiceQueryConfig = 0x0001, ServiceDisabled = 4;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(IntPtr service, byte[] buffer, int bufferSize, out int bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
