using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Apfs.Recovery;
using Apfs.Util;
using Apfs.Volume;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace Apfs.Mount;

/// <summary>
/// APFS ya da HFS+ birimini (<see cref="IFileVolume"/>) WinFsp üzerinden Windows'a salt okunur bir sürücü olarak sunar.
/// Değiştiren her işlem STATUS_MEDIA_WRITE_PROTECTED ile reddedilir; birim ayrıca çekirdek seviyesinde
/// salt okunur (ReadOnlyVolume) olarak işaretlenir.
/// </summary>
public sealed class ApfsFileSystem : FileSystemBase
{
    // NTSTATUS değerleri
    internal const int StatusSuccess = 0;
    internal const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    internal const int StatusObjectPathNotFound = unchecked((int)0xC000003A);
    internal const int StatusMediaWriteProtected = unchecked((int)0xC00000A2);
    internal const int StatusFileCorruptError = unchecked((int)0xC0000102);
    internal const int StatusNotSupported = unchecked((int)0xC00000BB);
    internal const int StatusEndOfFile = unchecked((int)0xC0000011);
    internal const int StatusDeviceNotConnected = unchecked((int)0xC000009D);
    internal const int StatusAccessDenied = unchecked((int)0xC0000022);
    internal const int StatusUnexpectedIoError = unchecked((int)0xC00000E9);
    internal const int StatusNotADirectory = unchecked((int)0xC0000103);
    internal const int StatusDataError = unchecked((int)0xC000003E); // ERROR_CRC

    private const uint FileAttributeReadOnly = 0x1;
    private const uint FileAttributeHidden = 0x2;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeArchive = 0x20;
    private const uint FileAttributeNormal = 0x80;

    /// <summary>Herkese yalnızca okuma ve çalıştırma izni; sahibi Yöneticiler. Yazma izni hiç kimseye verilmez.</summary>
    private const string SecurityDescriptorSddl = "O:BAG:BAD:P(A;;0x1200A9;;;WD)";

    private readonly IFileVolume _volume;
    private readonly SnapshotFolder.View _live;
    private readonly SnapshotFolder? _snapshots; // 1.9.8: anlık görüntü yoksa null, sürücü önceki sürümlerdeki gibi
    private readonly long _totalBytes;
    private readonly long _freeBytes;
    private readonly byte[] _securityDescriptor;

    /// <summary>Kullanıcıya gösterilecek Türkçe hata mesajları (örneğin bozuk bir dosya okunduğunda).</summary>
    public event Action<string>? Error;

    /// <summary>
    /// Yalnız günlüğe giden bilgi (bildirim değil): bir klasörde Windows'ta aynı ada düşen Mac adları ek alarak gösteriliyor (
    /// sürücü başına bir kez).
    /// </summary>
    public event Action<string>? Log;

    private int _namesLogged; // ek alan adlar günlüğe bir kez

    private readonly byte[]? _zone; // görüntünün internet işareti (MountOptions.ZoneIdentifier)
    private readonly bool _mayChange;

    /// <summary>
    /// Bozuk diskten kurtarma sürücüsü (1.9.8); sıradan sürücüde null. Farkları: okunamayan yer "veri hatası"dır, yalnız disk gidince "aygıt bağlı değil";
    /// ölü bölge atlanır (<see cref="TolerantDevice.Bulk"/>); kaydı okunamayan dosya listede kalır ki kopyalayan onu saysın; önbellek kapalıdır.
    /// </summary>
    private readonly RecoveredVolume? _recovered;

    /// <summary>Kurtarma sürücüsü: disk gitti ya da kurtarma durduruldu, okumalar artık hep hata verir.</summary>
    public event Action? DeviceGone;

    public ApfsFileSystem(IFileVolume volume, long totalBytes, long freeBytes, MountOptions? options = null)
    {
        _zone = options?.ZoneIdentifier;
        _recovered = volume as RecoveredVolume;
        _mayChange = options?.MayChange == true || _recovered is not null;
        _volume = volume;
        _live = new SnapshotFolder.View(volume, 0);
        _snapshots = SnapshotFolder.Create(volume);
        _totalBytes = totalBytes;
        _freeBytes = Math.Max(0, freeBytes);
        var sd = new RawSecurityDescriptor(options?.SecuritySddl ?? SecurityDescriptorSddl);
        _securityDescriptor = new byte[sd.BinaryLength];
        sd.GetBinaryForm(_securityDescriptor, 0);
    }

    /// <summary>Gösterilen anlık görüntü sayısı (1.9.8).</summary>
    public int SnapshotCount => _snapshots?.Entries.Count ?? 0;

    /// <summary>Anlık görüntülerin kökteki klasörünün adı; anlık görüntü yoksa null. Yedek diski dışında listede görünmez, yoluyla açılır.</summary>
    public string? SnapshotFolderName => _snapshots?.Name;

    /// <summary>Çağrı istatistikleri (varsayılan kapalı).</summary>
    public CallStats Stats { get; } = new();

    private int _openFiles;
    private long _lastReadTicks = long.MinValue / 2;

