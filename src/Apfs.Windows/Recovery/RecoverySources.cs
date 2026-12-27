using System.Runtime.InteropServices;
using Apfs.Recovery;
using Apfs.Volume;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows.Recovery;

/// <summary>Kurtarılacak dosya ya da klasör.</summary>
/// <param name="Name">Windows'ta geçerli ad.</param>
/// <param name="Stored">Kopyasının kaplayacağı yer; <paramref name="StoredSparse"/>: hedef delikli dosya tutabiliyorsa.</param>
/// <param name="Id">Aynı dosyanın birden çok adını (sert bağ) tanımak için; bilinmiyorsa 0.</param>
/// <param name="Shared">Başka adı olabilir (kesini <see cref="IRecoveryFile.Shared"/>).</param>
public sealed record RecoveryItem(string Name, bool IsFolder, bool IsOldFolder, long Size, ulong Id, bool Shared, DateTime Created, DateTime Modified, DateTime Accessed, bool Hidden, object Handle, long Stored = 0, long StoredSparse = 0);

/// <summary>Açılmış dosya. <see cref="Read"/> okuyamadığı yerde <see cref="ApfsException"/> verir.</summary>
public interface IRecoveryFile : IDisposable
{
    long Length { get; }
    /// <summary>Aynı dosyanın başka adları da var (sert bağ).</summary>
    bool Shared => true;
    /// <summary>Baştan bilinen eksikler, sıralı.</summary>
    IReadOnlyList<(ulong Start, ulong End)> Missing { get; }
    /// <summary>Gerçek delikler, sıralı (sıfır; kopyalanması gerekmez).</summary>
    IReadOnlyList<(ulong Start, ulong End)> Holes { get; }
    /// <summary>
    /// Mac'e özgü ikinci parçanın (kaynak çatalı) boyu; yoksa 0, var olup okunamıyorsa <see cref="RecoveredVolume.UnknownFork"/>.
    /// </summary>
    ulong ForkSize => 0;
    void Read(long offset, Span<byte> buffer);
}

/// <summary>Kopyalamanın kaynağı: kurtarılan birimin kendisi ya da onun sürücüsü.</summary>
public interface IRecoveryItems
{
    /// <summary>Klasörün içi; null: kök. Okunamayan tek girdi listeyi düşürmez, <paramref name="unreadable"/>'a adıyla verilir.</summary>
    IEnumerable<RecoveryItem> List(RecoveryItem? folder, Action<string, string> unreadable);
    IRecoveryFile Open(RecoveryItem file);
    /// <summary>Boş dosyanın Mac'e özgü parçası, hedefte "._ad" olacak biçimde (<see cref="RecoveredVolume.OpenAppleDouble"/>); verilemiyorsa null.</summary>
    IRecoveryFile? OpenFork(RecoveryItem file) => null;
    /// <summary>Listesinin bir bölümü kayıp klasörler.</summary>
    IReadOnlyList<string> IncompleteFolders { get; }
    /// <summary>Hiçbir listede görünmeyen dosyalar olabilir.</summary>
    bool RecordsLost { get; }
}

/// <summary>Kaynak doğrudan kurtarılan birim (komut satırı).</summary>
public sealed class VolumeItems(RecoveredVolume volume) : IRecoveryItems
{
    public IReadOnlyList<string> IncompleteFolders => volume.IncompleteFolders;
    public bool RecordsLost => volume.RecordsLost;

