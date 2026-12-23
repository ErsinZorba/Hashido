namespace Apfs.Volume;

/// <summary>
/// Salt okunur bağlanabilen bir birim (1.9.7): APFS (<see cref="ApfsVolume"/>) ya da HFS+ (<see cref="Hfs.HfsVolume"/>). Salt okunur WinFsp
/// sürücüsü, ad çözümü, sıkıştırılmış dosya okuyucusu ve komut satırı yalnız bunu kullanır. Bilinçli olarak YAZMA METODU YOKTUR: yazma
/// yalnız APFS'te, <c>Apfs.Write</c> ile.
/// </summary>
public interface IFileVolume : IDisposable
{
    /// <summary>Biçimin Windows'a bildirilen adı: "APFS" ya da "HFS+".</summary>
    string FormatName { get; }
    string Name { get; }
    Guid Uuid { get; }
    long LastModTimeNs { get; }
    bool IsCaseInsensitive { get; }
    /// <summary>Sürücünün göstereceği toplam ve boş alan (APFS'te kapsayıcınınki: birimler alanı paylaşır).</summary>
    long TotalBytes { get; }
    long FreeBytes { get; }

    Inode Root { get; }
    Inode GetInode(ulong id);
    /// <summary>Klasörde listelenen girdinin inode'u. HFS+'ta kimlikten üst klasöre götüren kayıt kayıpsa girdi ancak klasörüyle bulunur.</summary>
    Inode GetInode(DirEntry entry, ulong folder) => GetInode(entry.FileId);
    Inode? TryGetInode(ulong id);
    DirectoryIndex GetDirectory(ulong dirId);
    ulong GetFileSize(Inode inode);
    string? ReadSymlinkTarget(ulong id);
    IDataReader OpenFile(Inode inode);

    /// <summary>Genişletilmiş öznitelikler: ad → (bayraklar, veri). Bayraklar ve akış kaydı APFS yerleşimiyle:
    /// <see cref="ApfsVolume.XattrDataEmbedded"/> gömülü veri; <see cref="ApfsVolume.XattrDataStream"/> 16 bayt (kimlik, boy; küçük sonlu).</summary>
    IEnumerable<(string Name, ushort Flags, byte[] Data)> ListXattrs(ulong id);
    byte[]? ReadXattr(ulong id, string name, int maxSize = 64 * 1024 * 1024);
    IDataReader? OpenXattrStream(ulong id, string name);
}

/// <summary>Her birimde aynı olan yol çözümü.</summary>
public static class FileVolumeExtensions
{
    /// <summary>"/" ayraçlı Mac yolunu çözer ("\" ad karakteridir); bulunamazsa NotFound.</summary>
    public static Inode Lookup(this IFileVolume volume, string path)
    {
        var current = volume.Root;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!current.IsDirectory || volume.GetDirectory(current.Id).Find(part) is not { } entry)
                throw new ApfsException(ApfsErrorCode.NotFound, path);
            current = volume.GetInode(entry, current.Id);
        }
        return current;
    }

    public static IReadOnlyList<DirEntry> ListDirectory(this IFileVolume volume, ulong dirId) => volume.GetDirectory(dirId).Entries;
}
