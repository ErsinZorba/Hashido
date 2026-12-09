using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Apfs.Windows.Tray;

namespace Apfs.Windows;

/// <summary>
/// Windows bildirimi (toast; 1.9.4, surum194Plan P7), PAKETSİZ WinRT: <see cref="WindowsHello"/> deseni (<c>RoGetActivationFactory</c> +
/// vtable çağrısı; SDK paketi yok). Eski tepsi balonu Windows 11'de bildirim merkezinde KALMIYOR; toast kalıyor.
/// Gönderen kimliği <see cref="AppId"/> YALNIZ bildirimlerde: ad ve simge kayıt defterinden (<see cref="RegisterIdentity"/>; geliştirme
/// örneğinde kayıt yok, kimlik yazısı görünür). Tepsi pencereleri ve Başlat kısayolu kimlik TAŞIMAZ (1.9.3'teki gibi Windows'un
/// türettiği kimlik): taşırsa eski sürümde görev çubuğuna sabitlenmiş Hashido'nun yanında ikinci düğme açılıyordu (ölçüm 2026-12-08).
/// DİKKAT: <c>ToastNotifier.Setting</c> gösterimden ÖNCE çağrılmaz: hiç bildirim göstermemiş kimlikte 0x80070490 döner (1.9.3 P4.1'in
/// "paketsiz süreç gönderemiyor" sonucu bundandı; 2026-12-07 ölçümü). Kimlik kaydı gerekmez; ilk gösterim kimliği Windows'a yazar.
/// Hiçbir yol istisna fırlatmaz: hata HRESULT olarak döner, çağıran eski balona düşer.
/// </summary>
public static class WindowsToast
{
    /// <summary>Bildirimlerin gönderen kimliği (AUMID; <c>installer/APFS-for-Windows.iss</c> <c>ToastAppId</c> aynı değer).</summary>
    public const string AppId = "Hashido.Tray";

    /// <summary>Bildirimdeki simge: tepsinin yanındaki PNG (.ico'yu Windows kendi zeminine oturtup maviye çeviriyordu; ölçüm 2026-12-08).</summary>
    public const string IconFileName = "toast-icon.png";

    /// <summary>Sıradan bilgi haberi (bağlandı, kilit açıldı…) bildirim merkezinden bu süre sonra düşer; uyarılar ve güncelleme haberleri Windows'un varsayılanıyla (3 gün) kalır.</summary>
    public static readonly TimeSpan InfoLifetime = TimeSpan.FromHours(4);

    /// <summary>Bildirim yükünün (XML, UTF-8) üst sınırı; Windows 5 KB'tan büyüğünü reddeder.</summary>
    internal const int MaxPayloadBytes = 4096;

    private static readonly Guid IToastNotificationManagerStatics = new("50AC103F-D235-4598-BBEF-98FE4D1A3AD4");
    private static readonly Guid IToastNotificationFactory = new("04124B20-82C6-4229-B109-FD9ED4662B53");
    private static readonly Guid IXmlDocumentIO = new("6CD0E74E-EE65-4489-9EBF-CA43E87BA637");
    private static readonly Guid IXmlDocument = new("F7F3A506-1E87-42D6-BCFB-B8C809FA5494");
    private static readonly Guid IPropertyValueStatics = new("629BDBC8-D932-4FF4-96B9-8D96C5C1E858");
    private static readonly Guid IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");

    /// <summary>
    /// <c>IReference&lt;DateTime&gt;</c>: Windows'un kaydındaki değer (<c>HKCR\Interface</c>, "__FIReference_1_Windows__CFoundation__CDateTime";
    /// <c>WindowsToastTests</c> denetler). 1.9.3 taslağının pinterface hesabı (3AE9E4CB…) bu yapı türünde yanlıştı: QueryInterface
    /// E_NOINTERFACE verir ve süreli bildirim hiç gitmez (ölçüm 2026-12-07).
    /// </summary>
    internal static readonly Guid ReferenceOfDateTime = new("5541D8A7-497C-5AA4-86FC-7713ADBF2A2C");