    public IEnumerable<RecoveryItem> List(RecoveryItem? folder, Action<string, string> unreadable)
    {
        DirectoryIndex directory;
        try { directory = volume.GetDirectory(folder is null ? Inode.RootDirId : (ulong)folder.Handle); }
        catch (ApfsException e)
        {
            unreadable(".", e.Message);
            yield break;
        }
        foreach (var entry in directory.Entries)
        {
            string name = WindowsNameMap.Display(directory, entry);
            RecoveryItem? item = null;
            try
            {
                var inode = volume.GetInode(entry.FileId);
                if (!inode.IsDirectory && !inode.IsRegularFile && !inode.IsSymlink) continue; // aygıt, soket: içeriği yok
                long size = inode.IsDirectory ? 0 : inode.IsSymlink ? 1 : (long)volume.GetFileSize(inode);
                // Boş dosyanın yanına yazılacak Mac parçası da yer ister (pencerede sürücü bunu söyleyemez)
                long part = size == 0 && volume.GetForkSize(inode) is > 0 and < RecoveredVolume.UnknownFork and var fork ? (long)fork + RecoveredVolume.AppleDoubleHeader : 0;
                item = new RecoveryItem(name, inode.IsDirectory, entry.FileId == RecoveredVolume.OldRootId, size,
                    inode.Id, inode.IsRegularFile && inode.ChildrenOrLinks > 1, Inode.ToDateTime(inode.CreateTimeNs), Inode.ToDateTime(inode.ModTimeNs), Inode.ToDateTime(inode.AccessTimeNs),
                    inode.IsHidden || name.StartsWith('.'), entry.FileId,
                    part + (inode.IsRegularFile ? (long)volume.GetStoredSize(inode, holes: false) : size), part + (inode.IsRegularFile ? (long)volume.GetStoredSize(inode, holes: true) : size));
            }
            catch (ApfsException e) { unreadable(name, e.Message); }
            if (item is not null) yield return item;
        }
    }

    public IRecoveryFile Open(RecoveryItem file)
    {
        var inode = volume.GetInode((ulong)file.Handle);
        if (inode.IsSymlink)
            // Sürücüdeki gibi: bağın hedefi küçük bir metin dosyasıdır
            return new VolumeFile(new TextReader(volume.ReadSymlinkTarget((ulong)file.Handle) 
                ?? throw new ApfsException(ApfsErrorCode.Corrupt, WinText.T("Recovery.LinkTarget", file.Name))));
        return new VolumeFile(volume.OpenFile(inode), volume.GetForkSize(inode));
    }

    public IRecoveryFile? OpenFork(RecoveryItem file) => volume.OpenAppleDouble(volume.GetInode((ulong)file.Handle)) is { } part ? new VolumeFile(part) : null;

    private sealed class TextReader(string text) : IDataReader
    {
        private readonly byte[] _data = System.Text.Encoding.UTF8.GetBytes(text);
        public ulong Length => (ulong)_data.Length;
        public int Read(ulong offset, Span<byte> buffer)
        {
            int n = (int)Math.Min((ulong)buffer.Length, Length - Math.Min(Length, offset));
            _data.AsSpan((int)Math.Min(Length, offset), n).CopyTo(buffer);
            return n;
        }
    }

    private sealed class VolumeFile(IDataReader reader, ulong fork = 0) : IRecoveryFile
    {
        public ulong ForkSize => fork;
        public long Length => (long)Math.Min(reader.Length, ApfsVolume.MaxFileSize);
        public IReadOnlyList<(ulong Start, ulong End)> Missing => reader is IPartialReader p ? p.Missing : [];
        public IReadOnlyList<(ulong Start, ulong End)> Holes => reader is IPartialReader p ? p.Holes : [];
        public void Read(long offset, Span<byte> buffer)
        {
            using var _ = TolerantDevice.Bulk();
            for (int done = 0; done < buffer.Length;)
            {
                int n = reader.Read((ulong)(offset + done), buffer[done..]);
                if (n <= 0) throw new ApfsException(ApfsErrorCode.Corrupt, WinText.T("Recovery.ShortRead"));
                done += n;
            }
        }
        public void Dispose() { }
    }
}

/// <summary>
/// Kaynak, hizmetin bağladığı kurtarma sürücüsü (tepsi). Eskilik "Eski kayıtlar" klasörünün kimliğinden, aynı dosyanın öbür adları dosya kimliğinden,
/// bilinen eksikler ve delikler dosyanın <see cref="RecoveredVolume.NotesStream"/> akışından, gerisi okuma hatasından bilinir.
/// </summary>
/// <param name="lostSince">Sürücü bağlandıktan sonra okunamaz olan klasör kaydı var mı; kopyalayan sonda bir kez sorar.</param>
public sealed class DriveItems(string root, IReadOnlyList<string> incompleteFolders, bool recordsLost = false, Func<bool>? lostSince = null) : IRecoveryItems
{
    public IReadOnlyList<string> IncompleteFolders => incompleteFolders;
    public bool RecordsLost => recordsLost || lostSince?.Invoke() == true;
    /// <summary>Kökteki eski kayıtlar klasörünün kimliği (testler sıradan bir klasörü kaynak yapabilsin).</summary>
    internal ulong OldFolderId { get; init; } = RecoveredVolume.OldRootId;

