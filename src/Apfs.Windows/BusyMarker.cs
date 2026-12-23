using System.Security.AccessControl;
using System.Security.Principal;
using Apfs.Windows.Ipc;

namespace Apfs.Windows;

/// <summary>
/// "Kullanıcının süren bir işi var" işareti (1.9.8): açık disk görüntüsünün süreci adlı bir mutex tutar, hizmet onu görünce sessiz güncellemeyi
/// bekletir (kurulum <c>apfs.exe</c>'yi kapatır). Tepsinin <see cref="Request.UiActive"/>'i yalnız pencereleri ve kendi oturumunu bilir. İşaret
/// yalnız vardır ya da yoktur; süreç nasıl biterse bitsin Windows kaldırır.
/// </summary>
public static class BusyMarker
{
    /// <summary>Kanal başına ayrı: geliştirme ve test süreçleri kurulu hizmeti bekletmesin.</summary>
    private static string Name => @"Global\Hashido.Busy" + (PipeProtocol.PipeName == PipeProtocol.DefaultPipeName ? "" : "." + PipeProtocol.PipeName);

    /// <summary>İşareti koyar; bırakılınca kalkar. Konamazsa null (iş yine yapılır).</summary>
    public static IDisposable? Hold()
    {
        var security = new MutexSecurity();
        // Başka oturumdaki kullanıcı da aynı işareti tutabilsin (var olanı açar), hizmet görebilsin
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        try { return MutexAcl.Create(initiallyOwned: false, Name, out _, security); }
        catch (UnauthorizedAccessException) // başka bir süreç koymuş: tam yetkiyle değil, verilen haklarla açılır
        {
            try { return Mutex.TryOpenExisting(Name, out var existing) ? existing : null; }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return null; }
        }
        catch (Exception e) when (e is IOException or WaitHandleCannotBeOpenedException) { return null; }
    }

    public static bool IsHeld()
    {
        try
        {
            if (!Mutex.TryOpenExisting(Name, out var held)) return false;
            held.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // var ama açtırmıyor
        catch (IOException) { return false; }
    }
}
