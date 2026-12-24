using System.Diagnostics;
using Apfs.Windows.Images;
using Apfs.Windows.Ipc;

namespace Apfs.Windows.Tray;

/// <summary>Açık disk görüntüsünün listede görünen hâli: hizmetin diskleriyle aynı biçimde, ama <see cref="AppController.Status"/>'a girmez.</summary>
public sealed record ImageStatus(DiskStatus Disk, bool Opening, bool Refreshing);

/// <summary>
/// Disk görüntüleri (1.9.8): her biri kullanıcının hesabında ayrı bir süreç (<see cref="IImageHost"/>); hizmet onları bilmez, hizmet kapalıyken de açılırlar.
/// "Güvenle çıkar", "Kilidi aç" gibi düğmeler disklerle aynı yöntemlere gelir, görüntüyse buraya yönlenir.
/// </summary>
public sealed partial class AppController
{
    private enum ImagePhase { Opening, Open, Refreshing }

    private sealed class OpenImage(string id, string path, IImageHost host)
    {
        public string Id { get; } = id;
        public string Path { get; } = path;
        public string Title { get; } = System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;
        public IImageHost Host { get; } = host;
        public List<VolumeStatus> Volumes { get; set; } = [];
        public ImagePhase Phase { get; set; }
        /// <summary>Son sorulduğunda bir dosyası kullanımdaydı.</summary>
        public bool Busy { get; set; }
        public bool AskingBusy { get; set; }
        /// <summary>Listeden çıktı; geç gelen yanıtlar yok sayılır.</summary>
        public bool Gone { get; set; }
        /// <summary>Süreç kendiliğinden bitti (kullanıcı kapatmadı).</summary>
        public bool Died { get; set; }
        public Dictionary<int, TaskCompletionSource<ImageReply?>> Waiting { get; } = [];
        public DiskStatus Disk => new(Id, Path, Title, Volumes);
    }

    /// <summary>Süreçten çıkarma yanıtı en çok bu kadar beklenir; gelmezse (ağ diski yanıt vermiyor) süreç kapatılır.</summary>
    internal static readonly TimeSpan ImageReplyLimit = TimeSpan.FromSeconds(30);

    /// <summary>Aynı yol yeniden açılınca sürecin yanıtı en çok bu kadar beklenir; gelmezse takılmış sayılır, çıkarma yoluna girilir.</summary>
    internal static readonly TimeSpan ImageRecheckLimit = TimeSpan.FromSeconds(10);

    private readonly SynchronizationContext _sync;
    private readonly List<OpenImage> _images = [];
    private readonly List<string> _closedForUpdate = [];
    private int _imageIds, _imageRequests;

    /// <summary>Açık görüntüler, açılış sırasıyla.</summary>
    public IReadOnlyList<ImageStatus> Images => [.. _images.Select(i => new ImageStatus(i.Disk, i.Phase == ImagePhase.Opening, i.Phase == ImagePhase.Refreshing))];

    /// <summary>Tepsi yeniden başlarken yeniden açılacak görüntüler.</summary>
    public IReadOnlyList<string> ImagePaths => [.. _images.Select(i => i.Path)];

    /// <summary>Listede görünen bütün bağlı birimler: hizmetin diskleri ve görüntüler.</summary>
    public IEnumerable<VolumeStatus> ShownVolumes => (ServiceDown ? [] : MountedVolumes).Concat(ImageVolumes);

    private IEnumerable<VolumeStatus> ImageVolumes => _images.SelectMany(i => i.Volumes).Where(v => v.State == VolumeStatus.Mounted);

    private OpenImage? ImageOf(string diskId) => _images.FirstOrDefault(i => i.Id == diskId);

    /// <summary>Paketin içindeki bir dosya seçildiyse (dosya penceresi klasör seçtirmez) paketin kendisi.</summary>
    public static string NormalizeImagePath(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // .backupbundle: macOS Catalina ve sonrasının ağ yedeği. Yalnız ada bakılır: arayüzün iş parçacığı, yol ağda olabilir
        return Path.GetDirectoryName(path) is { } folder
            && (folder.EndsWith(".sparsebundle", StringComparison.OrdinalIgnoreCase) || folder.EndsWith(".backupbundle", StringComparison.OrdinalIgnoreCase))
            && Path.GetFileName(path).ToLowerInvariant() is "info.plist" or "info.bckup" or "token" or "bands" ? Path.GetDirectoryName(path)! : path;
    }

