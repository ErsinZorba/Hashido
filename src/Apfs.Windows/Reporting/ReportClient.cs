using Apfs.Windows.Ipc;

namespace Apfs.Windows.Reporting;

/// <summary>
/// Tepsideki raporlama döngüsü (arka planda; arayüzü hiç bekletmez). Her turda: kullanıcının seçimini hizmete bildirir (son
/// seçen geçerli; hizmet kapalıyken kaçan bildirim sonraki turda gider), kullanıcının tek tek bildirdiği sorunları gönderir (1.9.9; izinden
/// bağımsız), onay varsa önce hizmetin, sonra tepsinin kendi kuyruğunu gönderir. Tur aralığı 15 dk; sunucuya ulaşılamazsa 1 dk'dan başlayıp 6 saate kadar ikiye katlanarak bekler.
/// </summary>
public sealed class ReportClient : IDisposable
{
    public const string DefaultEndpoint = "https://hashido-api.zorba.dev/v1/events";

    /// <summary>Gizlilik açıklaması: açık depodaki README "Privacy" bölümü.</summary>
    public const string PrivacyUrl = "https://github.com/ErsinZorba/Hashido#privacy";

    /// <summary>Sunucu adresi; <c>APFS_REPORTS_URL</c> ortam değişkeni yalnız geliştirme kanalında (<c>--pipe</c>) değiştirir.</summary>
    public static Uri Endpoint => EndpointFor(PipeProtocol.PipeName, Environment.GetEnvironmentVariable("APFS_REPORTS_URL"));

    /// <summary>Kurulu kanal adıyla her zaman <see cref="DefaultEndpoint"/> (<see cref="UpdateChecker.ApiFor"/> gibi).</summary>
    internal static Uri EndpointFor(string pipeName, string? env) =>
        pipeName != PipeProtocol.DefaultPipeName && Uri.TryCreate(env, UriKind.Absolute, out var u) ? u : new Uri(DefaultEndpoint);

    private readonly Func<bool?> _consent;
    private readonly ReportRecorder _local;
    private readonly IReportSource _service;
    private readonly ReportUploader _uploader;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public ReportClient(Func<bool?> consent, ReportRecorder local, IReportSource service, ReportUploader uploader)
    {
        _consent = consent;
        _local = local;
        _service = service;
        _uploader = uploader;
    }

    public static TimeSpan Interval { get; } = TimeSpan.FromMinutes(15);

    /// <summary>Başarısız denemeden sonra bekleme: 1, 2, 4… dk, en çok 6 sa.</summary>
    public static TimeSpan Backoff(int failures) =>
        TimeSpan.FromMinutes(Math.Min(360, Math.Pow(2, Math.Clamp(failures - 1, 0, 10))));

    /// <summary>
    /// Sonraki tura kadar bekleme. Yalnız kullanıcının bildirdiği sorun gönderilemediyse turlar <see cref="Interval"/>'den seyrekleşmez: her tur
    /// seçimi ("Hayır") hizmete de yineler.
    /// </summary>
    internal static TimeSpan WaitAfter(int failures, bool automaticFailed)
    {
        if (failures == 0) return Interval;
        var wait = Backoff(failures);
        return automaticFailed || wait < Interval ? wait : Interval;
    }

    private bool _automaticFailed;

    /// <summary>Kullanıcının bildirdiği sorun gönderilemezse en çok bu kadar bekler.</summary>
    public static readonly TimeSpan ApprovedAge = TimeSpan.FromDays(14);

    /// <summary>
    /// Bir tur. Otomatik raporların seçimi HER ŞEYDEN önce hizmete gider ("hayır" gecikmesin; yerel kuyruğu da siler). Sonra kullanıcının tek
    /// tek bildirdikleri (seçim ne olursa olsun). Otomatik kuyruklar yalnız onayla.
    /// </summary>
    public async Task<UploadOutcome> RunOnceAsync(CancellationToken ct = default)
    {
        bool? consent = _consent();
        if (consent is { } choice)
        {
            try { await PipeProtocol.SendAsync<UnlockResponse>(new Request("reports-config", Enable: choice), TimeSpan.FromSeconds(10), ct); }
            catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { }
            if (_local.Enabled != choice) _local.SetEnabled(choice);
        }
        _local.Approved.DropBefore(ReportEvents.Day(DateTime.UtcNow - ApprovedAge));
        var asked = (await _uploader.DrainAsync(new LocalReportSource(_local.Approved), ct, keepRejected: true)).Outcome;
        _automaticFailed = false;
        if (consent != true) return asked;

        var a = await _uploader.DrainAsync(_service, ct);
        _automaticFailed = a.Outcome == UploadOutcome.Failed;
        if (_automaticFailed) return UploadOutcome.Failed;
        var b = await _uploader.DrainAsync(new LocalReportSource(_local.Queue), ct);
        _automaticFailed = b.Outcome == UploadOutcome.Failed;
        UploadOutcome[] all = [asked, a.Outcome, b.Outcome];
        return all.Contains(UploadOutcome.Failed) ? UploadOutcome.Failed : all.Contains(UploadOutcome.Sent) ? UploadOutcome.Sent : UploadOutcome.Nothing;
    }

    /// <summary>Arka plan döngüsü (ilk tur <paramref name="firstDelay"/> sonra).</summary>
    public void Start(TimeSpan firstDelay) => _loop = Task.Run(() => LoopAsync(firstDelay, _cts.Token));

    /// <summary>Seçim değişti: bekleyen gecikmeyi kısa kesip hemen bir tur at.</summary>
    public void Nudge() => Interlocked.Exchange(ref _wake, new CancellationTokenSource()).Cancel();

    private CancellationTokenSource _wake = new();

    private async Task LoopAsync(TimeSpan delay, CancellationToken ct)
    {
        int failures = 0;
        var wake = Volatile.Read(ref _wake);
        while (!ct.IsCancellationRequested)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token))
            {
                try { await Task.Delay(delay, linked.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // Nudge
                catch (OperationCanceledException) { return; }
            }
            // Turdan ÖNCE alınır (1.9.9): tur sürerken gelen dürtme bunu iptal eder, sonraki bekleme hemen biter; yoksa "Hayır" hizmete
            // 15 dk, art arda hatalarda 6 saate dek geç gidiyordu
            wake = Volatile.Read(ref _wake);
            UploadOutcome outcome;
            try { outcome = await RunOnceAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception) { (outcome, _automaticFailed) = (UploadOutcome.Failed, true); } // raporlama tepsiyi asla düşürmez
            failures = outcome == UploadOutcome.Failed ? failures + 1 : 0;
            delay = WaitAfter(failures, _automaticFailed);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(2000); } catch (AggregateException) { }
        _uploader.Dispose();
        _cts.Dispose();
    }
}