    private const int ErrorOperationAborted = 995, ErrorDeviceNotConnected = 1167;

    // Kurtarma sürücüsü kalktı ya da aygıt gitti (55, 433, 995, 1167; yol, birim, sürücü yok: 3, 21, 1006): her dosyada aynı hatayı toplamak yerine durulur
    private static bool IsGone(int error) => error is 55 or 433 or ErrorOperationAborted or ErrorDeviceNotConnected or 1006 or 3 or 21;

    /// <summary>
    /// 1.9.9: kalkmış WinFsp sürücüsünün hatası 995'tir ve .NET onu <see cref="OperationCanceledException"/> yapar. Buradaki okumalar jeton almaz, kullanıcının
    /// "Durdur"u bu yoldan gelmez: iptal sayılsa rapor, sürücü gittiği hâlde kullanıcı durdurmuş gibi yazardı.
    /// </summary>
    private static ApfsException Failed(Exception e) => Failed(e is OperationCanceledException ? ErrorOperationAborted : e.HResult & 0xFFFF);

    private static ApfsException Failed(int error)
    {
        // 995'in kendi metni ("uygulama isteğiyle iptal edildi") kullanıcıya bir şey anlatmaz
        string text = new System.ComponentModel.Win32Exception(error == ErrorOperationAborted ? ErrorDeviceNotConnected : error).Message;
        if (IsGone(error)) throw new RecoveryStoppedException(text);
        return new ApfsException(ApfsErrorCode.IoError, text) { NativeError = error };
    }

    public IEnumerable<RecoveryItem> List(RecoveryItem? folder, Action<string, string> unreadable)
    {
        List<RecoveryItem> items = [];
        string path = folder is null ? RecoveryPath.Long(root) : (string)folder.Handle;
        try { ReadFolder(path, folder is null, items); }
        catch (ApfsException e) { unreadable(".", e.Message); }
        return items;
    }

    /// <summary>Klasörün girdileri kimlikleriyle (FILE_ID_BOTH_DIR_INFO; .NET'in listesi kimlik vermez).</summary>
    private void ReadFolder(string path, bool isRoot, List<RecoveryItem> items)
    {
        using var h = Open(path, FileListDirectory, FlagBackupSemantics);
        var buffer = new byte[64 << 10];
        while (GetFileInformationByHandleEx(h, FileIdBothDirectoryInfo, buffer, buffer.Length))
        {
            for (int at = 0; ;)
            {
                var e = buffer.AsSpan(at);
                string name = new(MemoryMarshal.Cast<byte, char>(e.Slice(104, BitConverter.ToInt32(e[60..]))));
                if (name is not ("." or ".."))
                {
                    var attributes = (FileAttributes)BitConverter.ToUInt32(e[56..]);
                    bool isFolder = (attributes & FileAttributes.Directory) != 0;
                    long size = BitConverter.ToInt64(e[40..]);
                    ulong id = BitConverter.ToUInt64(e[96..]);
                    // Bağ sayısı listede yok: kimliği olan her dosyanın öbür adı olabilir, kesini açılınca bilinir
                    items.Add(new RecoveryItem(name, isFolder, isRoot && isFolder && id == OldFolderId, size, id, !isFolder && id != 0,
                        Time(e[8..]), Time(e[24..]), Time(e[16..]), (attributes & FileAttributes.Hidden) != 0, path.TrimEnd('\\') + "\\" + name,
                        StoredOf(size, BitConverter.ToInt64(e[48..]), DriveBytes), Math.Min(size, BitConverter.ToInt64(e[48..]))));
                }
                int next = BitConverter.ToInt32(e);
                if (next == 0) break;
                at += next;
            }
        }
        int error = Marshal.GetLastPInvokeError();
        // Boş kökte "." ve ".." da yoktur: Windows "bitti" yerine "bulunamadı" der (klasörün kendisi açılmıştı)
        if (error is not (ErrorNoMoreFiles or ErrorFileNotFound)) throw Failed(error);

        static DateTime Time(ReadOnlySpan<byte> b)
        {
            long t = BitConverter.ToInt64(b);
            return t is > 0 and < 2650467744000000000 ? DateTime.FromFileTimeUtc(t) : DateTime.UnixEpoch; // en çok 9999 yılı
        }
    }

