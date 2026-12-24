using Apfs.Windows.Ipc;

namespace Apfs.Windows.Tray;

/// <summary>Raporlama onayı sorusunun hâli: sorulmaz, hiç cevaplanmadı, eskiden "Hayır" denmişti (bir kez daha).</summary>
public enum ConsentAsk { None, First, Again }

/// <summary>
/// Raporlama onayı kime ve ne zaman sorulur (1.9.9). Eskiden ilk açılışta, program daha hiçbir işe yaramadan soruluyordu; artık bir Mac
/// diskinin sonucu görüldükten sonra (açıldı ya da açılamadı). 1.9.8 ve öncesinde "Hayır" diyene yeni soru BİR KEZ gösterilir, cevabı ne
/// olursa olsun (kapatmak da "Hayır"dır) bir daha sorulmaz. "Evet" denmeden hiçbir şey toplanmaz.
/// </summary>
/// <param name="afterUpdate">Tepsiyi güncelleme açtı: takılı diskler kullanıcının o anki işi değil, onlar için sorulmaz.</param>
/// <param name="firstRunUtc">Tepsinin ilk çalıştığı an (<see cref="UserSettings.FirstRunUtc"/>).</param>
/// <param name="startUtc">Bu tepsinin açıldığı an.</param>
public sealed class ConsentPrompt(bool afterUpdate, DateTime? firstRunUtc, DateTime startUtc)
{
    /// <summary>Sorunun sürümü: bu sayıyla cevaplanan ya da kapatılan soru yeniden sorulmaz. 1.9.8 ve öncesinin cevaplarında kayıt yoktur.</summary>
    public const int Round = 2;

    /// <summary>Diskin sonucu göründükten sonra beklenen süre: kullanıcı önce diskini görsün.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    /// <summary>Hiç cevap vermemiş kişiye disk takmasa da (1.9.8'deki gibi açılışta) sorulan en erken yaş.</summary>
    public static readonly TimeSpan WithoutDiskAge = TimeSpan.FromDays(1);

    private HashSet<string>? _known; // güncellemeden sonra zaten takılı olan diskler
    private DateTime? _since;

    public static ConsentAsk Pending(bool? consent, int askedRound) => consent switch
    {
        true => ConsentAsk.None,
        null => ConsentAsk.First,
        false => askedRound < Round ? ConsentAsk.Again : ConsentAsk.None,
    };

    /// <summary>Kayıttaki cevaba göre.</summary>
    public static ConsentAsk Pending() => Pending(UserSettings.ReportsConsent, UserSettings.ReportsAskedRound);

    /// <summary>Soru şimdi açılmalı mı; tepsi birkaç saniyede bir sorar.</summary>
    /// <param name="status">Hizmetin son durumu (yoksa null).</param>
    /// <param name="idle">Açık kutu ve süren iş yok (<see cref="AppController.Idle"/>).</param>
    /// <param name="windowShown">Ana pencere görünüyor: kullanıcı Hashido'ya bakıyor, eskiden takılı disk de sayılır.</param>
    public bool Due(ConsentAsk pending, StatusResponse? status, bool idle, bool windowShown, DateTime nowUtc)
    {
        if (pending == ConsentAsk.None) return false;
        if (status is not null)
        {
            _known ??= afterUpdate ? [.. status.Disks.Select(d => d.Id)] : [];
            _known.IntersectWith(status.Disks.Select(d => d.Id)); // çıkarılıp yeniden takılan disk yenidir
        }
        bool disk = status?.Disks.Any(d => HasOutcome(d) && (windowShown || !_known!.Contains(d.Id))) == true;
        bool withoutDisk = pending == ConsentAsk.First && !afterUpdate && firstRunUtc is { } first && startUtc - first >= WithoutDiskAge;
        if (!disk && !withoutDisk)
        {
            _since = null;
            return false;
        }
        _since ??= nowUtc;
        return idle && nowUtc - _since >= Settle;
    }

    /// <summary>Diskin sonucu belli: bir birimi açıldı ya da açılamadı, ya da hiç birimi görünmüyor. Parola bekleyen diskte belli değil.</summary>
    private static bool HasOutcome(DiskStatus d) =>
        d.Volumes.Count == 0 || d.Volumes.Any(v => v.State is VolumeStatus.Mounted or VolumeStatus.Failed or VolumeStatus.HardwareEncrypted);
}
