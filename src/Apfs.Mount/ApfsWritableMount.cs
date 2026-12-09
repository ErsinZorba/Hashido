using Apfs.Write;
using Fsp;

namespace Apfs.Mount;

/// <summary>
/// Bir birimi YAZILABİLİR sürücü harfine bağlar ve ayırır. Ayırma sırası:
/// WinFsp ayrılır (yazılabilir sürücüde Windows önbelleği kapalı olduğu için bütün veri zaten gelmiştir; ayırmadan sonra hiçbir
/// çağrı gelmez) → oturum kapatılır (son commit + blok 0). Aygıtın sahibi çağırandır.
/// </summary>
public sealed class ApfsWritableMount : IDisposable
{
    private readonly Action _unmount;
    private readonly WriteSession _session;
    private readonly bool _closeSession;
    private bool _disposed;

    private ApfsWritableMount(Action unmount, ApfsWritableFileSystem fs, WriteSession session, string mountPoint, bool closeSession)
    {
        _unmount = unmount;
        _session = session;
        _closeSession = closeSession;
        FileSystem = fs;
        MountPoint = mountPoint;
    }

    /// <summary>Testler: WinFsp'siz; ayırma <paramref name="unmount"/> (ör. atan) ile.</summary>
    internal static ApfsWritableMount ForTest(ApfsWritableFileSystem fs, WriteSession session, Action unmount, bool closeSession = true) =>
        new(unmount, fs, session, "T:", closeSession);

    public ApfsWritableFileSystem FileSystem { get; }
    public string MountPoint { get; }

    /// <param name="closeSession">true ise ayırırken oturum da kapatılır (tek birimli kullanım); false ise oturumu çağıran kapatır.</param>
    /// <param name="onChangeLost">Değişiklik kaybı (<see cref="ApfsWritableFileSystem.ChangeLost"/>); verilmezse
    /// <paramref name="onError"/>'a gider.</param>
    /// <param name="onFaulted">Oturumun commit'i yarıda kaldı (<see cref="ApfsWritableFileSystem.Faulted"/>, oturum başına bir kez);
    /// verilirse bu hata <paramref name="onChangeLost"/>'a gitmez. Bir WinFsp geri çağrısının içinden gelir: dinleyici sürücü
    /// AYIRMAMALI (kilitlenir), işi başka bir iş parçacığına bırakmalı.</param>
    /// <param name="onLog">Yalnız günlüğe gidecek bilgi (<see cref="ApfsWritableFileSystem.Log"/>; bildirim değil).</param>
    /// <param name="recycleBin">1.9.4: seçilen harf Bağlama Yöneticisi'ne kayıtlı bağlanır → Windows silinenleri kendi Geri
    /// Dönüşüm Kutusu'na taşır. Kayıt olmazsa (yöneticisiz süreç ya da başka bir kayıt hatası) düz harfe düşer, <see cref="RecycleBin"/> false olur ve
    /// <paramref name="onLog"/>'a yazılır. <paramref name="mountPoint"/> verilmişse yok sayılır (<c>\\.\X:</c> biçimi kendisi kayıtlıdır).</param>
    public static ApfsWritableMount Mount(WriteSession session, int volumeIndex, string? mountPoint, Action<string>? onError = null, bool closeSession = true,
        Action<string>? onChangeLost = null, Action<string>? onFaulted = null, Action<string>? onLog = null, bool recycleBin = false)
    {
        bool registered = mountPoint is null ? recycleBin : mountPoint.StartsWith(DriveLetterAllocator.RegisteredPrefix, StringComparison.Ordinal);
        // Kutu davranışı bağlamadan ÖNCE: Windows'un ilk çağrıları (kutu klasörü) bağlanır bağlanmaz gelebilir
        var fs = new ApfsWritableFileSystem(session, volumeIndex) { RecycleBin = registered };
        if (onError is not null) fs.Error += onError;
        if ((onChangeLost ?? onError) is { } lost) fs.ChangeLost += lost;
        if (onFaulted is not null) fs.Faulted += onFaulted;
        if (onLog is not null) fs.Log += onLog;
        FileSystemHost host;
        try
        {
            // null: T'den F'ye geriye (düz "X:"; kutu açıksa kayıtlı "\\.\X:")
            host = DriveLetterAllocator.MountHost(fs, mountPoint, registered && mountPoint is null, status =>
            {
                fs.RecycleBin = false;
                onLog?.Invoke(CoreText.T("Fs.RecycleBinUnavailable", status));
            });
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException)
        {
            fs.Dispose();
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Fs.WinFspMissing"), e);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
        string letter = DriveLetterAllocator.Letter(host.MountPoint());
        return new ApfsWritableMount(() => { host.Unmount(); host.Dispose(); }, fs, session, letter, closeSession)
        {
            VolumeGuid = fs.RecycleBin ? QueryVolumeGuid(letter) : null,
        };
    }

    /// <summary>Silinenler Windows'un Geri Dönüşüm Kutusu'na gidiyor (Bağlama Yöneticisi'ne kayıtlı bağlandı; 1.9.4).</summary>
    public bool RecycleBin => FileSystem.RecycleBin;

    /// <summary>
    /// Kayıtlı bağlamada Windows'un birime verdiği GUID ("{…}"; her bağlamada yeni). Tepsi, Gezgin'in bu GUID için kullanıcının
    /// kaydına bıraktığı birim kayıtlarını sürücü gidince siler (1.9.4; kullanıcı kararı 2026-12-07). Okunamazsa null.
    /// </summary>
    public string? VolumeGuid { get; private init; }

    private static string? QueryVolumeGuid(string letter)
    {
        var buf = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(letter + @"\", buf, buf.Length)) return null;
        string name = new string(buf).TrimEnd('\0'); // \\?\Volume{xxxxxxxx-…}\
        int open = name.IndexOf('{'), close = name.IndexOf('}');
        return open >= 0 && close == open + 37 && Guid.TryParse(name.AsSpan(open, 38), out _) ? name.Substring(open, 38) : null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, char[] volumeName, int length);

    /// <summary>
    /// Ayırır ve oturumu kapatır (son değişiklikler kalıcı olur, disk "düzgün kapatıldı" işaretlenir). Ayırma atsa da sürücünün
    /// zamanlayıcısı durur ve oturum kapanır (1.9.1; önceden ikisi de atlanıyor, oturum açık kalıyordu); ayırmanın istisnası
    /// yine çağırana gider. Sürücü sonradan çağrı alırsa durdurulmuş sürücü olarak reddeder (bkz. <see cref="ApfsWritableFileSystem"/>).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _unmount(); }
        finally
        {
            try { FileSystem.Dispose(); }
            finally { if (_closeSession) _session.Close(); }
        }
    }
}
