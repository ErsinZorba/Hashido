using System.Diagnostics;
using Apfs.Windows.Images;
using Apfs.Windows.Ipc;
using Apfs.Windows.Reporting;

namespace Apfs.Windows.Tray;

/// <summary>Hizmet kanalı: tek istek, tek yanıt. Hizmete ulaşılamıyorsa <see cref="TimeoutException"/>/<see cref="IOException"/>/iptal.</summary>
public interface ITrayChannel
{
    Task<T?> SendAsync<T>(Request request, TimeSpan timeout);
}

/// <summary>Gerçek kanal: <see cref="PipeProtocol.SendAsync{T}"/> (<see cref="PipeProtocol.PipeName"/>; dil her istekte gider).</summary>
public sealed class PipeChannel : ITrayChannel
{
    public static PipeChannel Instance { get; } = new();

    public Task<T?> SendAsync<T>(Request request, TimeSpan timeout) => PipeProtocol.SendAsync<T>(request, timeout);
}

/// <summary>
/// <see cref="AppController"/>'ın dış dünyası (winuiPlan P1): hizmet kanalı, "Bu bilgisayarda hatırla" kasası, Windows Hello,
/// günlük, sürücünün boş alanı. Program gerçeklerini kullanır (<see cref="Default"/>); testler sahtelerini verir.
/// </summary>
/// <param name="HelloVerify">Hello onayı: sahip pencerenin tutamacı ve ileti.</param>
/// <param name="ReadSpace">Sürücü harfinin toplam/boş alanı; okunamazsa null (arka plan iş parçacığında çağrılır).</param>
/// <param name="Notifications">Hangi balonlar gösterilir (Ayarlar › Bildirimler); null = kayıtlı seçim (<see cref="UserSettings.Notifications"/>).</param>
/// <param name="SessionActive">Tepsinin Windows oturumu etkin mi; null = gerçek sorgu (<see cref="SessionState.IsActive"/>).</param>
/// <param name="DriveShadowed">Harf bu oturumda başka bir aygıta (ağ, subst) bağlı mı; null = gerçek sorgu (<see cref="DriveMapping.IsShadowed"/>).</param>
/// <param name="ReadNoticeCursor">Tepsinin gördüğü son bildirim (1.9.4); null = kayıtlı değer (<see cref="UserSettings.NoticeCursor"/>).</param>
/// <param name="WriteNoticeCursor">Onu saklar; null = kayda (HKCU).</param>
/// <param name="WinFspAvailable">1.9.5: WinFsp DLL'i yüklenebilir mi (hizmete ulaşılamayınca sorulur); null = gerçek yoklama
/// (<see cref="WinFspProbe.IsAvailable"/>; geliştirme kanalında <c>APFS_DEV_WINFSP_DIR</c> kancası).</param>
/// <param name="ServiceStartable">1.9.6: hizmet kapalıyken "Hizmeti başlat" gösterilir mi; null = gerçek sorgu
/// (<see cref="CanStartService"/>).</param>
/// <param name="StartService">Hizmeti yükseltilmiş başlatır, çıkış kodunu döner; null = <see cref="ServiceControl.StartElevatedAsync"/>.</param>
/// <param name="NewImageHost">1.9.8: disk görüntüsünün süreci; null = gerçek süreç (<see cref="ImageHostProcess"/>).</param>
/// <param name="RevealDrive">1.9.8: açılan görüntünün sürücüsünü gösterir; null = Dosya Gezgini.</param>
public sealed record TrayServices(
    ITrayChannel Channel,
    CredentialStore Credentials,
    Func<Task<HelloAvailability>> HelloAvailability,
    Func<IntPtr, string, Task<HelloResult>> HelloVerify,
    Action<string> Log,
    Func<string, DriveSpace?> ReadSpace,
    Func<NotificationMode>? Notifications = null,
    Func<bool>? SessionActive = null,
    Func<string, bool>? DriveShadowed = null,
    Func<NoticeCursor?>? ReadNoticeCursor = null,
    Action<NoticeCursor>? WriteNoticeCursor = null,
    Func<bool>? WinFspAvailable = null,
    Func<bool>? ServiceStartable = null,
    Func<Task<int>>? StartService = null,
    Func<IImageHost>? NewImageHost = null,
    Action<string>? RevealDrive = null,
    Func<string, IDisposable?>? KeepAwake = null)
{
    /// <summary>Bırakılana dek bilgisayar kendiliğinden uyumaz (<see cref="AwakeLock"/>).</summary>
    public IDisposable? HoldAwake(string reason) => KeepAwake is { } hold ? hold(reason) : AwakeLock.Hold(reason);

    public IImageHost StartImageHost() => NewImageHost?.Invoke() ?? new ImageHostProcess();

    public void Reveal(string mountPoint)
    {
        if (RevealDrive is { } reveal) reveal(mountPoint);
        else AppController.OpenDrive(mountPoint, Process.Start, Log);
    }

    /// <summary>
    /// "Hizmeti başlat" gösterilir mi (yalnız hizmete ulaşılamazken): hizmet kurulu, devre dışı değil ve bir Hashido kurulumu sürmüyor
    /// (kurulum ortasında hizmet yarım dosyalarla başlamasın). Geliştirme kanalında hiç (gerçek hizmeti başlatırdı).
    /// </summary>
    public bool CanStartService() => ServiceStartable?.Invoke()
        ?? (PipeProtocol.PipeName == PipeProtocol.DefaultPipeName && ServiceControl.IsStartable(PipeProtocol.ServiceName) && !UpdatePolicy.AnySetupRunning());

    /// <summary>Hizmeti UAC ile başlatır; çıkış kodu (<see cref="ServiceControl.Cancelled"/> = UAC reddi).</summary>
    public Task<int> StartServiceAsync() => StartService?.Invoke() ?? ServiceControl.StartElevatedAsync(PipeProtocol.ServiceName);

    /// <summary>WinFsp DLL'i bu makinede yüklenebilir mi (yalnız hizmete ulaşılamadığında, durum değişince bir kez sorulur).</summary>
    public bool IsWinFspAvailable() =>
        WinFspAvailable?.Invoke() ?? WinFspProbe.IsAvailable(dev: PipeProtocol.PipeName != PipeProtocol.DefaultPipeName);

    /// <summary>Tepsinin gördüğü son bildirim (açılışta bir kez okunur).</summary>
    public NoticeCursor? LoadNoticeCursor() => ReadNoticeCursor is { } read ? read() : UserSettings.NoticeCursor;

    /// <summary>Yazılamazsa sessizce geçer: sonraki açılışta yalnız son dakikaların bildirimleri gösterilir.</summary>
    public void SaveNoticeCursor(NoticeCursor cursor)
    {
        if (WriteNoticeCursor is { } write) write(cursor);
        else UserSettings.NoticeCursor = cursor;
    }

    /// <summary>Harf bu oturumda başka bir aygıta bağlı mı (her "Aç"ta yeniden sorulur); null = <see cref="DriveMapping.IsShadowed"/>.</summary>
    public bool IsDriveShadowed(string mountPoint) => DriveShadowed?.Invoke(mountPoint) ?? DriveMapping.IsShadowed(mountPoint);

    /// <summary>Tepsinin oturumu şu an etkin mi (her kilit açma kararında yeniden sorulur); null = <see cref="SessionState.IsActive"/>.</summary>
    public bool IsSessionActive => SessionActive?.Invoke() ?? SessionState.IsActive();

    /// <summary>Şu anki bildirim seçimi (her balonda yeniden okunur: Ayarlar'da değişince hemen geçerli).</summary>
    public NotificationMode NotificationMode => Notifications?.Invoke() ?? UserSettings.Notifications;

    public static TrayServices Default { get; } = new(PipeChannel.Instance, CredentialStore.Default, DefaultHelloAvailability,
        WindowsHello.VerifyAsync, ServiceLog.Write, ReadDriveSpace);

    /// <summary>Hello kullanılabilir mi; geliştirme kanalında <c>APFS_DEV_HELLO</c> kancası (<see cref="RememberPolicy.DevHelloOverride"/>).</summary>
    private static Task<HelloAvailability> DefaultHelloAvailability() =>
        RememberPolicy.DevHelloOverride(PipeProtocol.PipeName, Environment.GetEnvironmentVariable("APFS_DEV_HELLO")) is { } dev
            ? Task.FromResult(dev)
            : WindowsHello.AvailabilityAsync();

    private static DriveSpace? ReadDriveSpace(string mountPoint)
    {
        try
        {
            if (DriveMapping.IsShadowed(mountPoint)) return null; // harf bu oturumda başka sürücüyü gösteriyor: doluluk onunki olurdu
            var d = new DriveInfo(mountPoint);
            long total = d.TotalSize;
            return total > 0 ? new DriveSpace(total, Math.Clamp(d.AvailableFreeSpace, 0, total)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }
}

/// <summary>
/// <see cref="TrayFeatures"/>'ın dış dünyası (winuiPlan P1): rapor istemcisi, güncelleme denetimi/indirme, setup'ı başlatma,
/// yönetici ve "başka setup çalışıyor" denetimleri, günlük. Program gerçeklerini kullanır (<see cref="Default"/>); testler
/// sahtelerini verir.
/// </summary>
/// <param name="NewReportClient">Rapor istemcisi (yerel kuyruk, gönderilenler günlüğü); testte null (rapor yok).</param>
/// <param name="QueryUpdate">Son Release'i sorar (kurulu sürüme göre; <see cref="UpdateChecker.QueryAsync"/>).</param>
/// <param name="UpdatesDirectory">İndirilen setup'ların klasörü.</param>
/// <param name="StartProcess">Setup'ı başlatır (yol, argümanlar); başlatılamazsa istisna.</param>
/// <param name="OpenPage">Release sayfasını varsayılan tarayıcıda açar.</param>
/// <param name="ServiceRequest">1.9.5: hizmete güncelleme isteği (<c>update-nudge</c>, <c>update-install</c>, <c>update-config</c> + Enable);
/// null = yok (testler; eski davranış).</param>
/// <param name="ReleaseKeys">1.9.5: yayın imzasının açık anahtarları (null = gömülü, <see cref="ReleaseSignature.EmbeddedKeys"/>).</param>
/// <param name="WorkInProgress">1.9.9: bu bilgisayarda birinin süren işi var (<see cref="BusyMarker.IsHeld"/>): kurulum onu öldürürdü. Tepsinin
/// kendi açık görüntüleri de sayılır → onlar kapandıktan SONRA sorulur. null = yok (testler).</param>
public sealed record UpdateServices(
    Func<ReportRecorder, SentLog, ReportClient?> NewReportClient,
    Func<Version> CurrentVersion,
    Func<Version, Task<UpdateCheckResult>> QueryUpdate,
    string UpdatesDirectory,
    Func<string, UpdateDownloader> NewDownloader,
    Func<bool> IsAdministrator,
    Func<bool> AnySetupRunning,
    Func<string, string, Process?> StartProcess,
    Action<string> Log,
    Action<Uri> OpenPage,
    Func<string, bool, Task<UnlockResponse?>>? ServiceRequest = null,
    IReadOnlyList<string>? ReleaseKeys = null,
    Func<bool>? WorkInProgress = null)
{
    public static UpdateServices Default { get; } = new(
        (local, sent) => new ReportClient(() => UserSettings.ReportsConsent, local, new ServiceReportSource(),
            new ReportUploader(ReportClient.Endpoint, sent)),
        UpdateChecker.CurrentVersion,
        async current =>
        {
            using var checker = new UpdateChecker(UpdateChecker.Api);
            return await checker.QueryAsync(current);
        },
        UpdateDownloader.DefaultDirectory,
        directory => new UpdateDownloader(directory),
        UpdatePolicy.UserIsAdministrator,
        UpdatePolicy.AnySetupRunning,
        (path, args) => Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = true }),
        ServiceLog.Write,
        page => AppController.TryStart(new ProcessStartInfo(page.ToString()) { UseShellExecute = true }, Process.Start, ServiceLog.Write),
        // update-install hizmette 30 sn'ye dek karar bekler
        (op, enable) => PipeProtocol.SendAsync<UnlockResponse>(new Request(op, Enable: enable), TimeSpan.FromSeconds(op == "update-install" ? 45 : 5)),
        WorkInProgress: BusyMarker.IsHeld);
}
