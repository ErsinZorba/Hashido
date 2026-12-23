using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows;

/// <summary>
/// Bırakılana dek bilgisayarın KENDİLİĞİNDEN uyumasını engeller (1.9.8; saatler süren kurtarma). Kullanıcının "Uyku"su, kapağın kapanması ve ekranın
/// kararması engellenmez. Nedeni <c>powercfg /requests</c>'te görünür; süreç ölürse Windows kendisi kaldırır.
/// </summary>
public sealed class AwakeLock : IDisposable
{
    private const int SystemRequired = 1;
    private readonly SafeFileHandle _request;

    private AwakeLock(SafeFileHandle request) => _request = request;

    /// <returns>Windows isteği kabul etmezse null (iş yine sürer).</returns>
    public static AwakeLock? Hold(string reason)
    {
        var context = new ReasonContext { Flags = 1, Reason = reason }; // POWER_REQUEST_CONTEXT_SIMPLE_STRING
        var request = PowerCreateRequest(ref context);
        if (!request.IsInvalid && PowerSetRequest(request, SystemRequired)) return new AwakeLock(request);
        request.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (_request.IsClosed) return;
        PowerClearRequest(_request, SystemRequired);
        _request.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version, Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
        private readonly IntPtr _pad1, _pad2; // birliğin uzun biçimi
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle request, int kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle request, int kind);
}
