using Apfs.Container;
using Apfs.Volume;
using Fsp;

namespace Apfs.Mount;

/// <summary>Disk görüntüsünden bağlanan sürücünün farkları (1.9.8); hizmetin disklerinde kullanılmaz.</summary>
/// <param name="SecuritySddl">Dosyaların erişim listesi; null = herkese okuma.</param>
/// <param name="ZoneIdentifier">Görüntü internetten indiyse işareti (<c>Zone.Identifier</c> akışının baytları): sürücüdeki her dosya onu gösterir,
/// böylece dışarı kopyalanan ya da oradan çalıştırılan programda Windows'un uyarısı kaybolmaz.</param>
/// <param name="MayChange">İçerik açıkken değişebilir: Windows'un dosya önbelleği kapalı kalır.</param>
/// <param name="Letters">Denenecek sürücü harfleri, sırasıyla; null = <see cref="DriveLetterAllocator.Order"/>.</param>
public sealed record MountOptions(string? SecuritySddl = null, byte[]? ZoneIdentifier = null, bool MayChange = false, IReadOnlyList<char>? Letters = null);

/// <summary>
/// Bir APFS ya da HFS+ birimini salt okunur sürücü harfine bağlar ve ayırır. Bağlama başarılı olunca birim sürücünündür: ayrılınca atılır (şifreli birimin
/// şifreleyicisi bellekte kalmasın; 1.9.1); bağlama düşerse birim çağıranda kalır.
/// </summary>
public sealed class ApfsMount : IDisposable
{
    private readonly FileSystemHost _host;
    private readonly IFileVolume _volume;

    private ApfsMount(FileSystemHost host, ApfsFileSystem fs, string mountPoint, IFileVolume volume)
    {
        _host = host;
        FileSystem = fs;
        MountPoint = mountPoint;
        _volume = volume;
    }

    public ApfsFileSystem FileSystem { get; }
    public string MountPoint { get; }

    /// <param name="mountPoint">"X:" biçiminde sürücü harfi; null ise <see cref="DriveLetterAllocator"/> seçer (T'den F'ye geriye).</param>
    /// <param name="onLog">Yalnız günlüğe gidecek bilgi (<see cref="ApfsFileSystem.Log"/>; bildirim değil).</param>
    /// <param name="options">Disk görüntüsünün sürücüsü (1.9.8); null = diskin sürücüsü.</param>
    public static ApfsMount Mount(IFileVolume volume, string? mountPoint, Action<string>? onError = null, Action<string>? onLog = null, MountOptions? options = null)
    {
        var fs = new ApfsFileSystem(volume, volume.TotalBytes, volume.FreeBytes, options);
        if (onError is not null) fs.Error += onError;
        if (onLog is not null) fs.Log += onLog;

        FileSystemHost host;
        try
        {
            host = DriveLetterAllocator.MountHost(fs, mountPoint, order: options?.Letters);
        }
        catch (DllNotFoundException e)
        {
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Mount.WinFspMissing"), e);
        }
        catch (TypeInitializationException e)
        {
            throw new ApfsException(ApfsErrorCode.Unsupported,
                CoreText.U("Mount.WinFspNotLoaded", e.InnerException?.Message ?? e.Message), e);
        }
        if (volume is ApfsVolume a) foreach (var w in a.SnapshotWarnings) onLog?.Invoke(w);
        return new ApfsMount(host, fs, host.MountPoint(), volume);
    }

    public void Dispose()
    {
        _host.Unmount();
        _host.Dispose();
        _volume.Dispose(); // sürücü ayrıldı, okuma bitti (ayırma düşerse birim atılmaz: sürücü hâlâ okuyor olabilir)
    }
}
