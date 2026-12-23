using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.Hfs;
using Apfs.Images;
using Apfs.Mount;
using Apfs.Partitions;
using Apfs.Volume;
using Apfs.Windows;
using Apfs.Windows.Images;
using Apfs.Windows.Ipc;

namespace Apfs.Cli;

/// <summary>
/// "image-host": TEK bir disk görüntüsünü kullanıcının hesabıyla salt okunur sürücülere bağlar; tepsi standart girdi/çıktıdan yönetir (<see cref="ImageRequest"/>).
/// Bütün iş tek döngüde sırayla yapılır; WinFsp'nin iş parçacıkları yalnız kuyruğa haber bırakır (sürücü kendi okumasının içinden ayrılamaz).
/// İçerik değişirse (<see cref="WatchedImage"/>) sürücüler ayrılır ve değişiklik durulunca yeniden bağlanır.
/// </summary>
internal sealed class ImageHost
{
    /// <summary>İçerik değiştikten sonra bakma aralığı; art arda iki bakış aynıysa durulmuştur.</summary>
    private static readonly TimeSpan SettleInterval = TimeSpan.FromSeconds(2);
    /// <summary>Değişen görüntü bu kadar bakışta hiç açılamazsa vazgeçilir.</summary>
    private const int MaxFailedLooks = 30;
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10), ExitLimit = TimeSpan.FromSeconds(10);

    private enum Signal { Request, Changed, Closed }

    private sealed class Row(int container, int index, string name)
    {
        public int Container { get; } = container;
        public int Index { get; } = index;
        public string Name { get; set; } = name;
        public string State { get; set; } = VolumeStatus.Failed;
        public string? Hint { get; set; }
        public string? Message { get; set; }
        public string? Format { get; init; }
        public ApfsContainer? Source { get; init; }
        public ulong Oid { get; init; }
        public ApfsMount? Mount { get; set; }
    }

    /// <summary>Açılmış, henüz bağlanmamış içerik.</summary>
    private sealed class Content : IDisposable
    {
        public required WatchedImage Image { get; init; }
        public List<(int Index, ApfsContainer? Container, ApfsException? Error)> Containers { get; } = [];
        public List<(int Index, HfsVolume? Volume, ApfsException? Error)> Hfs { get; } = [];
        /// <summary>İçeriğin sürümü: her kapsayıcının kayıt numarası, her HFS+ biriminin başlığı.</summary>
        public string Version { get; set; } = "";

        public void Dispose()
        {
            foreach (var (_, v, _) in Hfs) v?.Dispose();
            foreach (var (_, c, _) in Containers) c?.Dispose();
            Image.Dispose();
        }
    }

    private readonly TextWriter _output;
    private readonly BlockingCollection<(Signal Signal, ImageRequest? Request)> _queue = [];
    private readonly Dictionary<Guid, VolumeKey> _keys = [];
    /// <summary>Birimin son bağlandığı harf: içerik değişip yeniden bağlanınca önce o denenir.</summary>
    private readonly Dictionary<(int Container, int Index), char> _letters = [];
    private readonly Lock _warnings = new();
    private readonly Dictionary<string, long> _warned = [];
    private List<Row> _rows = [];
    private Content? _content;
    private string _path = "", _title = "";
    private string? _password;
    private IDisposable? _busy;

    // Değişen içeriğin durulmasını beklerken
    private bool _settling;
    private string? _lastVersion;
    private int _failedLooks;

    private ImageHost(TextWriter output) => _output = output;

    public static int Run()
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var host = new ImageHost(output);
        var reader = new Thread(host.ReadRequests) { IsBackground = true };
        reader.Start();
        try { return host.Loop(); }
        finally { host.Close(); }
    }

    private void ReadRequests()
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            while (input.ReadLine() is { } line)
                if (JsonSerializer.Deserialize<ImageRequest>(line, PipeProtocol.Json) is { } request) _queue.Add((Signal.Request, request));
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        // Tepsi çıktı ya da öldürüldü: süren iş (yanıt vermeyen ağ diskinden okuma) ayrılmayı engellerse süreç yine de biter, sürücüyü Windows kaldırır
        _queue.Add((Signal.Closed, null));
        Thread.Sleep(ExitLimit);
        Environment.Exit(0);
    }

    private int Loop()
    {
        while (true)
        {
            if (!_queue.TryTake(out var item, _settling ? SettleInterval : Timeout.InfiniteTimeSpan))
            {
                if (!Settle()) return 1;
                continue;
            }
            switch (item.Signal)
            {
                case Signal.Closed: return 0;
                case Signal.Changed:
                    if (_settling || _content is not { Image.IsChanged: true }) break;
                    Close();
                    (_settling, _lastVersion, _failedLooks) = (true, null, 0);
                    ServiceLog.Write(WinText.T("Image.LogChanged", _path));
                    Reply(new ImageReply(ImageReply.Changed));
                    break;
                default:
                    if (!Handle(item.Request!)) return 0;
                    break;
            }
        }
    }

    /// <returns>Süreç sürüyor.</returns>
    private bool Handle(ImageRequest r)
    {
        switch (r.Op)
        {
            case ImageRequest.Open:
                if (r.Lang is { } lang) CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(lang);
                if (r.Culture is { } culture) CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                if (r.Channel is { } channel) PipeProtocol.PipeName = channel;
                _busy ??= BusyMarker.Hold();
                _path = r.Path ?? "";
                _title = Path.GetFileName(Path.TrimEndingDirectorySeparator(_path));
                return OpenFirst(r.Seq);
            case ImageRequest.ImagePassword:
                _password = r.Password;
                return OpenFirst(r.Seq);
            case ImageRequest.Unlock: Unlock(r); return true;
            case ImageRequest.Busy: Reply(new ImageReply(ImageReply.Busy, r.Seq, Ok: BusyDrives().Count == 0)); return true;
            case ImageRequest.Recheck: Reply(Recheck(r.Seq)); return true;
            case ImageRequest.Eject: return !Eject(r);
            default: return true;
        }
    }

    // ---------------- Açma ----------------

    /// <summary>İlk açılış. Parola gerekiyorsa sorar, açılamıyorsa nedenini söyleyip süreci bitirir.</summary>
    private bool OpenFirst(int seq)
    {
        try
        {
            if (OpenContent() is not { } content)
            {
                Failed(seq, WinText.U("Image.KeepsChanging"), ApfsErrorCode.IoError);
                return false;
            }
            if (content.Containers.Count + content.Hfs.Count == 0)
            {
                content.Dispose();
                Reply(new ImageReply(ImageReply.Error, seq, Message: WinText.U("Image.NoVolume"), Code: nameof(ApfsErrorCode.NotApfs), Ok: false));
                return false;
            }
            MountAll(content);
            Reply(new ImageReply(ImageReply.Mounted, seq, Statuses()));
            return true;
        }
        catch (ApfsException e) when (e.Code is ApfsErrorCode.Encrypted or ApfsErrorCode.WrongPassword)
        {
            Reply(new ImageReply(ImageReply.Password, seq, Message: e.Code == ApfsErrorCode.WrongPassword ? e.Message : null));
            return true;
        }
        catch (ApfsException e)
        {
            Failed(seq, Text(e), e.Code, e.Message);
            return false;
        }
    }

    private void Failed(int seq, string message, ApfsErrorCode code, string? log = null)
    {
        ServiceLog.Write(WinText.T("Image.LogFailed", _path, log ?? message));
        Reply(new ImageReply(ImageReply.Error, seq, Message: message, Code: code.ToString(), Ok: false));
    }

    /// <summary>
    /// Hatanın kullanıcıya söylenen hâli. Bozuk yapının metinleri diskler için yazılmıştır ("diskiniz hasarlı olabilir, Mac'te İlk Yardım"); görüntüde bozuk olan
    /// çoğunlukla yarım inmiş ya da eksik kopyalanmış dosyadır, disk değil.
    /// </summary>
    private static string Text(ApfsException e) => e.Code is ApfsErrorCode.Corrupt or ApfsErrorCode.ChecksumMismatch or ApfsErrorCode.NoValidCheckpoint
        ? WinText.U("Image.Damaged") + (string.IsNullOrEmpty(e.Detail) ? "" : $" ({e.Detail})")
        : e.Message;

    /// <summary>Görüntüyü ve bölümlerini açar; açılırken değişen içerik yeniden açılır. On denemede de değişiyorsa null.</summary>
    private Content? OpenContent()
    {
        for (int attempt = 0; ; attempt++)
        {
            var content = new Content { Image = new WatchedImage(DiskImage.OpenSource(_path, _password is { } password ? () => password : null)) };
            try
            {
                var survey = PartitionLocator.Survey(content.Image);
                var version = new StringBuilder();
                for (int i = 0; i < survey.Apfs.Count; i++)
                {
                    try
                    {
                        var c = SourceOpener.OpenContainer(content.Image, i, ownsDevice: false);
                        content.Containers.Add((i, c, null));
                        version.Append(CultureInfo.InvariantCulture, $"{c.Superblock.Uuid}:{c.Xid};");
                    }
                    catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError) { content.Containers.Add((i, null, e)); }
                }
                foreach (var p in survey.Hfs)
                {
                    int i = survey.Apfs.Count + content.Hfs.Count;
                    version.Append(PartitionLocator.HfsFingerprint(content.Image, p));
                    try { content.Hfs.Add((i, SourceOpener.OpenHfs(content.Image, p, ownsDevice: false), null)); }
                    // Süre aşımı da yalnız bu bölümün sorunudur: öbürleri açılır, dosyanın kendisi okunabiliyor
                    catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError || e.DetailKey == "Hfs.OpenTimeout") { content.Hfs.Add((i, null, e)); }
                }
                content.Version = version.ToString();
                if (content.Image.Watch(survey, content.Containers.Where(x => x.Container is not null).Select(x => (survey.Apfs[x.Index], x.Container!))))
                {
                    content.Image.Changed += () => _queue.Add((Signal.Changed, null));
                    return content;
                }
            }
            catch
            {
                content.Dispose();
                throw;
            }
            content.Dispose();
            if (attempt == 9) return null;
            Thread.Sleep(200);
        }
    }

    /// <summary>
    /// Değişen içerik durulduysa yeniden bağlar. Durulma: art arda iki bakışta aynı sürüm (Mac yedek alırken saniyede birkaç kayıt yazar; her birinde
    /// yeniden bağlanan sürücü kullanılamazdı).
    /// </summary>
    /// <returns>Süreç sürüyor.</returns>
    private bool Settle()
    {
        ApfsException? error = null;
        try
        {
            if (OpenContent() is { } content)
            {
                if (content.Version != _lastVersion)
                {
                    (_lastVersion, _failedLooks) = (content.Version, 0);
                    content.Dispose();
                    return true;
                }
                MountAll(content);
                _settling = false;
                Reply(new ImageReply(ImageReply.Mounted, Volumes: Statuses()));
                return true;
            }
        }
        catch (ApfsException e)
        {
            Close();
            error = e;
        }
        _lastVersion = null;
        if (++_failedLooks < MaxFailedLooks) return true;
        Failed(0, error is null ? WinText.U("Image.KeepsChanging") : Text(error), error?.Code ?? ApfsErrorCode.IoError, error?.Message);
        return false;
    }

    // ---------------- Bağlama ----------------

    private void MountAll(Content content)
    {
        _content = content;
        var rows = _rows = [];
        foreach (var (i, c, error) in content.Containers)
        {
            if (c is null)
            {
                rows.Add(new Row(i, 0, _title) { Message = Text(error!) });
                continue;
            }
            var seen = new HashSet<ulong>();
            foreach (var r in c.OpenVolumes(keys: _keys.Values))
            {
                ulong oid = c.Superblock.FsOids[r.Index];
                if (!seen.Add(oid)) // aynı birimi yineleyen bozuk liste (hizmetteki gibi bir kez bağlanır)
                {
                    r.Volume?.Dispose();
                    continue;
                }
                var row = new Row(i, r.Index, r.Volume?.Name ?? WinText.U("Volume.DefaultName", r.Index)) { Source = c, Oid = oid };
                rows.Add(row);
                if (r.Volume is { } v) MountRow(row, v);
                else if (r.Role is { } role && !ApfsVolume.IsUserVisibleRole(role)) row.State = VolumeStatus.Hidden;
                else if (r.Error!.Code == ApfsErrorCode.Encrypted) MarkLocked(row);
                else row.Message = Text(r.Error);
            }
        }
        foreach (var (i, v, error) in content.Hfs)
        {
            var row = new Row(i, 0, v?.Name ?? _title) { Format = VolumeStatus.HfsPlus, Message = error is null ? null : Text(error) };
            rows.Add(row);
            if (v is not null) MountRow(row, v);
        }
    }

    private void MountRow(Row row, IFileVolume v)
    {
        row.Name = v.Name;
        if (v is ApfsVolume { IsUserVisible: false })
        {
            row.State = VolumeStatus.Hidden;
            v.Dispose();
            return;
        }
        var image = _content!.Image;
        var letters = DriveLetterAllocator.ImageOrder;
        if (_letters.TryGetValue((row.Container, row.Index), out char last)) letters = [last, .. letters.Where(c => c != last)];
        try
        {
            row.Mount = ApfsMount.Mount(v, null, onError: message => FileError(image, row, message), onLog: message => ServiceLog.Write($"{_path}: {message}"),
                new MountOptions(UserOnly(), ZoneMark.Read(_path), image.MayChange, letters));
            row.State = VolumeStatus.Mounted;
            row.Message = null;
            _letters[(row.Container, row.Index)] = row.Mount.MountPoint[0];
            ServiceLog.Write(WinText.T("Svc.Mounted", _path, row.Name, row.Mount.MountPoint));
        }
        catch (ApfsException e)
        {
            v.Dispose();
            row.State = VolumeStatus.Failed;
            row.Message = Text(e);
            ServiceLog.Write(WinText.T("Image.LogFailed", _path, e.Message));
        }
    }

    /// <summary>Yalnız görüntüyü açan kullanıcı okur; SYSTEM ve Yöneticiler de (virüs koruması, yedekleme). Sahibi Yöneticiler, yazma izni yok.</summary>
    private static string UserOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"O:BAG:BAD:P(A;;0x1200A9;;;{identity.User!.Value})(A;;0x1200A9;;;SY)(A;;0x1200A9;;;BA)";
    }

    private static void MarkLocked(Row row)
    {
        Guid? uuid = null;
        try
        {
            ApfsVolume.Open(row.Source!, row.Oid, info =>
            {
                (row.Name, row.Hint, uuid) = (info.Name, info.Hint, info.Uuid);
                return null;
            }).Dispose();
        }
        catch (ApfsException) { }
        try { uuid ??= row.Source!.VolumeUuid(row.Oid); } catch (ApfsException) { }
        bool chip = uuid is { } u && VolumeKeys.IsHardwareEncrypted(row.Source!, u);
        row.State = chip ? VolumeStatus.HardwareEncrypted : VolumeStatus.NeedsPassword;
        row.Message = chip ? WinText.U("Volume.HardwareEncrypted") : null;
    }

    private void Unlock(ImageRequest r)
    {
        var row = _rows.FirstOrDefault(x => x.Container == r.Container && x.Index == r.Volume && x.State == VolumeStatus.NeedsPassword);
        if (row is null)
        {
            Reply(new ImageReply(ImageReply.Unlocked, r.Seq, Statuses(), WinText.U("Unlock.NotWaiting"), Ok: false));
            return;
        }
        try
        {
            var uuid = row.Source!.VolumeUuid(row.Oid);
            var key = VolumeKey.Unlock(row.Source, uuid, r.Password ?? "");
            if (_keys.Remove(uuid, out var old)) old.Dispose();
            _keys[uuid] = key; // içerik değişip yeniden açılınca parola yeniden sorulmasın
            MountRow(row, ApfsVolume.Open(row.Source, row.Oid, key));
            bool ok = row.State != VolumeStatus.Failed;
            Reply(new ImageReply(ImageReply.Unlocked, r.Seq, Statuses(), row.Message, Ok: ok));
        }
        catch (ApfsException e)
        {
            Reply(new ImageReply(ImageReply.Unlocked, r.Seq, Statuses(), Text(e), e.Code.ToString(), Ok: false));
        }
    }

    private List<VolumeStatus> Statuses() => [.. _rows.Select(r => new VolumeStatus(r.Index, PipeProtocol.ClampVolumeName(r.Name), r.State, r.Mount?.MountPoint,
        PipeProtocol.ClampHint(r.Hint), PipeProtocol.ClampVolumeMessage(r.Message), Container: r.Container, Format: r.Format,
        Snapshots: r.Mount?.FileSystem.SnapshotCount ?? 0, SnapshotFolder: r.Mount?.FileSystem.SnapshotFolderName))];

    // ---------------- Okuma hataları ----------------

    /// <summary>
    /// Dosya okunamadı (WinFsp'nin iş parçacığında). İçerik değiştiği için okunamayan dosya sorun değildir, sürücü zaten yenilenecek. Aynı birimin
    /// uyarısı 10 dakikada bir gösterilir; hepsi günlükte.
    /// </summary>
    private void FileError(WatchedImage image, Row row, string message)
    {
        bool reachable = true;
        try { if (image.Check()) return; }
        catch (ApfsException) { reachable = false; }
        ServiceLog.Write($"{_path} \"{row.Name}\": {message}");
        lock (_warnings)
        {
            long now = Environment.TickCount64;
            string key = reachable ? $"{row.Container}#{row.Index}" : "";
            if (_warned.TryGetValue(key, out long last) && now - last < WarningInterval.TotalMilliseconds) return;
            _warned[key] = now;
        }
        Reply(new ImageReply(ImageReply.Warning, Message: reachable ? message : WinText.U("Image.Unreachable", _title)));
    }

    /// <summary>
    /// Kullanıcı aynı yolu yeniden açtı. Dosyanın silinmiş olması sorun değildir (indirip açtıktan sonra silmek olağan), sürücü okudukça geçerlidir. Yoldaki dosya
    /// başka bir nedenle açılamıyorsa (yenisi daha kopyalanıyor) neden söylenir: eski içerik yenisiymiş gibi gösterilmesin.
    /// </summary>
    private ImageReply Recheck(int seq)
    {
        if (_content?.Image is not { } image) return new(ImageReply.Rechecked, seq); // durulmasını bekliyor: zaten yeniden açılacak
        try { return new(ImageReply.Rechecked, seq, Ok: image.IsCurrent()); }
        catch (ApfsException e)
        {
            try { image.Check(); }
            catch (ApfsException) { return new(ImageReply.Rechecked, seq, Message: WinText.U("Image.Unreachable", _title), Ok: false); }
            return e.Code == ApfsErrorCode.NotFound ? new(ImageReply.Rechecked, seq) : new(ImageReply.Rechecked, seq, Message: e.Message, Ok: false);
        }
    }

    // ---------------- Çıkarma ----------------

    private List<string> BusyDrives() => [.. _rows.Where(r => r.Mount?.FileSystem.IsBusy == true).Select(r => $"{r.Mount!.MountPoint} \"{r.Name}\"")];

    /// <returns>Çıkarıldı (süreç bitebilir).</returns>
    private bool Eject(ImageRequest r)
    {
        if (!r.Force)
        {
            var busy = BusyDrives();
            if (busy.Count == 0)
            {
                // Karar ile ayırma arasında başlayan kopya yarıda kalmasın: yeni açılışlar reddedilir, geçmekte olanlar beklenir, yeniden bakılır
                var mounts = _rows.Select(x => x.Mount?.FileSystem).OfType<ApfsFileSystem>().ToList();
                foreach (var fs in mounts) fs.RefuseOpens = true;
                SpinWait.SpinUntil(() => mounts.All(fs => fs.OpeningCount == 0), TimeSpan.FromSeconds(2));
                busy = BusyDrives();
                if (busy.Count > 0) foreach (var fs in mounts) fs.RefuseOpens = false;
            }
            if (busy.Count > 0)
            {
                Reply(new ImageReply(ImageReply.Busy, r.Seq, Message: WinText.U("Image.Busy", _title, string.Join(", ", busy)), Ok: false));
                return false;
            }
        }
        Close();
        _busy?.Dispose(); // yanıttan önce: ardından gelen güncelleme isteğinde hizmet bu süreci hâlâ "süren iş" saymasın
        Reply(new ImageReply(ImageReply.Ejected, r.Seq));
        return true;
    }

    /// <summary>Sürücüleri ayırır, görüntü dosyasını bırakır.</summary>
    private void Close()
    {
        foreach (var row in _rows)
        {
            try { row.Mount?.Dispose(); }
            catch (Exception e) { ServiceLog.Write(WinText.T("Svc.UnmountError", _path, e.Message)); }
        }
        _rows = [];
        _content?.Dispose();
        _content = null;
    }

    private void Reply(ImageReply reply)
    {
        lock (_output)
        {
            try { _output.WriteLine(JsonSerializer.Serialize(reply, PipeProtocol.Json)); }
            catch (IOException) { } // tepsi gitti: girdi de kapanır, döngü biter
        }
    }
}
