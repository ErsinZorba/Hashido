using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Apfs.Crypto;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows;

/// <summary>
/// Güncellemede kilidi açık şifreli birimlerin anahtarlarının yeni hizmete BELLEKTE devri (1.9.5, kullanıcı kararı 2026-12-12, seçenek C):
/// eski hizmet setup'ı başlatmadan hemen önce anahtarları (birim UUID'si → VEK) sayfa dosyası destekli ADLANDIRILMIŞ bir bölüm nesnesine
/// yazar (diskte dosya yok; DACL ve sahip yalnız SYSTEM) ve tanıtıcısını setup sürecine de kopyalar: eski hizmet durduktan sonra nesne setup
/// yaşadıkça yaşar, setup çıkınca kendiliğinden yok olur. Yeni hizmet açılışta (SCM'ye "çalışıyor" demeden, taramadan önce) yalnız
/// geçerli kurulum izi (<see cref="ServiceUpdatePolicy.Pending"/>) varken nesneyi açar, sahibini ve DACL'ini denetler, okur, içeriği
/// SIFIRLAR. Ad izdeki zamandan türer (<see cref="NameFor"/>); ad zaten varsa (başkası yaratmış) yazılmaz. <c>Global\</c> nesnesi yaratmak
/// <c>SeCreateGlobalPrivilege</c> ister (yönetici/hizmet) ve sahibi SYSTEM yapamayan sahte nesne reddedilir; yine de sahte bir anahtar en
/// fazla birimi AÇMAYAN anahtardır (kullanılmadan önce denenir, açmazsa parola sorulur). Anahtar günlüğe yazılmaz.
/// </summary>
public static class KeyHandover
{
    /// <summary>Bölümün boyu (tek sayfa).</summary>
    public const int SectionBytes = 4096;

    private const uint Magic = 0x3148_4B48; // "HKH1"
    private const int HeaderBytes = 8, EntryBytes = 16 + VolumeKey.Length;

    /// <summary>Bir bölüme sığan en çok anahtar.</summary>
    public const int MaxEntries = (SectionBytes - HeaderBytes) / EntryBytes;

    /// <summary>
    /// Nesnenin adı: kurulu hizmette <c>Global\HashidoKeyHandover-&lt;iz anı&gt;</c>; geliştirme kipinde (<paramref name="devPipe"/>, Claude
    /// yönetici değil) <c>Local\HashidoKeyHandover-&lt;kanal&gt;-&lt;iz anı&gt;</c>.
    /// </summary>
    public static string NameFor(DateTime atUtc, string? devPipe) => devPipe is null
        ? $"Global\\HashidoKeyHandover-{atUtc.Ticks}"
        : $"Local\\HashidoKeyHandover-{devPipe}-{atUtc.Ticks}";

