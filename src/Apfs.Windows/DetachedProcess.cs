using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows;

/// <summary>
/// Hizmetin başlattığı ve hizmetten BAĞIMSIZ yaşayan süreç (1.9.5, surum195Plan P3.1/P3.4): sessiz güncellemede setup hizmeti
/// (kendi başlatanını) durdurur, yine de sürmelidir. <c>CreateProcessW</c> doğrudan: tutamak MİRAS VERİLMEZ (hizmetin kanal, günlük,
/// disk tutamakları setup'a geçmesin; .NET'in <c>Process.Start</c>'ı mirası hep açar), pencere yok, iş nesnesinden ayrılmak istenir
/// (hizmet bir iş nesnesindeyse ve ayrılmaya izin vermiyorsa ayrılmadan yeniden denenir). Süreç başlatanın belirteciyle başlar
/// (hizmette SYSTEM; çağıran bürünmüyorken çağrılmalı — <see cref="System.IO.Pipes.NamedPipeServerStream.RunAsClient"/> DIŞINDA).
/// </summary>
public static class DetachedProcess
{
    /// <summary>Başlatır; süreç tutamağı (çıkışı izlemek için) ve kimliği döner.</summary>
    /// <param name="path">Tam yol (aranmaz).</param>
    /// <param name="arguments">Komut satırının program adından sonrası.</param>
    /// <param name="environment">Başlatanın ortamına eklenecek/üstüne yazılacak değişkenler (1.9.5, setup'ın TEMP'i hizmetin
    /// korumalı klasörü olsun, ortak <c>C:\Windows\Temp</c> değil); null = başlatanın ortamı.</param>
    /// <exception cref="Win32Exception">Başlatılamadı.</exception>
    public static (SafeProcessHandle Process, int Id) Start(string path, string arguments, IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new ArgumentException("path", nameof(path));
        var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        uint flags = CreateNoWindow | CreateNewProcessGroup | CreateUnicodeEnvironment;
        string? dir = System.IO.Path.GetDirectoryName(path);
        IntPtr block = environment is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
        try
        {
            if (!Create(path, arguments, flags | CreateBreakawayFromJob, dir, block, ref startup, out var info))
            {
                int error = Marshal.GetLastWin32Error();
                // İş nesnesi ayrılmaya izin vermiyor (5): ayrılmadan (hizmet sürecinde iş nesnesi yok; yalnız güvenli yön)
                if (error != 5 || !Create(path, arguments, flags, dir, block, ref startup, out info))
                    throw new Win32Exception(error == 5 ? Marshal.GetLastWin32Error() : error);
            }
            CloseHandle(info.hThread);
            return (new SafeProcessHandle(info.hProcess, ownsHandle: true), info.dwProcessId);
        }
        finally { if (block != IntPtr.Zero) Marshal.FreeHGlobal(block); }
    }

    /// <summary>Başlatanın ortamı + <paramref name="overrides"/> (adlar büyük/küçük harf ayırmadan), Windows'un sıralı "ad=değer\0…\0" bloğu.</summary>
    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v && k.Length > 0 && !k.StartsWith('=')) all[k] = v;
        foreach (var (k, v) in overrides) all[k] = v;
        var sb = new StringBuilder();
        foreach (var (k, v) in all) sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }

    /// <summary>Süreç bitti mi; bittiyse çıkış kodu.</summary>
    public static bool TryGetExitCode(SafeProcessHandle process, out int code)
    {
        code = 0;
        if (!GetExitCodeProcess(process, out uint raw)) return false;
        if (raw == StillActive) return false;
        code = unchecked((int)raw);
        return true;
    }

    private static bool Create(string path, string arguments, uint flags, string? dir, IntPtr environment, ref STARTUPINFO startup, out PROCESS_INFORMATION info)
    {
        var commandLine = new StringBuilder($"\"{path}\" {arguments}");
        return CreateProcessW(path, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, environment, dir, ref startup, out info);
    }

    private const uint CreateNoWindow = 0x08000000, CreateNewProcessGroup = 0x00000200, CreateUnicodeEnvironment = 0x00000400,
        CreateBreakawayFromJob = 0x01000000, StillActive = 259;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    // LocalSystem sürecinde yerel kütüphaneler yalnız System32'den (TrayRestart gibi)
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