    /// <summary>Şu anda açık dosya tanıtıcısı sayısı (klasörler sayılmaz; Gezgin pencereleri klasör tanıtıcısı tutar).</summary>
    public int OpenFileCount => Volatile.Read(ref _openFiles);

    private readonly HandleActivity _activity = new();

    /// <summary>Okumayan açık dosyanın boşta sayıldığı süre (ms); bkz. <see cref="HandleActivity"/>.</summary>
    public int HandleIdleMs { get; set; } = HandleActivity.DefaultIdleMs;

    /// <summary>
    /// Etkin açık dosya sayısı: kopyalama (sıralı okuma) tanıtıcıları ve yakın zamanda açılmış ya da dosyası okunmuş olanlar.
    /// Uzun süredir boşta duran açık dosya (duraklatılmış oynatıcı) sayılmaz (1.9.3).
    /// </summary>
    public int ActiveFileCount => _activity.ActiveCount(HandleIdleMs);

    /// <summary>
    /// Birim kullanımda mı: etkin bir açık dosya var (<see cref="ActiveFileCount"/>) veya son 3 saniyede okuma yapıldı
    /// (kopyalamada dosyalar arası kısa boşluklar için). "Güvenle çıkar" bunu sorar; doluysa kullanıcıya kopyalamanın yarıda
    /// kalacağı söylenir.
    /// </summary>
    public bool IsBusy => ActiveFileCount > 0 || Environment.TickCount64 - Interlocked.Read(ref _lastReadTicks) < 3000;

    private long _lastOpenTicks = long.MinValue / 2;

    /// <summary>Son okumanın ya da dosya açılışının anı (<see cref="Environment.TickCount64"/>); Güvenle çıkar'ın ikinci bakışı için.</summary>
    public long LastIoTicks => Math.Max(Interlocked.Read(ref _lastReadTicks), Interlocked.Read(ref _lastOpenTicks));

    private int _refuseOpens, _opening;

    /// <summary>
    /// Ayırma kararı verildi (1.8.2): yeni açılışlar "aygıt bağlı değil" ile reddedilir. Karar ile ayırma arasında başlayan
    /// kopyalama yarıda kesilmesin, hiç başlamasın. Çıkarma vazgeçilirse geri alınır. Yazma tam bariyerlidir: ardından okunan
    /// <see cref="OpeningCount"/> sıfırsa bundan sonraki her açılış reddi görür.
    /// </summary>
    public bool RefuseOpens
    {
        get => Volatile.Read(ref _refuseOpens) != 0;
        set => Interlocked.Exchange(ref _refuseOpens, value ? 1 : 0);
    }

    /// <summary>
    /// Şu anda süren açılış sayısı (red denetiminden ÖNCE artar, açılış bitince azalır). Güvenle çıkar reddi açtıktan sonra bunun
    /// sıfırlanmasını bekler: denetimi geçmiş ama açık dosya sayacına henüz eklenmemiş açılış kaçmasın.
    /// </summary>
    public int OpeningCount => Volatile.Read(ref _opening);

