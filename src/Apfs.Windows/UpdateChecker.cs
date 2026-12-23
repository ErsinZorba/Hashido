using System.Net.Http.Headers;
using System.Text.Json;
using Apfs.Windows.Localization;

namespace Apfs.Windows;

/// <summary>
/// Yayımlanmış daha yeni bir sürüm: numara, GitHub Release sayfası (yalnız https://github.com/ adresi kabul edilir) ve —
/// Release'te kurallara uyan bir setup dosyası varsa — onun adresi, boyutu ve SHA-256'sı (1.8.0; yoksa yalnız bağlantı).
/// </summary>
public sealed record UpdateInfo(Version Version, Uri ReleasePage, UpdateSetup? Setup = null);

/// <summary>Denetimin sonucu: sunucu geçerli yanıt verdi mi, verdiyse daha yeni sürüm (yoksa null = güncel).</summary>
/// <param name="Failure">Yanıt yoksa nedeni (1.9.3; günlük ve rapor kodu): <c>Http&lt;durum&gt;</c>, <c>Timeout</c>, <c>Network</c>,
/// <c>ProxyAuth</c>, <c>BadAnswer</c>; yanıt varsa null.</param>
/// <param name="RateLimited">API sınırı doluydu, sürüm Release sayfasından okundu (1.9.9): setup bilgisi YOK; hizmet yanıtsız denetim gibi
/// yeniden dener.</param>
public sealed record UpdateCheckResult(bool Answered, UpdateInfo? Update, string? Failure = null, bool RateLimited = false)
{
    /// <summary>Yanıt alınamadı (<paramref name="reason"/> biçimi <see cref="Failure"/>'daki gibi; harf/rakam).</summary>
    public static UpdateCheckResult Failed(string reason) => new(false, null, reason);
}

/// <summary>
/// Release'teki setup dosyası (1.8.0): <see cref="UpdateChecker"/> yalnız açık deponun o sürüm etiketindeki
/// <c>Hashido-Setup-&lt;sürüm&gt;.exe</c> dosyasını, GitHub'ın verdiği <c>digest</c> (sha256) ve boyutla kabul eder.
/// </summary>
/// <param name="Signature">1.9.5: Release notundaki yayın imzası (64 bayt, <see cref="ReleaseSignature.FromReleaseNote"/>; yoksa null →
/// hizmet sessiz kuramaz).</param>
public sealed record UpdateSetup(Uri Url, string FileName, long Size, byte[] Sha256, byte[]? Signature = null)
{
    /// <summary>Kabul edilen boyut aralığı (bugünkü setup ~38 MB).</summary>
    public const long MinSize = 1L << 20, MaxSize = 200L << 20;

    public static string FileNameFor(Version v) => $"Hashido-Setup-{v.ToString(3)}.exe";
}

/// <summary>
/// "Yeni sürüm var" denetimi: GitHub'ın herkese açık API'sinde son Release (taslak ve ön sürüm hariç). Burada hiçbir şey
/// indirilmez (setup'ı <see cref="UpdateDownloader"/> indirir ve doğrular); istekte genel bir User-Agent dışında bilgi yoktur (e-posta, kimlik, cihaz bilgisi gönderilmez). Her hata "yeni sürüm yok"
/// sayılır. Denetim sıklığı <see cref="UpdatePolicy.ShouldCheck"/>'te, sürüm başına bir bildirim kuralı <see cref="ShouldNotify"/>'da.
/// API 403/429 verirse (kimliksiz sınır, 1.9.5) sürüm <c>github.com/…/releases/latest</c> yönlendirmesinden okunur (<see cref="LatestPage"/>).
/// </summary>
public sealed partial class UpdateChecker : IDisposable
{
    /// <summary>Açık depo (1.3.0 ve öncesi eski adı APFS-For-Windows kullanır; GitHub yönlendirir).</summary>
    public const string DefaultApi = "https://api.github.com/repos/ErsinZorba/Hashido/releases/latest";

    /// <summary>Adres; <c>APFS_UPDATE_URL</c> ortam değişkeni yalnız geliştirme kanalında (<c>--pipe</c>) değiştirir (<see cref="ApiFor"/>).</summary>
    public static Uri Api => ApiFor(Ipc.PipeProtocol.PipeName, Environment.GetEnvironmentVariable("APFS_UPDATE_URL"));

    /// <summary>
    /// Kurulu kanal adıyla çalışan (gerçek) tepside her zaman <see cref="DefaultApi"/>: ortam değişkeni yayın derlemesinde yok
    /// sayılır (aynı kullanıcı haklarındaki bir program güncelleme kaynağını değiştiremesin). Geliştirme kanalında değişkendeki geçerli
    /// mutlak adres.
    /// </summary>
    internal static Uri ApiFor(string pipeName, string? env) =>
        pipeName != Ipc.PipeProtocol.DefaultPipeName && Uri.TryCreate(env, UriKind.Absolute, out var u) ? u : new Uri(DefaultApi);

