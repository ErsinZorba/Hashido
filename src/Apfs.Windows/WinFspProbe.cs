using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Apfs.Windows;

/// <summary>
/// WinFsp'nin kullanıcı modu DLL'i bu süreçte yüklenebilir mi (1.9.5). winfsp.net'in kendi arama sırasıyla aynı: önce adıyla
/// (Windows'un DLL arama sırası), olmazsa 32 bit kayıt görünümündeki <c>SOFTWARE\WinFsp\InstallDir</c> + <c>bin\winfsp-x64.dll</c>;
/// ikisi de yoksa winfsp.net <c>Fsp.Interop.Api</c>'nin tür başlatıcısında <see cref="DllNotFoundException"/> atar ve hizmet
/// (<c>Fsp.Service</c>'ten türediği için) daha kurulurken çöker. Hizmet kendini kurmadan önce, tepsi hizmete ulaşamadığında sorar.
/// </summary>
public static class WinFspProbe
{
    /// <summary>Geliştirme kancası: WinFsp'nin kurulum klasörü yerine bu klasör (adıyla arama yapılmaz); yalnız dev kipinde okunur.</summary>
    public const string DevDirVariable = "APFS_DEV_WINFSP_DIR";

    /// <summary>Bu mimarinin DLL adı (winfsp.net'inki gibi).</summary>
    public static string DllName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "winfsp-a64.dll",
        Architecture.X86 => "winfsp-x86.dll",
        _ => "winfsp-x64.dll",
    };

    /// <param name="dev">Geliştirme kipi (<c>--console</c> hizmeti, <c>--pipe</c> tepsisi): <see cref="DevDirVariable"/> okunur.</param>
    public static bool IsAvailable(bool dev)
    {
        string? devDir = dev ? Environment.GetEnvironmentVariable(DevDirVariable) : null;
        if (devDir is not null) return CanLoad(Path.Combine(devDir, "bin", DllName));
        return CanLoad(DllName) || (InstallDir() is { } dir && CanLoad(Path.Combine(dir, "bin", DllName)));
    }

    /// <summary>
    /// Kurulu WinFsp'nin sürümü ("2.2.26323": DLL'in dosya sürümünün ilk üç parçası; 1.9.6 — 2.2.26323'e yükseltme
    /// yalnız sessiz güncellemede yapıldığı için sahada hangisinin çalıştığı günlükten okunur, rapora GİRMEZ); bulunamazsa null.
    /// </summary>
    /// <param name="dev">Geliştirme kipi: <see cref="DevDirVariable"/> verilmişse o klasör.</param>
    public static string? InstalledVersion(bool dev)
    {
        string? dir = (dev ? Environment.GetEnvironmentVariable(DevDirVariable) : null) ?? InstallDir();
        return dir is null ? null : VersionIn(dir);
    }

    /// <summary><paramref name="dir"/>'in <c>bin</c> klasöründeki DLL'in sürümü (<see cref="InstalledVersion"/>); yoksa null.</summary>
    public static string? VersionIn(string dir)
    {
        try
        {
            string dll = Path.Combine(dir, "bin", DllName);
            if (!File.Exists(dll)) return null;
            var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
            return $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Kayıttaki kurulum klasörü (32 bit görünüm: <c>WOW6432Node</c>); yoksa null.</summary>
    public static string? InstallDir()
    {
        try
        {
            using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = hklm32.OpenSubKey(@"SOFTWARE\WinFsp");
            return key?.GetValue("InstallDir") as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>Yükleyip hemen bırakır (süreçte zaten yüklüyse yalnız sayacı artar, düşer).</summary>
    private static bool CanLoad(string nameOrPath)
    {
        if (!NativeLibrary.TryLoad(nameOrPath, out IntPtr module)) return false;
        NativeLibrary.Free(module);
        return true;
    }
}