    /// <summary><c>TypedEventHandler&lt;ToastNotification, Object&gt;</c> (pinterface; Windows'un kaydıyla da aynı; testle denetlenir).</summary>
    internal static readonly Guid TypedEventHandlerOfToastAndObject = new("AB54DE2D-97D9-5528-B6AD-105AFE156530");

    /// <summary>
    /// Bildirimin taşıdığı protokol adresi (1.9.4): tıklanınca Windows adresi açar; kurulum (<c>.iss</c> <c>ToastScheme</c>) adresi
    /// <c>apfs-tray.exe --show</c>'a bağlar. Paketsiz uygulamada COM etkinleştiricisi olmadan bildirim MERKEZİNDEN tıklama sürece
    /// ulaşmıyordu; adres tepsi kapalıyken ve eski bildirimde de ana pencereyi açar. Komut adresin içeriğini almaz.
    /// </summary>
    public const string LaunchScheme = "hashido-tray";

    /// <inheritdoc cref="LaunchScheme"/>
    public const string LaunchUri = LaunchScheme + ":show";

    /// <summary>Bildirime açılır kutuda tıklandı (tepsi çalışırken). İş parçacığı havuzundan gelir.</summary>
    public static event Action? Activated;

    /// <summary>Kimlik kaydının yeri (HKCU altında) ve değerleri: gönderen adı ve <paramref name="appDir"/>'deki simge.</summary>
    public static (string Key, string Name, string IconPath) IdentityValues(string appDir) =>
        (@"Software\Classes\AppUserModelId\" + AppId, Branding.ProductName, Path.Combine(appDir, IconFileName));

    /// <summary>
    /// Bildirimlerin adı ve simgesi bu kullanıcı için kayıt defterine yazılır (kurulu tepsi, her açılışta; değer aynıysa yazılmaz).
    /// Simge dosyası yoksa yazılmaz. Kaldırma kaldıranın kaydını siler (<c>.iss</c> [Registry] HKCU). Hata yalnız izlenir.
    /// </summary>
    public static void RegisterIdentity(string appDir)
    {
        try
        {
            var (key, name, icon) = IdentityValues(appDir);
            if (!File.Exists(icon)) return;
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key);
            if (k.GetValue("DisplayName") as string != name) k.SetValue("DisplayName", name);
            if (k.GetValue("IconUri") as string != icon) k.SetValue("IconUri", icon);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Trace.WriteLine($"Toast identity: {e.GetType().Name}"); }
    }

    /// <summary>Bilgi haberi sınırlı süre kalır; uyarı, hata ve <paramref name="lasting"/> (güncelleme haberleri) Windows'un varsayılanıyla.</summary>
    public static TimeSpan? Lifetime(NoticeLevel level, bool lasting) => lasting || level != NoticeLevel.Info ? null : InfoLifetime;

