using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Apfs.Windows.Ipc;

namespace Apfs.Windows.Images;

/// <summary>
/// Tepsiden <c>apfs.exe image-host</c> sürecine istek (standart girdi, satır başına bir JSON; 1.9.8). İlk istek <see cref="Open"/>'dır. Parola yalnız buradan
/// geçer, komut satırına yazılmaz. Girdi kapanınca süreç sürücülerini ayırıp çıkar.
/// </summary>
/// <param name="Seq">Yanıtta geri gelir (<see cref="ImageReply.Seq"/>).</param>
/// <param name="Password"><see cref="ImagePassword"/>: görüntünün; <see cref="Unlock"/>: içindeki birimin parolası.</param>
/// <param name="Force"><see cref="Eject"/>: açık dosya olsa da.</param>
/// <param name="Channel">Tepsinin hizmet kanalının adı: işaret (<see cref="BusyMarker"/>) aynı kanaldaki hizmete görünür.</param>
public sealed record ImageRequest(string Op, int Seq, string? Path = null, string? Password = null, int Container = 0, int Volume = 0, bool Force = false,
    string? Lang = null, string? Culture = null, string? Channel = null)
{
    public const string Open = "open", ImagePassword = "password", Unlock = "unlock", Eject = "eject", Busy = "busy";
    /// <summary>Kullanıcı aynı yolu yeniden açtı: yolda duran dosya hâlâ açık olan mı, okunuyor mu (1.9.9)?</summary>
    public const string Recheck = "recheck";
}

/// <summary>Sürecin yanıtı ya da (<see cref="Seq"/> 0) kendiliğinden haberi.</summary>
/// <param name="Volumes">Görüntüdeki birimlerin son hâli (<see cref="Mounted"/>, <see cref="Unlocked"/>).</param>
/// <param name="Message">Kullanıcının dilinde ileti: hatanın nedeni, önceki parolanın hatası, açık dosyanın yeri.</param>
/// <param name="Code">Hatanın <c>ApfsErrorCode</c> adı.</param>
/// <param name="Ok"><see cref="Unlocked"/>: kilit açıldı; <see cref="Busy"/>: kullanımda DEĞİL; <see cref="Rechecked"/>: açık olan görüntü geçerli.</param>
public sealed record ImageReply(string Type, int Seq = 0, List<VolumeStatus>? Volumes = null, string? Message = null, string? Code = null, bool Ok = true)
{
    /// <summary>Görüntü açık. Kendiliğinden gelirse: değişen içerik yeniden açıldı.</summary>
    public const string Mounted = "mounted";
    /// <summary>Görüntünün kendisi parolalı.</summary>
    public const string Password = "password";
    public const string Unlocked = "unlocked", Busy = "busy", Ejected = "ejected";
    /// <summary><see cref="Ok"/> değilse: iletisiz = yolda başka dosya var ya da eski tutamak öldü, yeniden açılmalı; iletili = yoldaki dosya şu an açılamıyor, nedeni.</summary>
    public const string Rechecked = "rechecked";
    /// <summary>Açılamadı ya da artık okunamıyor; süreç çıkıyor.</summary>
    public const string Error = "error";
    /// <summary>İçerik değişti, sürücüler ayrıldı; değişiklik durulunca <see cref="Mounted"/> gelir.</summary>
    public const string Changed = "changed";
    /// <summary>Bir dosya okunamadı ya da görüntünün bulunduğu yere ulaşılamıyor; sürücü duruyor.</summary>
    public const string Warning = "warning";
}

/// <summary>Bir görüntünün süreci, tepsinin gözünden.</summary>
public interface IImageHost : IDisposable
{
    /// <summary>Yanıtlar; süreç bitince bir kez null. Herhangi bir iş parçacığından gelir; <see cref="Start"/>'tan önce gelmez.</summary>
    event Action<ImageReply?>? Received;
    void Start();
    /// <summary>İsteği gönderir; süreç bittiyse sessizce düşer (null yanıt gelmiştir ya da gelecektir).</summary>
    void Send(ImageRequest request);
    /// <summary>Süreç çıkana dek bekler (kapatma başladıktan sonra).</summary>
    bool WaitForExit(TimeSpan limit);
}

/// <summary>
/// Gerçek süreç: tepsinin yanındaki <c>apfs.exe image-host</c>, kullanıcının kendi hesabıyla. Güvenilmeyen dosyayı ne hizmet (SYSTEM) ne tepsi ayrıştırır:
/// bozuk bir görüntü yalnız kendi sürecini düşürür. <see cref="Dispose"/> girdiyi kapatır, süreç kendisi ayrılıp çıkar; çıkmazsa (ör. yanıt vermeyen ağ diski)
/// <see cref="ExitLimit"/> sonra sonlandırılır.
/// </summary>
public sealed class ImageHostProcess : IImageHost
{
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(15);

    private readonly Process _process;
    private readonly Lock _writing = new();
    private bool _closed;

    public event Action<ImageReply?>? Received;

    /// <param name="exe">Verilmezse tepsinin yanındaki; geliştirme kanalında <c>APFS_DEV_CLI</c>.</param>
    /// <exception cref="System.ComponentModel.Win32Exception">Süreç başlatılamadı.</exception>
    public ImageHostProcess(string? exe = null)
    {
        exe ??= (PipeProtocol.PipeName != PipeProtocol.DefaultPipeName ? Environment.GetEnvironmentVariable("APFS_DEV_CLI") : null)
            ?? Path.Combine(AppContext.BaseDirectory, "apfs.exe");
        var utf8 = new UTF8Encoding(false);
        _process = Process.Start(new ProcessStartInfo(exe, "image-host")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8,
        })!;
    }

    public int ProcessId => _process.Id;

    public void Start() => _ = Task.Run(async () =>
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (JsonSerializer.Deserialize<ImageReply>(line, PipeProtocol.Json) is { } reply) Received?.Invoke(reply);
        }
        catch (Exception e) when (e is IOException or JsonException or ObjectDisposedException or InvalidOperationException) { }
        Received?.Invoke(null);
    });

    public void Send(ImageRequest request)
    {
        lock (_writing)
        {
            if (_closed) return;
            try
            {
                _process.StandardInput.WriteLine(JsonSerializer.Serialize(request, PipeProtocol.Json));
                _process.StandardInput.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
    }

    public bool WaitForExit(TimeSpan limit)
    {
        try { return _process.WaitForExit(limit); }
        catch (InvalidOperationException) { return true; }
    }

    public void Dispose()
    {
        lock (_writing)
        {
            if (_closed) return;
            _closed = true;
            try { _process.StandardInput.Close(); } catch (IOException) { }
        }
        _ = Task.Run(() =>
        {
            try { if (!_process.WaitForExit(ExitLimit)) _process.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
    }
}