    /// <summary>ReadOnlyVolume bayrağının çekirdeğe iletilip iletilmediği.</summary>
    public bool KernelReadOnlyFlagSet { get; private set; }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        // İçerik hiç değişmez: çekirdek dosya, klasör ve birim bilgisini güvenle önbellekte tutabilir.
        // FileInfoTimeout "sonsuz" (0xFFFFFFFF) olduğunda WinFsp Windows önbellek yöneticisini açar (src/sys/create.c:
        // FO_CACHE_SUPPORTED): tekrar okumalar diske gitmez, önden okuma devreye girer. Disk salt okunur, içerik değişmez; güvenli.
        host.FileInfoTimeout = uint.MaxValue;
        host.DirInfoTimeout = 60_000;
        host.VolumeInfoTimeout = 60_000;
        host.SecurityTimeout = 60_000;
        // İçeriği açıkken değişebilen görüntü ve kurtarma: önbellek "disk hiç değişmez" varsayımına dayanıyor, yazılabilir sürücüdeki gibi kapalı
        if (_mayChange) host.FileInfoTimeout = host.DirInfoTimeout = host.VolumeInfoTimeout = 1000;
        host.CaseSensitiveSearch = !_volume.IsCaseInsensitive;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.NamedStreams = true; // 1.9.4: Mac'in xattr'ları ek veri akışı olarak okunur (WindowsStreams.IsShownReadOnly)
        // Her tanıtıcı kapanışında Cleanup gelsin: açık dosya sayacı (IsBusy) buna dayanır. Salt okunur birimde "yalnızca
        // değişince" seçeneği Cleanup'ı hiç göndermez.
        host.PostCleanupWhenModifiedOnly = false;
        host.PassQueryDirectoryPattern = false;
        host.FileSystemName = _volume.FormatName;
        host.VolumeCreationTime = (ulong)ToFileTime(_volume.LastModTimeNs);
        host.VolumeSerialNumber = BitConverter.ToUInt32(_volume.Uuid.ToByteArray(), 0);
        KernelReadOnlyFlagSet = TrySetReadOnlyVolume(host);
        return StatusSuccess;
    }

    /// <summary>
    /// winfsp.net, VolumeParams.ReadOnlyVolume bayrağını dışarıya açmıyor. Bayrak iç alana yansıma ile eklenir.
    /// Başarısız olursa yine de güvenlidir: değiştiren tüm çağrılar bu sınıfta reddedilir ve erişim listesi yazma izni vermez.
    /// </summary>
    internal static bool TrySetReadOnlyVolume(FileSystemHost host)
    {
        try
        {
            var vpField = typeof(FileSystemHost).GetField("_VolumeParams", BindingFlags.Instance | BindingFlags.NonPublic);
            if (vpField is null) return false;
            object vp = vpField.GetValue(host)!;
            var vpType = vp.GetType();
            var flagsField = vpType.GetField("Flags", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var roField = vpType.GetField("ReadOnlyVolume", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (flagsField is null || roField is null) return false;
            uint ro = Convert.ToUInt32(roField.GetValue(null));
            uint flags = (uint)flagsField.GetValue(vp)!;
            flagsField.SetValue(vp, flags | ro);
            vpField.SetValue(host, vp);
            return ((uint)flagsField.GetValue(vpField.GetValue(host)!)! & ro) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        volumeInfo.TotalSize = (ulong)_totalBytes;
        volumeInfo.FreeSize = (ulong)_freeBytes;
        volumeInfo.SetVolumeLabel(Apfs.Util.TextClamp.Prefix(_volume.Name, 32)); // Windows etiket sınırı; vekil çifti bölünmez
        return StatusSuccess;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        long t = Stats.Start();
        try
        {
            var node = Resolve(fileName, out _);
            fileAttributes = node.Attributes;
            if (securityDescriptor is not null) securityDescriptor = _securityDescriptor;
            return StatusSuccess;
        }
        finally { Stats.Stop("GetSecurityByName", t); }
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess,
        out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        long t = Stats.Start();
        Interlocked.Increment(ref _opening);
        try
        {
            if (Volatile.Read(ref _refuseOpens) != 0)
            {
                fileNode = null!;
                fileDesc = null!;
                fileInfo = default;
                normalizedName = null!;
                return StatusDeviceNotConnected;
            }
            var node = Resolve(fileName, out var normalized);
            if (node is { Size: 0, Stream: null }) RequireContentOnDisk(node.View.Volume, node.Inode, node.Name, createOptions, grantedAccess);
            fileNode = node;
            fileDesc = new OpenHandle(node.IsDirectory);
            if (!node.IsDirectory)
            {
                Interlocked.Increment(ref _openFiles);
                _activity.Opened(fileDesc, node.IndexNumber, always: (createOptions & HandleActivity.FileSequentialOnly) != 0);
                // Dosya açılışı da etkinlik (yalnız Güvenle çıkar'ın ikinci bakışı için; IsBusy değişmez): önbellekten okunan dosyanın okuması
                // buraya hiç gelmez, açılışı gelir
                Interlocked.Exchange(ref _lastOpenTicks, Environment.TickCount64);
            }
            fileInfo = node.Info;
            normalizedName = SameLengthOrNull(normalized, fileName);
            return StatusSuccess;
        }
        finally
        {
            Interlocked.Decrement(ref _opening);
            Stats.Stop("Open", t);
        }
    }

    private const uint FileReadData = 0x1;

    /// <summary>Açan okuma hakkını kendisi mi istedi (MAXIMUM_ALLOWED sayılmaz); istek okunamazsa verilen hakka bakılır.</summary>
    private static bool WantsData(uint createOptions, uint grantedAccess) =>
        ((RequestedAccess.TryGet(createOptions, grantedAccess, out uint desired) ? RequestedAccess.MapGeneric(desired) : grantedAccess) & FileReadData) != 0;

    /// <summary>
    /// Boyu 0 görünen dosyanın açılışı (iki sürücü de): içeriği yalnız buluttaysa ya da sıkıştırma kaydı okunamıyorsa (1.9.9) Windows hiç
    /// okuma istemez, kopyası sessizce boş çıkardı → okuma için açılışı reddedilir (boyu olanın okuması zaten hata verir); özellikleri ve listesi
    /// etkilenmez.
    /// </summary>
    internal static void RequireContentOnDisk(IFileVolume volume, Inode inode, string name, uint createOptions, uint grantedAccess)
    {
        if (!(inode.IsDataless || inode.IsCompressed) || !inode.IsRegularFile || !WantsData(createOptions, grantedAccess)) return;
        try { volume.OpenFile(inode); }
        catch (ApfsException e) { throw Named(name, e); }
    }

    /// <summary>Hataya hangi dosyanın okunamadığını ekler (bildirim ve günlük için).</summary>
    private static ApfsException Named(string name, ApfsException e) => new(e.Code, $"\"{WindowsNames.ToWindows(name)}\": {e.Detail}", e);

    public override void Close(object fileNode, object fileDesc)
    {
        Release(fileDesc);
        Stats.Stop("Close", Stats.Start());
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        Release(fileDesc);
        Stats.Stop("Cleanup", Stats.Start());
    }

    /// <summary>
    /// Tanıtıcı başına bir kez sayaç azaltır: normalde Cleanup'ta, çekirdek açılışı sonradan reddedip yalnızca Close gönderirse
    /// Close'ta. Böylece sayaç sızmaz (aksi halde disk hep "kullanımda" görünürdü).
    /// </summary>
    private void Release(object fileDesc)
    {
        if (fileDesc is OpenHandle h && !h.IsDirectory && Interlocked.Exchange(ref h.Released, 1) == 0)
        {
            Interlocked.Decrement(ref _openFiles);
            _activity.Closed(h);
        }
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        long t = Stats.Start();
        fileInfo = ((Node)fileNode).Info;
        Stats.Stop("GetFileInfo", t);
        return StatusSuccess;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = _securityDescriptor;
        return StatusSuccess;
    }

    /// <summary>
    /// Ek veri akışlarının listesi (1.9.4): dosyada önce ana akış (adsız), sonra Windows'a gösterilen xattr'lar
    /// (<see cref="WindowsStreams.IsShownReadOnly"/>: ters alan adlı üçüncü taraf Mac xattr'ları salt okunurda gizli). Akışın
    /// tanıtıcısından ana dosyanınkiler.
    /// </summary>
    public override bool GetStreamEntry(object fileNode, object fileDesc, ref object context, out string streamName,
        out ulong streamSize, out ulong streamAllocationSize)
    {
        if (context is not IEnumerator<(string Name, ulong Size)> en)
        {
            var node = (Node)fileNode;
            var list = new List<(string Name, ulong Size)>();
            if (!node.Inode.IsDirectory) list.Add(("", node.Stream is null ? node.Size : MakeNode(node.View, node.Inode, node.Name).Size));
            if (!node.IsVirtual) list.AddRange(WindowsPath.Streams(node.View.Volume, node.Inode.Id, WindowsStreams.IsShownReadOnly).Where(x => !HasZone(node.Inode) || !IsZone(x.Name)));
            if (HasZone(node.Inode)) list.Add((ZoneStream, (ulong)_zone!.Length));
            en = list.GetEnumerator();
            context = en;
        }
        if (en.MoveNext())
        {
            (streamName, streamSize) = en.Current;
            streamAllocationSize = (streamSize + 4095) / 4096 * 4096;
            return true;
        }
        streamName = null!;
        streamSize = streamAllocationSize = 0;
        return false;
    }

    public override unsafe int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        long t = Stats.Start();
        var node = (Node)fileNode;
        bytesTransferred = 0;
        Interlocked.Exchange(ref _lastReadTicks, Environment.TickCount64);
        _activity.Io(node.IndexNumber);
        try
        {
            return ReadCore(node, buffer, offset, length, out bytesTransferred);
        }
        catch (ApfsException e) when (e.Code is not ApfsErrorCode.NotFound)
        {
            throw Named(node.Name, e);
        }
        finally { Stats.Stop("Read", t, bytesTransferred); }
    }

    private unsafe int ReadCore(Node node, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        bytesTransferred = 0;
        if (node.IsDirectory) return StatusNotSupported;
        if (offset >= node.Size) return StatusEndOfFile;
        var span = new Span<byte>((void*)buffer, (int)Math.Min(length, int.MaxValue));
        int n;
        if (node.InlineData is { } inline)
        {
            n = (int)Math.Min((ulong)span.Length, (ulong)inline.Length - offset);
            inline.AsSpan((int)offset, n).CopyTo(span);
        }
        else if (_recovered is not null)
        {
            using var bulk = TolerantDevice.Bulk();
            n = node.GetReader().Read(offset, span);
        }
        else
        {
            n = node.GetReader().Read(offset, span);
        }
        bytesTransferred = (uint)n;
        return StatusSuccess;
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
        ref object context, out string fileName, out FileInfo fileInfo)
    {
        long t = Stats.Start();
        try
        {
            return ReadDirectoryEntryCore((Node)fileNode, marker, ref context, out fileName, out fileInfo);
        }
        finally { Stats.Stop("ReadDirectoryEntry", t); }
    }

    private bool ReadDirectoryEntryCore(Node node, string marker, ref object context, out string fileName, out FileInfo fileInfo)
    {
        if (context is not IEnumerator<(string Name, FileInfo Info)> en)
        {
            // Liste açık tanıtıcı başına bir kez kurulur; büyük klasörlerde WinFsp ReadDirectory'yi birden çok kez çağırır.
            var entries = node.SortedChildren ??= SortChildren(node.GetChildren(this));
            en = EntriesAfter(entries, marker);
            context = en;
        }
        if (en.MoveNext())
        {
            (fileName, fileInfo) = en.Current;
            return true;
        }
        fileName = null!;
        fileInfo = default;
        return false;
    }

    public override int GetDirInfoByName(object parentNode, object fileDesc, string fileName, out string normalizedName, out FileInfo fileInfo)
    {
        var parent = (Node)parentNode;
        if (_snapshots is { } snapshots && (parent.IsSnapshotList || parent.IsLiveRoot) && VirtualChild(snapshots, parent, fileName) is { } folder)
        {
            normalizedName = SameLengthOrNull(folder.Name, fileName);
            fileInfo = folder.Info;
            return StatusSuccess;
        }
        if (parent.IsSnapshotList)
        {
            normalizedName = null!;
            fileInfo = default;
            return StatusObjectNameNotFound;
        }
        var volume = parent.View.Volume;
        var dir = volume.GetDirectory(parent.DirectoryId);
        var entry = WindowsNameMap.Find(dir, fileName, out _);
        if (entry is null)
        {
            normalizedName = null!;
            fileInfo = default;
            return StatusObjectNameNotFound;
        }
        var child = MakeNode(parent.View, volume.GetInode(entry, parent.DirectoryId), entry.Name);
        normalizedName = SameLengthOrNull(WindowsPath.Shown(dir, entry, fileName), fileName);
        fileInfo = child.Info;
        return StatusSuccess;
    }

    // ---- Değiştiren işlemler: hepsi reddedilir ----

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor,
        ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!; fileDesc = null!; fileInfo = default; normalizedName = null!;
        return StatusMediaWriteProtected;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        fileInfo = default;
        return StatusMediaWriteProtected;
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile,
        bool constrainedIo, out uint bytesTransferred, out FileInfo fileInfo)
    {
        bytesTransferred = 0; fileInfo = default;
        return StatusMediaWriteProtected;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
        ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        fileInfo = default;
        return StatusMediaWriteProtected;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        fileInfo = default;
        return StatusMediaWriteProtected;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName) => StatusMediaWriteProtected;
    public override int SetDelete(object fileNode, object fileDesc, string fileName, bool deleteFile) => StatusMediaWriteProtected;
    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists) => StatusMediaWriteProtected;
    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] securityDescriptor) => StatusMediaWriteProtected;

    public override int SetVolumeLabel(string volumeLabel, out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return StatusMediaWriteProtected;
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = fileNode is Node n ? n.Info : default;
        return StatusSuccess; // yazılacak bir şey yok
    }

    /// <summary>Okuyucudan gelen hataları NTSTATUS'a çevirir; süreç asla çökmez.</summary>
    public override int ExceptionHandler(Exception ex)
    {
        if (_recovered is not null) return RecoveryStatus(ex);
        Stats.Stop(ex is ApfsException a ? CoreText.T("Fs.StatsErrorCode", a.Code) : CoreText.T("Fs.StatsErrorType", ex.GetType().Name), Stats.Start());
        if (ex is ApfsException ae)
        {
            if (ae.Code is not ApfsErrorCode.NotFound) Error?.Invoke(ae.Message);
            return ToNtStatus(ae.Code);
        }
        Error?.Invoke(CoreText.T("Fs.UnexpectedError", ex.Message));
        return StatusUnexpectedIoError;
    }

    /// <summary>Kurtarma sürücüsünde okunamayan yer olağandır: bildirilmez, kopyalayan sayar.</summary>
    private int RecoveryStatus(Exception ex)
    {
        if (ex is ApfsException e) return e.Code is ApfsErrorCode.IoError ? StatusDataError : ToNtStatus(e.Code);
        if (ex is not (RecoveryStoppedException or OperationCanceledException or ObjectDisposedException)) Error?.Invoke(CoreText.T("Fs.UnexpectedError", ex.Message));
        else DeviceGone?.Invoke();
        return ex is RecoveryStoppedException or OperationCanceledException or ObjectDisposedException ? StatusDeviceNotConnected : StatusUnexpectedIoError;
    }

    internal static int ToNtStatus(ApfsErrorCode code) => code switch
    {
        ApfsErrorCode.NotFound => StatusObjectNameNotFound,
        ApfsErrorCode.Corrupt or ApfsErrorCode.ChecksumMismatch or ApfsErrorCode.NoValidCheckpoint => StatusFileCorruptError,
        ApfsErrorCode.Unsupported or ApfsErrorCode.Encrypted => StatusNotSupported,
        ApfsErrorCode.IoError => StatusDeviceNotConnected,
        ApfsErrorCode.AccessDenied => StatusAccessDenied,
        _ => StatusUnexpectedIoError,
    };

    // ---- Düğümler ----

    /// <summary>
    /// Windows yolunu çözer: bileşenler SFM eşlemesinden geri çevrilir ve birimin ad kurallarıyla tek tek aranır
    /// (APFS adında "\" geçebileceği için yol bir bütün olarak bölünmez). <paramref name="normalizedPath"/> diskteki gerçek adlardır.
    /// </summary>
    private Node Resolve(string fileName, out string normalizedPath)
    {
        string main = WindowsPath.SplitStream(fileName, out string? stream);
        var parts = WindowsPath.Split(main);
        var view = _live;
        string prefix = "\\";
        if (_snapshots is { } snapshots && parts.Length > 0 && snapshots.IsName(parts[0]))
        {
            var folder = parts.Length > 1 ? snapshots.Find(parts[1]) ?? throw new ApfsException(ApfsErrorCode.NotFound, fileName) : null;
            normalizedPath = folder is null ? $"\\{snapshots.Name}" : $"\\{snapshots.Name}\\{folder.Name}";
            if (parts.Length <= 2)
            {
                if (stream is not null) throw new ApfsException(ApfsErrorCode.NotFound, fileName);
                return folder is null ? ListNode(snapshots) : DateNode(folder, OpenSnapshot(snapshots, folder));
            }
            view = OpenSnapshot(snapshots, folder!);
            prefix = normalizedPath + "\\";
            parts = parts[2..];
        }
        var volume = view.Volume;
        var inode = WindowsPath.Resolve(volume, parts, out var shown, out string name, out _, view.Start);
        normalizedPath = prefix + string.Join('\\', shown);
        if (stream is null) return MakeNode(view, inode, name);
        // Ek veri akışı (1.9.4): Mac'in gösterilen xattr'ı (sembolik bağın akışı yok)
        if (inode.IsSymlink) throw new ApfsException(ApfsErrorCode.NotFound, fileName);
        if (HasZone(inode) && IsZone(stream))
        {
            normalizedPath += ":" + ZoneStream;
            return new Node(view, inode, name, _zone, (ulong)_zone!.Length, ZoneStream);
        }
        if (_recovered is not null && RecoveryNode(view, inode, name, stream) is { } hidden)
        {
            normalizedPath += ":" + stream;
            return hidden;
        }
        string xattr = WindowsPath.FindStream(volume, inode.Id, stream, WindowsStreams.IsShownReadOnly) ?? throw new ApfsException(ApfsErrorCode.NotFound, fileName);
        normalizedPath += ":" + xattr;
        // Bozuk kayıt (depolama bayrağı yok ya da kısa değer) listede yok: bulunamadı
        var found = WindowsPath.Streams(volume, inode.Id, WindowsStreams.IsShownReadOnly).Where(x => x.Name == xattr).ToList();
        if (found.Count == 0) throw new ApfsException(ApfsErrorCode.NotFound, fileName);
        ulong size = found[0].Size;
        return new Node(view, inode, name, null, size, xattr);
    }

    /// <summary>Kurtarma sürücüsünün kopyalayana ayırdığı, listelenmeyen iki akış: dosyada adıyla, kökte dosyanın kimliğiyle; değilse null.</summary>
    private Node? RecoveryNode(SnapshotFolder.View view, Inode inode, string name, string stream)
    {
        bool Asks(string which)
        {
            if (stream.Equals(which, StringComparison.OrdinalIgnoreCase)) return true;
            if (inode.Id != Inode.RootDirId || RecoveredVolume.IdOfStream(stream, which) is not { } id) return false;
            inode = _recovered!.GetInode(id);
            return true;
        }
        bool fork = Asks(RecoveredVolume.ForkStream);
        if (!fork && !Asks(RecoveredVolume.NotesStream) || !inode.IsRegularFile) return null;
        if (fork) return _recovered!.OpenAppleDouble(inode) is { } part ? new Node(view, inode, name, null, part.Length, RecoveredVolume.ForkStream) { Content = part } : null;
        var notes = _recovered!.NotesOf(inode).ToBytes();
        return new Node(view, inode, name, notes, (ulong)notes.Length, RecoveredVolume.NotesStream);
    }

    private const string ZoneStream = "Zone.Identifier";

    private static bool IsZone(string stream) => stream.Equals(ZoneStream, StringComparison.OrdinalIgnoreCase);

    /// <summary>Dosya görüntünün internet işaretini taşır mı. Dosyanın kendi işareti varsa onun yerine geçer: görüntüyü hazırlayan "güvenli" yazmış olabilir.</summary>
    private bool HasZone(Inode inode) => _zone is not null && inode.IsRegularFile;

    /// <summary>Tarihin anlık görüntüsü; açılamazsa hata hangi tarih olduğunu söyler (öbürleri etkilenmez).</summary>
    private static SnapshotFolder.View OpenSnapshot(SnapshotFolder snapshots, SnapshotFolder.Entry e)
    {
        try { return snapshots.Open(e); }
        catch (ApfsException x) { throw Named(e.Name, x); }
    }

    /// <summary>Anlık görüntülerin sanal klasörü.</summary>
    private Node ListNode(SnapshotFolder s) => new(_live, s.Inode, s.Name, null, 0) { IsSnapshotList = true };

    /// <summary>Tarih klasörü; <paramref name="view"/> yalnız içi okunacaksa (açılışta) verilir, listede anlık görüntü açılmaz.</summary>
    private static Node DateNode(SnapshotFolder.Entry e, SnapshotFolder.View? view) =>
        new(view!, SnapshotFolder.InodeOf(e), e.Name, null, 0) { IsDate = true };

    /// <summary>Canlı kökte sanal klasör, sanal klasörde tarih klasörü; ad başkaysa null.</summary>
    private Node? VirtualChild(SnapshotFolder s, Node parent, string name) =>
        !parent.IsSnapshotList ? s.IsName(name) ? ListNode(s) : null : s.Find(name) is { } e ? DateNode(e, null) : null;

    private static Node MakeNode(SnapshotFolder.View view, Inode inode, string name)
    {
        var volume = view.Volume;
        byte[]? inline = null;
        if (inode.IsSymlink)
            inline = System.Text.Encoding.UTF8.GetBytes(volume.ReadSymlinkTarget(inode.Id) ?? (volume is RecoveredVolume ? throw new ApfsException(ApfsErrorCode.Corrupt) : ""));
        ulong size = inline is not null ? (ulong)inline.Length : inode.IsDirectory ? 0 : volume.GetFileSize(inode);
        return new Node(view, inode, name, inline, size) { Stored = volume is RecoveredVolume r && inode.IsRegularFile ? r.GetStoredSize(inode, holes: true) : size };
    }

    /// <summary>"." ve ".." her zaman önce, diğerleri ordinal sırayla. Marker karşılaştırması da bu sırayı kullanır.</summary>
    private static readonly Comparer<string> DirOrder = Comparer<string>.Create((a, b) =>
    {
        int ra = a == "." ? 0 : a == ".." ? 1 : 2;
        int rb = b == "." ? 0 : b == ".." ? 1 : 2;
        return ra != rb ? ra.CompareTo(rb) : string.CompareOrdinal(a, b);
    });

    /// <summary>
    /// WinFsp, çekirdekteki adı yerinde değiştirdiği için "gerçek ad" istenen adla AYNI UZUNLUKTA olmalıdır
    /// (yalnızca harf büyüklüğü farkı). Normalizasyon (NFC/NFD) veya ß/ss gibi uzunluk değiştiren eşleşmelerde
    /// gerçek ad bildirilmez; aksi halde Windows STATUS_OBJECT_NAME_INVALID döndürür ("sözdizimi hatalı").
    /// </summary>
    internal static string SameLengthOrNull(string actual, string requested) =>
        actual.Length == requested.Length ? actual : null!;

    /// <summary>
    /// <see cref="DirOrder"/>'la sıralı listede işaretten (WinFsp'nin bildirdiği, son verilen ad) SONRAKİ girdiler. winfsp.net
    /// bağlamı her ReadDirectory çağrısında sıfırlar ve Windows klasörü birkaç düzine girdilik parçalarla ister: işaret ikili
    /// aramayla bulunur (doğrusal süzme 600.000 dosyalı klasörde O(n²) idi). Sonuç süzmeyle birebir. İki sürücü de kullanır.
    /// </summary>
    internal static IEnumerator<(string Name, FileInfo Info)> EntriesAfter(List<(string Name, FileInfo Info)> sorted, string? marker)
    {
        int lo = 0;
        if (marker is not null)
        {
            int hi = sorted.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (DirOrder.Compare(sorted[mid].Name, marker) > 0) hi = mid; else lo = mid + 1;
            }
        }
        for (int i = lo; i < sorted.Count; i++) yield return sorted[i];
    }

    private static List<(string Name, FileInfo Info)> SortChildren(IEnumerable<(string Name, FileInfo Info)> children)
    {
        var list = children.ToList();
        list.Sort((a, b) => DirOrder.Compare(a.Name, b.Name));
        return list;
    }

    /// <summary>Windows FILETIME'ında 1970-01-01 (100 ns adımları, 1601'den beri).</summary>
    internal const long UnixEpochFileTime = 116444736000000000L;

    /// <summary>
    /// APFS zaman damgası → FILETIME. APFS'te zaman 1970'ten beri İŞARETLİ 64 bit nanosaniyedir (macOS ve linux-apfs-rw böyle
    /// okur; aralık 1677-09-21 … 2262-04-11): 1970 öncesi negatiftir (önceden 1970 gösteriliyordu). Her değer geçerli bir
    /// FILETIME'a düşer.
    /// </summary>
    internal static long ToFileTime(long unixNs) => unixNs / 100 + UnixEpochFileTime;

    /// <summary>Açık tanıtıcı (WinFsp FileDesc): her Open için yeni bir nesne.</summary>
    private sealed class OpenHandle(bool isDirectory)
    {
        public bool IsDirectory { get; } = isDirectory;
        public int Released;
    }

    private sealed class Node(SnapshotFolder.View view, Inode inode, string name, byte[]? inline, ulong size, string? stream = null)
    {
        /// <summary>Düğümün okunduğu birim (canlı ya da bir anlık görüntü). Düğüm yaşadıkça birim de yaşar.</summary>
        public SnapshotFolder.View View { get; } = view;

        /// <summary>Anlık görüntülerin sanal klasörü / onun içindeki tarih klasörü (diskte yok; zamanları anlık görüntününki).</summary>
        public bool IsSnapshotList { get; init; }
        public bool IsDate { get; init; }
        public bool IsVirtual => IsSnapshotList || IsDate;
        public bool IsLiveRoot => !IsVirtual && View.Ordinal == 0 && Inode.Id == Inode.RootDirId;

        /// <summary>İçeriği okunacak klasörün kimliği (tarih klasöründe anlık görüntünün gösterdiği klasör).</summary>
        public ulong DirectoryId => IsDate ? View.Start!.Id : Inode.Id;

        /// <summary>Windows'a bildirilen dosya kimliği: iki anlık görüntüdeki aynı dosya ayrı dosyadır.</summary>
        public ulong IndexNumber => IsVirtual ? Inode.Id : SnapshotFolder.IndexNumber(Inode.Id, View.Ordinal);

        /// <summary>Ek veri akışı düğümüyse xattr adı (1.9.4), ana akışta null.</summary>
        public string? Stream { get; } = stream;

        private IDataReader? _reader;
        /// <summary>Akışın hazır içeriği (kurtarma).</summary>
        public IDataReader? Content { init => _reader = value; }

        /// <summary>Sıralı klasör içeriği (yalnızca klasörlerde, ilk ReadDirectory'de kurulur).</summary>
        public List<(string Name, FileInfo Info)>? SortedChildren { get; set; }

        public Inode Inode { get; } = inode;
        public string Name { get; } = name;
        public byte[]? InlineData { get; } = inline;
        public bool IsDirectory => Inode.IsDirectory && Stream is null; // akış klasör değildir
        /// <summary>Görünen boyut (sıkıştırılmış dosyalarda açılmış boyut).</summary>
        public ulong Size { get; } = size;
        /// <summary>Kapladığı yer; kurtarma sürücüsünde gerçek delikler ve bilinen eksikler sayılmaz (kopyalayan gereken yeri bundan hesaplar).</summary>
        public ulong Stored { get; init; } = size;

        public uint Attributes
        {
            get
            {
                uint a = (IsDirectory ? FileAttributeDirectory : 0) | Inode.WindowsAttributes; // salt okunur, sistem (1.9.4; arşiv saklanmaz)
                if (Inode.IsHidden || (Name.StartsWith('.') && Name is not "." and not "..")) a |= FileAttributeHidden;
                return a == 0 ? FileAttributeNormal : a;
            }
        }

        public FileInfo Info
        {
            get
            {
                var fi = default(FileInfo);
                fi.FileAttributes = Attributes;
                fi.FileSize = Size;
                fi.AllocationSize = (Stored + 4095) / 4096 * 4096;
                fi.CreationTime = (ulong)ToFileTime(Inode.CreateTimeNs);
                fi.LastAccessTime = (ulong)ToFileTime(Inode.AccessTimeNs);
                fi.LastWriteTime = (ulong)ToFileTime(Inode.ModTimeNs);
                fi.ChangeTime = (ulong)ToFileTime(Inode.ChangeTimeNs);
                fi.IndexNumber = IndexNumber;
                fi.HardLinks = IsDirectory ? 0 : (uint)Math.Max(1, Inode.ChildrenOrLinks);
                return fi;
            }
        }

        public IDataReader GetReader() =>
            _reader ??= Stream is null ? View.Volume.OpenFile(Inode) : View.Volume.OpenXattrStream(Inode.Id, Stream) ?? throw new ApfsException(ApfsErrorCode.NotFound, Stream);

        public IEnumerable<(string Name, FileInfo Info)> GetChildren(ApfsFileSystem fs)
        {
            if (IsSnapshotList)
            {
                yield return (".", Info);
                yield return ("..", MakeNode(View, View.Volume.Root, "..").Info);
                foreach (var e in fs._snapshots!.Entries) yield return (e.Name, DateNode(e, null).Info);
                yield break;
            }
            var volume = View.Volume;
            if (IsDate)
            {
                yield return (".", Info);
                yield return ("..", fs.ListNode(fs._snapshots!).Info);
            }
            else if (!IsLiveRoot)
            {
                yield return (".", Info);
                // Anlık görüntüde tarih klasörünün gösterdiği klasörün altındaysa üst klasör tarih klasörüdür
                bool underDate = View.Start is { } start && Inode.ParentId == start.Id;
                var parent = underDate ? null : volume.TryGetInode(Inode.ParentId);
                yield return ("..", underDate ? DateNode(fs._snapshots!.Entries[View.Ordinal - 1], View).Info
                    : parent is null ? Info : MakeNode(View, parent, "..").Info);
            }
            else if (fs._snapshots is { IsListed: true } s) yield return (s.Name, fs.ListNode(s).Info);
            var dir = volume.GetDirectory(DirectoryId);
            bool odd = false;
            foreach (var e in dir.Entries)
            {
                Node? child = null;
                try
                {
                    child = MakeNode(View, volume.GetInode(e, DirectoryId), e.Name);
                    // Kopyalanacak içeriği olmayan aygıt, soket: kurtarılmış boş dosya sanılmasın
                    if (fs._recovered is not null && child.Inode is { IsDirectory: false, IsRegularFile: false, IsSymlink: false }) continue;
                }
                catch (ApfsException) when (fs._recovered is not null) { } // aşağıda
                catch (ApfsException ex) when (ex.Code is not ApfsErrorCode.IoError)
                {
                    // Bozuk bir girdi tüm klasörü gizlemesin: atla ve bildir.
                    fs.Error?.Invoke(CoreText.T("Fs.EntryUnreadable", e.Name, ex.Message));
                    continue;
                }
                odd |= WindowsNameMap.IsMapped(dir, e);
                // Kurtarmada kaydı okunamayan dosya listede durur: açılışı hata verir, kopyalayan "okunamadı" sayar
                yield return (WindowsNameMap.Display(dir, e), child?.Info ?? new FileInfo { FileAttributes = FileAttributeNormal });
            }
            if (odd && WindowsPath.SuffixedNotice(dir, ref fs._namesLogged) is { } notice) fs.Log?.Invoke(notice);
        }
    }
}