    /// <summary>
    /// Bildirimin XML'i: tek metin satırı (gönderen adı Windows'ta zaten "Hashido"). XML'de geçersiz denetim karakterleri atılır, metin
    /// kaçışlanır; yük <see cref="MaxPayloadBytes"/>'ı aşarsa metin kısaltılıp "…" eklenir. <paramref name="launch"/> verilirse tıklama o
    /// protokol adresini açar (<see cref="LaunchUri"/>); verilmezse yalnız tepsi çalışırken açılır kutudaki tıklama işler.
    /// </summary>
    public static string Payload(string text, string? launch = null)
    {
        var clean = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c)) // yalnız tam çift geçer; tek başına vekil XML'de geçersiz
            {
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) clean.Append(c).Append(text[++i]);
            }
            else if (c is '\t' or '\n' or '\r' || (c >= 0x20 && c != 0xFFFE && c != 0xFFFF)) clean.Append(c);
        }
        string body = clean.ToString();
        for (bool cut = false; ; cut = true)
        {
            string open = launch is null ? "<toast>" : "<toast activationType=\"protocol\" launch=\"" + SecurityElement.Escape(launch) + "\">";
            string xml = open + "<visual><binding template=\"ToastGeneric\"><text>"
                + SecurityElement.Escape(body + (cut ? "…" : "")) + "</text></binding></visual></toast>";
            if (Encoding.UTF8.GetByteCount(xml) <= MaxPayloadBytes) return xml;
            int keep = body.Length * 9 / 10;
            if (keep > 0 && char.IsHighSurrogate(body[keep - 1])) keep--; // vekil çifti bölünmez
            body = body[..keep];
        }
    }

    /// <summary>
    /// Bildirim gönderilir (çağıran iş parçacığında; tepsi sıralı bir arka plan işinde çağırır). 0 = Windows kabul etti (kullanıcı
    /// Hashido bildirimlerini kapattıysa da 0: onun seçimi). Diğer her değer HRESULT; çağıran eski balona düşer.
    /// </summary>
    public static int Show(string text, TimeSpan? lifetime, string? launch = null)
    {
        _ = RoInitialize(1); // MTA; zaten kuruluysa yok sayılır
        IntPtr manager = IntPtr.Zero, notifier = IntPtr.Zero, doc = IntPtr.Zero, toast = IntPtr.Zero;
        try
        {
            int hr = Factory("Windows.UI.Notifications.ToastNotificationManager", IToastNotificationManagerStatics, out manager);
            if (hr != 0) return hr;
            hr = WithString(AppId, h => Slot<FnStrOut>(manager, 7)(manager, h, out notifier)); // CreateToastNotifierWithId
            if (hr != 0) return hr;
            hr = LoadXml(Payload(text, launch), out doc);
            if (hr != 0) return hr;
            hr = Factory("Windows.UI.Notifications.ToastNotification", IToastNotificationFactory, out var factory);
            if (hr != 0) return hr;
            try { hr = Slot<FnPtrOut>(factory, 6)(factory, doc, out toast); } // CreateToastNotification
            finally { Marshal.Release(factory); }
            if (hr != 0) return hr;
            if (lifetime is { } span && (hr = SetExpiration(toast, DateTimeOffset.Now + span)) != 0) return hr;
            hr = Slot<FnPtrOutToken>(toast, 11)(toast, Handler.Instance, out _); // add_Activated
            if (hr != 0) return hr;
            hr = Slot<FnPtr>(notifier, 6)(notifier, toast); // Show
            if (hr == 0) Keep(ref toast); // tıklama olayı gelsin diye bildirim nesnesi bir süre tutulur
            return hr;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Trace.WriteLine($"Toast: {e.GetType().Name}");
            return e.HResult == 0 ? -1 : e.HResult;
        }
        finally
        {
            foreach (var p in new[] { toast, doc, notifier, manager }) if (p != IntPtr.Zero) Marshal.Release(p);
        }
    }

    private static readonly Lock KeepLock = new();
    private static readonly Queue<IntPtr> Kept = new();

    private static void Keep(ref IntPtr toast)
    {
        lock (KeepLock)
        {
            Kept.Enqueue(toast);
            while (Kept.Count > 32) Marshal.Release(Kept.Dequeue());
        }
        toast = IntPtr.Zero; // sahiplik kuyrukta
    }

    private static int LoadXml(string xml, out IntPtr doc)
    {
        doc = IntPtr.Zero;
        IntPtr inst = IntPtr.Zero;
        int hr = WithString("Windows.Data.Xml.Dom.XmlDocument", h => RoActivateInstance(h, out inst));
        if (hr != 0) return hr;
        try
        {
            var io = IXmlDocumentIO;
            hr = Marshal.QueryInterface(inst, in io, out var ioPtr);
            if (hr != 0) return hr;
            try { hr = WithString(xml, h => Slot<FnStr>(ioPtr, 6)(ioPtr, h)); } // LoadXml
            finally { Marshal.Release(ioPtr); }
            if (hr != 0) return hr;
            var d = IXmlDocument;
            return Marshal.QueryInterface(inst, in d, out doc);
        }
        finally { Marshal.Release(inst); }
    }

    private static int SetExpiration(IntPtr toast, DateTimeOffset at)
    {
        int hr = Factory("Windows.Foundation.PropertyValue", IPropertyValueStatics, out var pv);
        if (hr != 0) return hr;
        try
        {
            hr = Slot<FnLongOut>(pv, 21)(pv, at.ToFileTime(), out var boxed); // CreateDateTime
            if (hr != 0) return hr;
            try
            {
                var iid = ReferenceOfDateTime;
                hr = Marshal.QueryInterface(boxed, in iid, out var reference);
                if (hr != 0) return hr;
                try { return Slot<FnPtr>(toast, 7)(toast, reference); } // put_ExpirationTime
                finally { Marshal.Release(reference); }
            }
            finally { Marshal.Release(boxed); }
        }
        finally { Marshal.Release(pv); }
    }

    private static int Factory(string cls, Guid iid, out IntPtr factory)
    {
        factory = IntPtr.Zero;
        if (WindowsCreateString(cls, cls.Length, out var h) != 0) return -1;
        try { return RoGetActivationFactory(h, ref iid, out factory); }
        finally { WindowsDeleteString(h); }
    }

    private static int WithString(string s, Func<IntPtr, int> use)
    {
        int hr = WindowsCreateString(s, s.Length, out var h);
        if (hr != 0) return hr;
        try { return use(h); }
        finally { WindowsDeleteString(h); }
    }

    /// <summary><c>TypedEventHandler&lt;ToastNotification, Object&gt;</c>: elle kurulmuş, ölümsüz COM nesnesi (tek örnek; sayaç tutmaz).</summary>
    private static class Handler
    {
        private static readonly FnQueryInterface Qi = QueryInterface;
        private static readonly FnRef AddRef = _ => 1;
        private static readonly FnRef Release = _ => 1;
        private static readonly FnInvoke InvokeFn = Invoke;
        public static readonly IntPtr Instance = Build();

        private static IntPtr Build()
        {
            var vtbl = Marshal.AllocHGlobal(4 * IntPtr.Size);
            Marshal.WriteIntPtr(vtbl, 0, Marshal.GetFunctionPointerForDelegate(Qi));
            Marshal.WriteIntPtr(vtbl, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(AddRef));
            Marshal.WriteIntPtr(vtbl, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(Release));
            Marshal.WriteIntPtr(vtbl, 3 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(InvokeFn));
            var obj = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(obj, vtbl);
            return obj;
        }

        private static int QueryInterface(IntPtr self, ref Guid iid, out IntPtr ppv)
        {
            if (iid == IUnknown || iid == IAgileObject || iid == TypedEventHandlerOfToastAndObject) { ppv = self; return 0; }
            ppv = IntPtr.Zero;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        private static int Invoke(IntPtr self, IntPtr sender, IntPtr args)
        {
            try { Activated?.Invoke(); }
            catch (Exception e) when (e is not OutOfMemoryException) { Trace.WriteLine($"Toast activated: {e.GetType().Name}"); }
            return 0;
        }
    }

    private static T Slot<T>(IntPtr obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnStrOut(IntPtr self, IntPtr s, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnStr(IntPtr self, IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnPtr(IntPtr self, IntPtr p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnPtrOut(IntPtr self, IntPtr p, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnPtrOutToken(IntPtr self, IntPtr p, out long token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnLongOut(IntPtr self, long value, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnQueryInterface(IntPtr self, ref Guid iid, out IntPtr ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnRef(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FnInvoke(IntPtr self, IntPtr sender, IntPtr args);

    [DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string s, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll")] private static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);
}