    /// <summary>
    /// API sınırı dolunca yedek (1.9.5, P1.5): GitHub'ın son Release sayfası etikete yönlendirir (<c>…/releases/tag/v1.9.5</c>). Yalnız
    /// yönlendirmenin hedefinden sürüm okunur, gövde okunmaz; setup bilgisi yoktur (kurulum için taze API yanıtı gerekir).
    /// </summary>
    public const string LatestPage = "https://github.com/ErsinZorba/Hashido/releases/latest";

    private readonly Uri _api;
    private readonly HttpClient _http;
    private readonly Action<string> _log;

    /// <param name="log">Teknik günlük (vekil sunucu kimlik isterse nedeni yazılır); null = <see cref="ServiceLog.Write"/>.</param>
    public UpdateChecker(Uri api, TimeSpan? timeout = null, HttpMessageHandler? handler = null, Action<string>? log = null)
    {
        _api = api;
        _log = log ?? ServiceLog.Write;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseCookies = false }) { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("apfs-update-check", "1"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    /// <summary>Bu programın sürümü (InformationalVersion'ın "+sha" öncesi).</summary>
    public static Version CurrentVersion()
    {
        var (v, _) = Reporting.ReportEvents.AppVersion();
        return Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0, 0);
    }

    /// <summary>Son Release <paramref name="current"/>'tan yeniyse onu, değilse (ya da herhangi bir hatada) null.</summary>
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct = default) => (await QueryAsync(current, ct)).Update;

    /// <summary>
    /// <see cref="CheckAsync"/> gibi, ama "güncel" ile "denetlenemedi"yi ayırır (Ayarlar › Şimdi denetle, 1.8.0): sunucu
    /// geçerli bir Release yanıtı verdiyse <see cref="UpdateCheckResult.Answered"/> true.
    /// </summary>
    public async Task<UpdateCheckResult> QueryAsync(Version current, CancellationToken ct = default)
    {
        var bad = UpdateCheckResult.Failed("BadAnswer");
        try
        {
            using var resp = await _http.GetAsync(_api, ct);
            if (ProxyAuth.Required(resp))
            {
                _log(WinText.T("Update.ProxyAuth"));
                return UpdateCheckResult.Failed("ProxyAuth");
            }
            if (!resp.IsSuccessStatusCode)
            {
                int status = (int)resp.StatusCode;
                // Kimliksiz sınır doldu (403/429): sürüm Release sayfasının yönlendirmesinden (1.9.5); o da olmazsa asıl neden
                if (status is 403 or 429 && !IsLoopback(_api) && await FromLatestPageAsync(current, ct) is { } fallback) return fallback;
                return UpdateCheckResult.Failed("Http" + status);
            }
            await using var s = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return bad;
            if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return bad;
            if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return bad;
            if (!r.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { } t) return bad;
            if (!Version.TryParse(t.TrimStart('v', 'V'), out var version) || version.Build < 0) return bad;
            if (!r.TryGetProperty("html_url", out var url) || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var page)
                || page.Scheme != Uri.UriSchemeHttps || page.Host != "github.com") return bad;
            return new UpdateCheckResult(true, Normalize(version) > Normalize(current) ? new UpdateInfo(version, page, FindSetup(r, version)) : null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidOperationException)
        {
            if (ProxyAuth.Required(e))
            {
                _log(WinText.T("Update.ProxyAuth"));
                return UpdateCheckResult.Failed("ProxyAuth");
            }
            return UpdateCheckResult.Failed(e switch
            {
                TaskCanceledException when !ct.IsCancellationRequested => "Timeout", // HttpClient süresi doldu
                TaskCanceledException => "Cancelled",
                HttpRequestException or IOException => "Network",
                _ => "BadAnswer",
            });
        }
    }

    /// <summary>
    /// <see cref="LatestPage"/>'in yönlendirmesinden sürüm (1.9.5, P1.5): yönlendirme hedefi (3xx'te <c>Location</c>, izlenmişse son istek
    /// adresi) <see cref="IsReleasePage"/> süzgecinden geçen <c>…/releases/tag/v&lt;a.b.c&gt;</c> olmalı; gövde okunmaz. Daha yeniyse setup
    /// bilgisiz <see cref="UpdateInfo"/>, değilse "güncel"; hedef tutmazsa ya da istek olmazsa null (çağıran asıl hatayı döndürür).
    /// </summary>
    private async Task<UpdateCheckResult?> FromLatestPageAsync(Version current, CancellationToken ct)
    {
        try
        {
            var page = new Uri(LatestPage);
            using var resp = await _http.GetAsync(page, HttpCompletionOption.ResponseHeadersRead, ct);
            Uri? target = (int)resp.StatusCode is >= 300 and < 400
                ? resp.Headers.Location is { } loc ? (loc.IsAbsoluteUri ? loc : new Uri(page, loc)) : null
                : resp.IsSuccessStatusCode ? resp.RequestMessage?.RequestUri : null;
            if (target is null || target == page || !IsReleasePage(target)) return null;
            var m = TagPath().Match(target.AbsolutePath);
            if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var version)) return null;
            return new UpdateCheckResult(true, Normalize(version) > Normalize(current) ? new UpdateInfo(version, target) : null, RateLimited: true);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or UriFormatException)
        {
            return null;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^/ErsinZorba/Hashido/releases/tag/v([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})$")]
    private static partial System.Text.RegularExpressions.Regex TagPath();

    /// <summary>
    /// Açık deponun Release sayfası mı (1.9.1): yalnız https, github.com ve <c>/ErsinZorba/Hashido/releases/</c> yolu. Kayıt
    /// defterinden okunan bağlantı (HKCU <c>UpdateUrl</c>) yalnız böyleyse açılır; önceden github.com'daki herhangi bir adres (ya da
    /// http) kabul ediliyordu.
    /// </summary>
    public static bool IsReleasePage(Uri u) =>
        u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com" && u.IsDefaultPort && u.AbsolutePath.StartsWith(ReleasesPath, StringComparison.Ordinal);

    private const string ReleasesPath = "/ErsinZorba/Hashido/releases/";

    /// <summary>Açık deponun Release dosyalarının adres öneki (etiket ve dosya adı eklenir).</summary>
    public const string DownloadPrefix = "https://github.com/ErsinZorba/Hashido/releases/download/";

    /// <summary>
    /// Release'in <c>assets</c> listesinden bu sürümün setup'ı: ad <c>Hashido-Setup-&lt;sürüm&gt;.exe</c>, adres tam olarak
    /// <c>https://github.com/ErsinZorba/Hashido/releases/download/v&lt;sürüm&gt;/&lt;ad&gt;</c>, boyut 1–200 MB, <c>digest</c>
    /// <c>sha256:&lt;64 hex&gt;</c>. Biri tutmazsa null (o sürüm için yalnız Release bağlantısı gösterilir, kendiliğinden kurulmaz).
    /// Geliştirme ve testler: API adresi loopback ise (<c>APFS_UPDATE_URL=http://127.0.0.1:…</c>) dosya aynı kökenden olabilir.
    /// </summary>
    private UpdateSetup? FindSetup(JsonElement release, Version version)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        string name = UpdateSetup.FileNameFor(version);
        foreach (var a in assets.EnumerateArray())
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("name", out var n) || n.GetString() != name) continue;
            if (!a.TryGetProperty("browser_download_url", out var u) || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out var url)
                || !AllowedSetupUrl(url, version, name)) return null;
            if (!a.TryGetProperty("size", out var sz) || !sz.TryGetInt64(out long size) || size < UpdateSetup.MinSize || size > UpdateSetup.MaxSize) return null;
            if (!a.TryGetProperty("digest", out var d) || d.GetString() is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal)) return null;
            string hex = digest["sha256:".Length..];
            if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) return null;
            string? body = release.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            return new UpdateSetup(url, name, size, Convert.FromHexString(hex), ReleaseSignature.FromReleaseNote(body));
        }
        return null;
    }

    private bool AllowedSetupUrl(Uri url, Version version, string name)
    {
        if (url.AbsoluteUri == $"{DownloadPrefix}v{version.ToString(3)}/{name}") return true;
        return IsLoopback(_api) && url.Scheme == _api.Scheme && url.Host == _api.Host && url.Port == _api.Port
            && url.AbsolutePath.EndsWith("/" + name, StringComparison.Ordinal);
    }

    /// <summary>Yerel deneme sunucusu (yalnız http://localhost / 127.0.0.1 / [::1]).</summary>
    internal static bool IsLoopback(Uri u) => u.Scheme == Uri.UriSchemeHttp && u.IsLoopback;

    /// <summary>1.4 ile 1.4.0 eşit sayılsın (Revision yok sayılır).</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    /// <summary>Sürüm başına bir bildirim: bu sürüm daha önce bildirilmediyse.</summary>
    public static bool ShouldNotify(UpdateInfo info, string? notifiedVersion) =>
        !Version.TryParse(notifiedVersion, out var n) || Normalize(info.Version) > Normalize(n);

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Vekil sunucu kimlik istedi mi (HTTP 407; https'te tünel kurulurken istisna olarak gelir). Hashido vekil sunucuya kimlik bilgisi
/// göndermez (kullanıcının parolası kullanılmaz); böyle ağda güncelleme ve raporlar çalışmaz, neden günlüğe yazılır.
/// </summary>
internal static class ProxyAuth
{
    public static bool Required(HttpResponseMessage response) => response.StatusCode == System.Net.HttpStatusCode.ProxyAuthenticationRequired;

    public static bool Required(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
            if (x is HttpRequestException { StatusCode: System.Net.HttpStatusCode.ProxyAuthenticationRequired }) return true;
        return false;
    }
}
