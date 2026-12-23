using Apfs.Crypto;
using Apfs.IO;
using Apfs.Volume;

namespace Apfs.Recovery;

/// <summary>Bölümdeki bir birim, kurtarma gözüyle.</summary>
/// <param name="Found">false: birimin kendisi (süper bloğu ya da nesne haritası) okunamadı; derin tarama bulabilir.</param>
/// <param name="Locked">Şifreli ve kilidi henüz açılmadı.</param>
/// <param name="Read">Klasör ağacı okundu; derin tarama birimin daha iyi bir hâlini bulursa yeniden false olur.</param>
public sealed record RecoveryVolume(int Index, string Name, Guid Uuid, ushort Role, bool Found, bool Encrypted, bool Locked, string? Hint, bool Read);

/// <summary>
/// Bozuk bir bölümden kurtarma (1.9.8), diske hiç yazmadan. Sıra: <see cref="Volumes"/> → şifreliyse <see cref="Unlock(int, string)"/> →
/// <see cref="ReadFolders"/> → <see cref="NeedsDeepScan"/> ise (kullanıcı isterse) <see cref="DeepScan"/> → <see cref="Open"/>. Derin taramadan sonra
/// okunmamış (<see cref="RecoveryVolume.Read"/>) birimler için sıra baştan işler; en çok <see cref="MaxPasses"/> tur.
/// </summary>
public sealed class RecoverySession : IDisposable
{
    /// <summary>Tarama kayıp birimi, ikincisi (kilidi açılınca) kayıtlarını bulur; sonuncu tur yalnız okur.</summary>
    public const int MaxPasses = 3;

    private readonly ApfsSalvage? _apfs;
    private readonly HfsSalvage? _hfs;
    private readonly IProgress<RecoveryProgress>? _progress;
    private readonly Func<bool>? _retrySkipped;

    /// <param name="disk">Diskin tamamı (<see cref="TolerantDevice"/>); oturum kapatmaz.</param>
    public RecoverySession(IBlockDevice disk, RecoverySource source, IProgress<RecoveryProgress>? progress = null) : this(disk, source, progress, null) { }

    /// <param name="cacheBytes">Yalnız testler: yaprak önbelleğinin boyu.</param>
    internal RecoverySession(IBlockDevice disk, RecoverySource source, IProgress<RecoveryProgress>? progress, int? cacheBytes)
    {
        _progress = progress;
        _retrySkipped = disk is TolerantDevice tolerant ? tolerant.RetrySkipped : null;
        var partition = source.Offset == 0 && source.Length == disk.Length ? disk : new OffsetDevice(disk, source.Offset, Math.Min(source.Length, disk.Length - source.Offset));
        if (source.Format == RecoveryFormat.Apfs) _apfs = cacheBytes is { } bytes ? ApfsSalvage.Open(partition, bytes) : ApfsSalvage.Open(partition);
        else _hfs = new HfsSalvage(partition);
    }

    public IReadOnlyList<RecoveryVolume> Volumes => _hfs is { } h
        ? [new RecoveryVolume(0, h.Volume.Name, h.Volume.Uuid, 0, true, false, false, null, true)]
        : _apfs!.Volumes.ConvertAll(v => ApfsSalvage.Describe(v) is { } d
            ? new RecoveryVolume(v.Index, d.Name, d.Uuid, d.Role, true, d.Encrypted, d.Encrypted && v.Crypto is null, d.Encrypted && v.Crypto is null ? _apfs.Hint(v) : null, v.Walk is not null)
            : new RecoveryVolume(v.Index, "", Guid.Empty, 0, false, false, false, null, false));

    /// <summary>Birimin kilidini açar; parola yanlışsa <see cref="ApfsErrorCode.WrongPassword"/>.</summary>
    public void Unlock(int volume, string password) => _apfs!.Unlock(_apfs.Volumes[volume], password);

    /// <param name="key">Oturum kendi kopyasını alır.</param>
    public void Unlock(int volume, VolumeKey key) => _apfs!.UseKey(_apfs.Volumes[volume], key.Clone());

    /// <summary>Birimin klasör ağacını okur (hızlı tur).</summary>
    public void ReadFolders(int volume)
    {
        if (_apfs is null) return; // HFS+ açılışta okundu
        _apfs.ReadTree(_apfs.Volumes[volume], (done, total) => { if ((done & 0xFF) == 0) _progress?.Report(new(RecoveryPhase.ReadingFolders, done, total)); });
    }

    /// <summary>Kayıp var mı: birim en yeni hâliyle bulunamadı ya da klasör ağacında okunamayan yer var. Derin tarama bir kısmını geri getirebilir (APFS).</summary>
    public bool HasLosses(int volume) => _apfs is null ? _hfs!.HasLosses : _apfs.Volumes[volume] is var v && (v.Found is not { Newest: true, MapComplete: true } || v.Walk is { Gaps.Count: > 0 } or { Uncertain.Count: > 0 });

    /// <summary>Henüz taranmamış, taramanın işine yarayacağı bir birim var.</summary>
    public bool NeedsDeepScan => _apfs?.Volumes.Exists(ApfsSalvage.NeedsScan) == true;

    /// <summary><see cref="DeepScan"/>'in okuyacağı bayt.</summary>
    public long ScanBytes => _apfs?.ScanBytes ?? 0;

    /// <summary>Kapsayıcının (HFS+'ta birimin) kimliği: parola denemesi sınırı buna bağlıdır.</summary>
    public Guid ContainerId => _apfs?.ContainerId ?? _hfs!.Volume.Uuid;

    /// <summary>Bölümün tamamını okur (büyük diskte saatler sürebilir).</summary>
    public void DeepScan() => _apfs?.Scan((done, total) => _progress?.Report(new(RecoveryPhase.Scanning, done, total)), _retrySkipped);

    /// <summary>Hangi birimin olduğu anlaşılamadığı için kullanılmayan eski kayıt bloğu sayısı.</summary>
    public int UnassignedBlocks => _apfs?.UnassignedLeaves ?? 0;

    /// <summary>Bulunan kayıtlardan gezilebilir birim (<see cref="ReadFolders"/> sonrası). Atılması oturumu kapatmaz.</summary>
    public RecoveredVolume Open(int volume) => new(_hfs ?? _apfs!.Build(_apfs.Volumes[volume]));

    public void Dispose()
    {
        _hfs?.Dispose();
        _apfs?.Volumes.ForEach(v => v.Dispose());
    }
}