    /// <summary>
    /// Kopyasının kaplayacağı yer. Sürücünün kendisinden büyük olup hiç yer kaplamayan dosyanın boyu inanılmazdır
    /// (<see cref="RecoveredVolume.GetStoredSize"/>): bütün kurtarmayı "yer yok" diye durdurmasın.
    /// </summary>
    internal static long StoredOf(long size, long allocated, long driveBytes) => allocated == 0 && size > driveBytes ? 0 : size;

    private long? _driveBytes;
    private long DriveBytes => _driveBytes ??= GetDiskFreeSpaceExW(RecoveryPath.Long(root).TrimEnd('\\') + "\\", out _, out ulong total, out _) ? (long)Math.Min(total, long.MaxValue) : long.MaxValue;

    public IRecoveryFile Open(RecoveryItem file)
    {
        string path = (string)file.Handle;
        var handle = Open(path, GenericRead, 0);
        try
        {
            // Sembolik bağda ve sıradan bir sürücüde akış yok (2). Başka hata: hizmet dosyanın içeriğini açamıyor; boyu 0 görünse de boş değildir
            RecoveredVolume.Notes? notes = null;
            using var stream = OpenStream(file, RecoveredVolume.NotesStream);
            if (stream is not null)
            {
                var data = new byte[RandomAccess.GetLength(stream)];
                if (RandomAccess.Read(stream, data, 0) == data.Length) notes = RecoveredVolume.Notes.Parse(data);
            }
            return new DriveFile(handle, notes ?? new RecoveredVolume.Notes(false, [], []));
        }
        catch (Exception e) when (e is ApfsException or RecoveryStoppedException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            handle.Dispose();
            if (e is ApfsException or RecoveryStoppedException) throw;
            throw Failed(e);
        }
    }

    /// <summary>Bilinen eksikleri ayrıca sorulmaz: okununca hata verir.</summary>
    public IRecoveryFile? OpenFork(RecoveryItem file) => OpenStream(file, RecoveredVolume.ForkStream) is { } stream ? new DriveFile(stream, new RecoveredVolume.Notes(false, [], [])) : null;

    /// <summary>Dosyanın listelenmeyen akışı; akış yoksa null. Uzun adlı dosyanınki kökten, kimliğiyle açılır.</summary>
    private SafeFileHandle? OpenStream(RecoveryItem file, string stream)
    {
        var h = CreateFileW((string)file.Handle + ":" + stream, GenericRead, 7, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        int error = h.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (error == ErrorInvalidName && file.Id != 0)
        {
            h.Dispose();
            h = CreateFileW(RecoveryPath.Long(root).TrimEnd('\\') + "\\:" + RecoveredVolume.StreamById(stream, file.Id), GenericRead, 7, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            error = h.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        }
        if (error == 0) return h;
        h.Dispose();
        return error == ErrorFileNotFound ? null : throw Failed(error);
    }

    private static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var h = CreateFileW(path, access, 7, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!h.IsInvalid) return h;
        int error = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw Failed(error);
    }

    private sealed class DriveFile(SafeFileHandle handle, RecoveredVolume.Notes notes) : IRecoveryFile
    {
        public long Length { get; } = RandomAccess.GetLength(handle);
        public bool Shared => notes.Shared;
        public ulong ForkSize => notes.ForkSize;
        public IReadOnlyList<(ulong Start, ulong End)> Missing => notes.Missing;
        public IReadOnlyList<(ulong Start, ulong End)> Holes => notes.Holes;
        public void Read(long offset, Span<byte> buffer)
        {
            try
            {
                for (int done = 0; done < buffer.Length;)
                {
                    int n = RandomAccess.Read(handle, buffer[done..], offset + done);
                    if (n <= 0) throw new ApfsException(ApfsErrorCode.Corrupt, WinText.T("Recovery.ShortRead"));
                    done += n;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { throw Failed(e); }
        }
        public void Dispose() => handle.Dispose();
    }

    private const uint GenericRead = 0x80000000, FileListDirectory = 1, FlagBackupSemantics = 0x02000000, OpenExisting = 3;
    private const int FileIdBothDirectoryInfo = 10, ErrorFileNotFound = 2, ErrorNoMoreFiles = 18, ErrorInvalidName = 123;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, byte[] buffer, int size);
}

/// <summary>Uzun yollar: hedefte 260 karakterden uzun Mac yolları da yazılabilsin.</summary>
internal static class RecoveryPath
{
    public static string Long(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>Kullanıcıya gösterilecek biçim.</summary>
    public static string Shown(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
}