    /// <summary>
    /// Bölümü yaratır ve anahtarları yazar. Sahip ve tek izinli hesap <paramref name="owner"/> (kurulu hizmette SYSTEM). Anahtar yoksa, çoksa
    /// ya da ad zaten varsa null.
    /// </summary>
    /// <exception cref="Win32Exception">Nesne yaratılamadı ya da eşlenemedi.</exception>
    public static Section? Write(string name, SecurityIdentifier owner, IReadOnlyList<VolumeKey> keys)
    {
        if (keys.Count == 0 || keys.Count > MaxEntries) return null;
        var buffer = new byte[SectionBytes];
        try
        {
            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), Magic);
            BitConverter.TryWriteBytes(buffer.AsSpan(4, 4), keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                var at = buffer.AsSpan(HeaderBytes + i * EntryBytes, EntryBytes);
                keys[i].VolumeUuid.TryWriteBytes(at[..16]);
                keys[i].CopyTo(at[16..]);
            }
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{owner.Value}D:P(A;;GA;;;{owner.Value})", 1, out IntPtr sd, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
                var handle = CreateFileMappingW(new IntPtr(-1), ref sa, PageReadWrite, 0, SectionBytes, name);
                int error = Marshal.GetLastWin32Error();
                if (handle.IsInvalid) throw new Win32Exception(error);
                if (error == ErrorAlreadyExists)
                {
                    handle.Dispose(); // başkasının nesnesine yazılmaz
                    return null;
                }
                try
                {
                    IntPtr view = MapViewOfFile(handle, FileMapWrite, 0, 0, SectionBytes);
                    if (view == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    try { Marshal.Copy(buffer, 0, view, SectionBytes); }
                    finally { UnmapViewOfFile(view); }
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
                return new Section(handle);
            }
            finally { LocalFree(sd); }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    /// <summary>
    /// Nesneyi açar, sahibi ve DACL'i yalnız <paramref name="owner"/> mı bakar, anahtarları okur ve içeriği sıfırlar. Nesne yoksa, güvenilmezse
    /// ya da biçim tutmazsa boş liste (çağıran anahtarları birimi açtıklarını denemeden kullanmaz; kullanmadıklarını bırakır).
    /// </summary>
    public static List<VolumeKey> Take(string name, SecurityIdentifier owner) => Take(name, owner, out _);

    /// <summary>
    /// <see cref="Take(string, SecurityIdentifier)"/>; liste boşsa <paramref name="why"/> nedeni söyler (teknik günlük için; 1.9.6: önceden
    /// beş çıkış da sessizdi): "no-object (Win32 n)", "owner-or-dacl", "view (Win32 n)", "magic", "count n". Anahtar ya da içerik taşımaz.
    /// </summary>
    public static List<VolumeKey> Take(string name, SecurityIdentifier owner, out string? why)
    {
        var keys = new List<VolumeKey>();
        using var handle = OpenFileMappingW(FileMapRead | FileMapWrite | ReadControl, false, name);
        if (handle.IsInvalid)
        {
            why = $"no-object (Win32 {Marshal.GetLastWin32Error()})";
            return keys;
        }
        if (!OnlyOwnerCanOpen(handle, owner))
        {
            why = "owner-or-dacl";
            return keys;
        }
        IntPtr view = MapViewOfFile(handle, FileMapRead | FileMapWrite, 0, 0, SectionBytes);
        if (view == IntPtr.Zero)
        {
            why = $"view (Win32 {Marshal.GetLastWin32Error()})";
            return keys;
        }
        var buffer = new byte[SectionBytes];
        try
        {
            Marshal.Copy(view, buffer, 0, SectionBytes);
            Marshal.Copy(new byte[SectionBytes], 0, view, SectionBytes); // okunan anahtar nesnede kalmaz
            if (BitConverter.ToUInt32(buffer, 0) != Magic)
            {
                why = "magic";
                return keys;
            }
            int count = BitConverter.ToInt32(buffer, 4);
            if (count < 1 || count > MaxEntries)
            {
                why = $"count {count}";
                return keys;
            }
            why = null;
            for (int i = 0; i < count; i++)
            {
                var at = buffer.AsSpan(HeaderBytes + i * EntryBytes, EntryBytes);
                keys.Add(VolumeKey.FromBytes(new Guid(at[..16]), at[16..]));
            }
            return keys;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            UnmapViewOfFile(view);
        }
    }

    /// <summary>Sahip <paramref name="owner"/> ve DACL'de yalnız ona izin veren girdiler var (en az bir).</summary>
    private static bool OnlyOwnerCanOpen(SafeKernelHandle handle, SecurityIdentifier owner)
    {
        const uint info = 0x1 | 0x4; // OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION
        GetKernelObjectSecurity(handle, info, null, 0, out uint needed);
        if (needed == 0 || needed > 64 * 1024) return false;
        var raw = new byte[needed];
        if (!GetKernelObjectSecurity(handle, info, raw, needed, out _)) return false;
        try
        {
            var sd = new RawSecurityDescriptor(raw, 0);
            if (sd.Owner != owner || sd.DiscretionaryAcl is not { Count: > 0 } acl) return false;
            foreach (var ace in acl)
                if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed } c || c.SecurityIdentifier != owner) return false;
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Yazılmış bölümün bu süreçteki tanıtıcısı; <see cref="Dispose"/> yalnız bu tanıtıcıyı kapatır (kopyalar nesneyi yaşatır).</summary>
    public sealed class Section : IDisposable
    {
        private readonly SafeKernelHandle _handle;

        internal Section(SafeKernelHandle handle) => _handle = handle;

        /// <summary>
        /// Tanıtıcının bir kopyasını <paramref name="process"/>'e verir (setup; süreç onu bilmez, çıkınca kapanır). Başarısızsa false.
        /// </summary>
        public bool GiveTo(SafeProcessHandle process) =>
            DuplicateHandle(GetCurrentProcess(), _handle, process, out _, 0, false, DuplicateSameAccess);

        public void Dispose() => _handle.Dispose();
    }

    /// <summary>Geliştirme testleri: süreç kimliğiyle (tanıtıcı çoğaltma hakkıyla) açar.</summary>
    public static SafeProcessHandle OpenForHandover(int processId)
    {
        var h = OpenProcess(ProcessDupHandle, false, processId);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return h;
    }

    internal sealed class SafeKernelHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    private const uint PageReadWrite = 0x04, FileMapWrite = 0x2, FileMapRead = 0x4, ReadControl = 0x00020000, DuplicateSameAccess = 0x2,
        ProcessDupHandle = 0x0040;
    private const int ErrorAlreadyExists = 183;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    // LocalSystem sürecinde yerel kütüphaneler yalnız System32'den
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeKernelHandle CreateFileMappingW(IntPtr file, ref SECURITY_ATTRIBUTES attributes, uint protect, uint sizeHigh, uint sizeLow, string name);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeKernelHandle OpenFileMappingW(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MapViewOfFile(SafeKernelHandle mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeKernelHandle source, SafeProcessHandle targetProcess, out IntPtr target,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeKernelHandle handle, uint requested, byte[]? descriptor, uint length, out uint needed);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