    // ---------------- Açma ----------------

    /// <summary>
    /// Görüntüyü açar: süreç, gerekiyorsa parola, bağlanınca Gezgin'de ilk sürücü. Zaten açıksa ve yoldaki dosya hâlâ oysa yalnız
    /// sürücüsü gösterilir; dosya yenilendiyse ya da eski tutamak öldüyse eski sürücü kapanır, dosya yeniden açılır. Açılamazsa nedeni kutuda.
    /// </summary>
    /// <param name="reveal">Kullanıcı istedi: sürücü Gezgin'de açılsın (tepsi yeniden başlarken hayır).</param>
    public async Task OpenImageAsync(string path, object? owner, bool reveal = true)
    {
        try { path = NormalizeImagePath(path); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            await ImageFailedAsync(owner, path, e.Message);
            return;
        }
        while (_images.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            if (!reveal) return;
            if (open.Phase == ImagePhase.Open)
            {
                var now = await AskImageAsync(open, new(ImageRequest.Recheck, 0), ImageRecheckLimit);
                if (open.Gone) continue; // bu arada kapandı ya da süreci öldü
                if (now is not { Ok: true })
                {
                    if (now?.Message is { } why)
                    {
                        await ImageFailedAsync(owner, path, why, now.Code);
                        return;
                    }
                    if (!await EjectImageAsync(open, owner)) return;
                    continue;
                }
            }
            Reveal(open);
            return;
        }
        IImageHost host;
        try { host = _services.StartImageHost(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            _services.Log(WinText.T("Tray.StartFailed", "apfs.exe", e.Message));
            await ImageFailedAsync(owner, path, e.Message);
            return;
        }
        var image = new OpenImage("image:" + ++_imageIds, path, host);
        _images.Add(image);
        host.Received += reply => _sync.Post(_ => OnImageReply(image, reply), null);
        host.Start();
        RaiseIfChanged();

        var r = await AskImageAsync(image, new(ImageRequest.Open, 0, path, Lang: PipeProtocol.ClientLanguage, Culture: PipeProtocol.ClientCulture, Channel: PipeProtocol.PipeName));
        while (r is { Type: ImageReply.Password })
        {
            string? error = r.Message;
            var answer = await ModalAsync(() => _ui.AskPasswordAsync(new PasswordRequest(image.Title, null, error, null, false)));
            if (answer is null || image is { Gone: true, Died: false })
            {
                RemoveImage(image);
                return;
            }
            r = await AskImageAsync(image, new(ImageRequest.ImagePassword, 0, Password: answer.Password));
        }
        if (r is null && !image.Died) return; // açılırken kullanıcı kapattı
        string? failure = r switch
        {
            null => WinText.U("Image.HostGone", image.Title),
            { Type: ImageReply.Mounted, Volumes: { } volumes } => volumes.Any(v => v.State is VolumeStatus.Mounted or VolumeStatus.NeedsPassword)
                ? null
                : volumes.Select(v => v.Message).FirstOrDefault(m => m is not null) ?? WinText.U("Card.NoVolumes"),
            _ => r.Message ?? WinText.U("Error.Unknown"),
        };
        if (failure is not null)
        {
            RemoveImage(image);
            // Yalnız gizli ya da çipli şifreli birimi olan görüntü sorun değildir
            string? code = r is null ? HostGoneCode : r.Code ?? (r.Volumes?.Any(v => v.State == VolumeStatus.Failed) == true ? "ImageVolumeFailed" : null);
            await ImageFailedAsync(owner, path, failure, code);
            return;
        }
        image.Phase = ImagePhase.Open;
        image.Volumes = r!.Volumes!;
        RaiseIfChanged();
        bool shown = reveal && Reveal(image);
        foreach (var v in image.Volumes.Where(v => v.State == VolumeStatus.NeedsPassword).ToList())
            if (await UnlockImageAsync(image, v) && reveal && !shown) shown = Reveal(image);
    }

    /// <summary>Rapor kodu: görüntünün süreci kendiliğinden bitti (1.9.9).</summary>
    private const string HostGoneCode = "ImageHostGone";

    /// <param name="code">Rapor kodu (1.9.9); null: raporlanacak bir sorun değil.</param>
    private async Task ImageFailedAsync(object? owner, string path, string message, string? code = null)
    {
        string heading = WinText.U("Image.OpenFailed", Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
        if (Problems is { } desk && await desk.OfferImageAsync(owner, heading, message, code)) return;
        await InformAsync(owner, heading, message, InformIcon.Warning);
    }

    /// <summary>Görüntünün ilk sürücüsünü Gezgin'de açar.</summary>
    private bool Reveal(OpenImage image)
    {
        if (image.Volumes.FirstOrDefault(v => v.State == VolumeStatus.Mounted)?.MountPoint is not { } drive) return false;
        _services.Reveal(drive);
        return true;
    }

    /// <summary>Görüntünün içindeki şifreli birim: parola penceresi, tutana ya da vazgeçilene dek. Parola saklanmaz.</summary>
    private async Task<bool> UnlockImageAsync(OpenImage image, VolumeStatus v)
    {
        string key = AskKey(image.Disk, v);
        if (!_unlocking.Add(key)) return false;
        try
        {
            string? error = null;
            while (true)
            {
                var answer = await ModalAsync(() => _ui.AskPasswordAsync(new PasswordRequest(v.Name, v.Hint, error, null, false)));
                if (answer is null || image.Gone) return false;
                var r = await AskImageAsync(image, new(ImageRequest.Unlock, 0, Password: answer.Password, Container: v.Container, Volume: v.Index));
                if (r is null) return false;
                if (r.Volumes is { } volumes && image.Phase == ImagePhase.Open) image.Volumes = volumes;
                RaiseIfChanged();
                if (r.Ok) return true;
                if (!image.Volumes.Any(x => x.Container == v.Container && x.Index == v.Index && x.State == VolumeStatus.NeedsPassword)) return false;
                error = r.Message;
            }
        }
        finally { _unlocking.Remove(key); }
    }

    // ---------------- Süreçle konuşma ----------------

    /// <summary>İsteği gönderir, yanıtını bekler; süreç bittiyse ya da <paramref name="limit"/> dolduysa null.</summary>
    private async Task<ImageReply?> AskImageAsync(OpenImage image, ImageRequest request, TimeSpan? limit = null)
    {
        if (image.Gone) return null;
        int seq = ++_imageRequests;
        var answer = new TaskCompletionSource<ImageReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
        image.Waiting[seq] = answer;
        image.Host.Send(request with { Seq = seq });
        if (limit is { } l && await Task.WhenAny(answer.Task, Task.Delay(l, _time)) != answer.Task)
        {
            image.Waiting.Remove(seq);
            return null;
        }
        return await answer.Task;
    }

    private void OnImageReply(OpenImage image, ImageReply? reply)
    {
        if (image.Gone) return;
        if (reply is null)
        {
            bool opening = image.Phase == ImagePhase.Opening, ejecting = _ejecting.Contains(image.Id);
            image.Died = true;
            RemoveImage(image); // bekleyenler null alır; açılış ve çıkarma kendi sonucunu söyler
            if (opening || ejecting) return;
            Notify(WinText.U("Image.HostGone", image.Title), NoticeLevel.Warning, requested: false);
            Problems?.ImageProblem(HostGoneCode, WinText.U("Image.HostGone", image.Title), null);
            return;
        }
        if (reply.Seq != 0)
        {
            if (image.Waiting.Remove(reply.Seq, out var waiting)) waiting.TrySetResult(reply);
            return;
        }
        switch (reply.Type)
        {
            case ImageReply.Changed:
                image.Phase = ImagePhase.Refreshing;
                image.Volumes = [];
                break;
            case ImageReply.Mounted:
                image.Phase = ImagePhase.Open;
                image.Volumes = reply.Volumes ?? [];
                Notify(WinText.U("Image.Reopened", image.Title), NoticeLevel.Info, requested: false);
                break;
            case ImageReply.Warning:
                Notify(reply.Message ?? WinText.U("Error.Unknown"), NoticeLevel.Warning, requested: false);
                break;
            case ImageReply.Error:
                RemoveImage(image);
                Notify(WinText.U("Image.OpenFailed", image.Title) + "\n" + reply.Message, NoticeLevel.Warning, requested: false);
                if (reply.Code is { } code) Problems?.ImageProblem(code, WinText.U("Image.OpenFailed", image.Title), reply.Message);
                return;
        }
        RaiseIfChanged();
    }

    /// <summary>Listeden çıkarır ve sürecin girdisini kapatır: süreç sürücülerini kendisi ayırıp çıkar.</summary>
    private void RemoveImage(OpenImage image)
    {
        if (image.Gone) return;
        image.Gone = true;
        _images.Remove(image);
        image.Host.Dispose();
        foreach (var waiting in image.Waiting.Values.ToList()) waiting.TrySetResult(null);
        image.Waiting.Clear();
        RaiseIfChanged();
    }

    /// <summary>Kullanımda olan görüntü var mı, her yoklamada sorulur: yeniden başlama (<see cref="Idle"/>) sürmekte olan kopyayı kesmesin.</summary>
    private void PollImages()
    {
        foreach (var image in _images.Where(i => i.Phase == ImagePhase.Open && !i.AskingBusy).ToList()) Ask(image);

        async void Ask(OpenImage image)
        {
            image.AskingBusy = true;
            try { if (await AskImageAsync(image, new(ImageRequest.Busy, 0), ImageReplyLimit) is { } r) image.Busy = !r.Ok; }
            finally { image.AskingBusy = false; }
        }
    }

    // ---------------- Çıkarma ----------------

    /// <summary>Tepsi kapanmadan önce bir görüntünün "kullanımda mısın" yanıtı en çok bu kadar beklenir; gelmezse meşgul sayılmaz.</summary>
    private static readonly TimeSpan ImageExitLimit = TimeSpan.FromSeconds(2);

    /// <summary>Tepsi menüsünden Çıkış: kullanımdaki görüntü için "Çıkar"ın sorusu sorulur (süren kopya yarıda kalırdı); öbürleri tepsiyle birlikte sormadan kapanır.</summary>
    /// <returns>Çıkılabilir; kullanıcı vazgeçtiyse false.</returns>
    public async Task<bool> MayCloseImagesAsync()
    {
        foreach (var image in _images.Where(i => i.Phase == ImagePhase.Open).ToList())
            if (await AskImageAsync(image, new(ImageRequest.Busy, 0), ImageExitLimit) is { Ok: false } && !await EjectImageAsync(image, null)) return false;
        return true;
    }

    /// <summary>Görüntüyü kapatır; içindeki bir dosya kullanımdaysa sorar. İçindeki bir görüntü de açıksa önce o kapanır.</summary>
    private async Task<bool> EjectImageAsync(OpenImage image, object? owner)
    {
        if (!_ejecting.Add(image.Id)) return false;
        RaiseIfChanged();
        try
        {
            if (!await CloseImagesOnAsync(image.Volumes, owner)) return false;
            if (image.Phase != ImagePhase.Opening) // açılırken: süreç kapatılır, açılış sessizce biter
            {
                var r = await AskImageAsync(image, new(ImageRequest.Eject, 0), ImageReplyLimit);
                if (r is { Type: ImageReply.Busy })
                {
                    if (!await ConfirmAsync(owner, WinText.U("Eject.BusyHeading"), r.Message ?? "", WinText.U("Action.EjectAnyway"), ConfirmTone.Alert)) return false;
                    await AskImageAsync(image, new(ImageRequest.Eject, 0, Force: true), ImageReplyLimit);
                }
            }
            RemoveImage(image);
            return true;
        }
        finally
        {
            _ejecting.Remove(image.Id);
            RaiseIfChanged();
        }
    }

    /// <summary>
    /// Dosyası bu birimlerin sürücülerinde duran görüntüleri kapatır (Mac diskindeki DMG): disk çıkarılınca ya da yeniden bağlanınca görüntünün sürücüsü
    /// sessizce kopardı; hizmet boşta duran açık dosyayı "kullanımda" saymaz.
    /// </summary>
    /// <returns>Hepsi kapandı; kullanıcı vazgeçtiyse false.</returns>
    private async Task<bool> CloseImagesOnAsync(IEnumerable<VolumeStatus> volumes, object? owner)
    {
        var letters = volumes.Select(v => v.MountPoint is { } m ? DriveMapping.Letter(m) : null).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var image in _images.Where(i => i.Path.Length > 1 && letters.Contains(i.Path[..2])).ToList())
            if (!await EjectImageAsync(image, owner)) return false;
        return true;
    }

    /// <summary>Hizmet son okumadan sonra diski bu kadar süre "kullanımda" sayar (<c>ApfsFileSystem.IsBusy</c>, 3 sn).</summary>
    internal static readonly TimeSpan DiskQuietDelay = TimeSpan.FromSeconds(3.5);

    /// <summary>Diskteki görüntü az önce kapatıldıysa "kullanımda" yanıtı onun son okumasından kalmış olabilir: kullanıcıya sormadan önce bir kez daha denenir.</summary>
    private async Task<UnlockResponse?> AfterImagesAsync(int imagesBefore, Func<Task<UnlockResponse?>> request)
    {
        var r = await request();
        if (r is not { Busy: true } || _images.Count == imagesBefore) return r;
        await Task.Delay(DiskQuietDelay, _time);
        return await request();
    }

    /// <summary>Kapatılan görüntü süreçlerinin çıkması en çok bu kadar beklenir (takılan süreci tepsi 15 sn sonra kendisi bitirir).</summary>
    private static readonly TimeSpan ImageExitWait = TimeSpan.FromSeconds(17);

    /// <summary>Güncellemeden önce bütün görüntüleri kapatır (kurulum süreçlerini zaten sonlandırırdı); kurulum olmazsa <see cref="RestoreDisksAsync"/> geri açar.</summary>
    internal async Task<bool> CloseImagesForUpdateAsync(object? owner)
    {
        _closedForUpdate.Clear();
        var hosts = new HashSet<IImageHost>();
        while (_images.Count > 0)
        {
            hosts.UnionWith(_images.Select(i => i.Host)); // iç içe görüntü öbürüyle birlikte kapanır
            string path = _images[0].Path;
            if (!await EjectImageAsync(_images[0], owner)) return false;
            _closedForUpdate.Add(path);
        }
        // "Süren iş" işaretini (BusyMarker) süreç çıkana dek tutar: hâlâ açılan ya da yanıt vermeyen görüntü yalnız girdisi kapatılarak
        // bırakılır, hemen sorulsa kendi görüntümüz başkasının işi sanılırdı (1.9.9)
        var watch = Stopwatch.StartNew();
        await Task.Run(() =>
        {
            foreach (var host in hosts)
                if (ImageExitWait - watch.Elapsed is { Ticks: > 0 } left) host.WaitForExit(left);
        });
        return true;
    }

    /// <summary>Güncelleme olmadı: çıkarılan diskler "Yeniden tara"yla, kapatılan görüntüler yeniden açılarak geri gelir.</summary>
    internal async Task RestoreDisksAsync()
    {
        await RescanAsync();
        var paths = _closedForUpdate.ToList();
        _closedForUpdate.Clear();
        foreach (string path in paths) await OpenImageAsync(path, null, reveal: false);
    }

    /// <summary>Tepsi kapanıyor: süreçlerin girdisi kapatılır, sürücüler kalkar.</summary>
    private void CloseImageHosts()
    {
        foreach (var image in _images) image.Host.Dispose();
    }

    /// <summary>Kapatılan süreçlerin çıkmasını bekler (yeniden başlayan tepsi aynı görüntüleri aynı harflerle açabilsin).</summary>
    public void WaitForImageHosts(TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        foreach (var image in _images)
            if (limit - watch.Elapsed is { Ticks: > 0 } left) image.Host.WaitForExit(left);
    }
}
