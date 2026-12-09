using Apfs.Windows.Ipc;
using Microsoft.Win32;

namespace Apfs.Windows.Tray;

/// <summary>
/// Kutulu yazılabilir sürücülerin Gezgin artıklarını siler (1.9.4; kullanıcı kararı 2026-12-07 "Tepsi kendi kayıtlarını silsin").
/// Bağlama Yöneticisi birime HER bağlamada yeni GUID verir; Gezgin her GUID için kullanıcının kaydına
/// <c>Explorer\BitBucket\Volume\{GUID}</c> ve <c>Explorer\MountPoints2\{GUID}</c> bırakır → her yazılabilir takışta birikiyordu
/// (surum194Plan P4.1 ölçümü). Hizmetin bildirdiği GUID'ler (<see cref="VolumeStatus.VolumeGuid"/>) hatırlanır
/// (<see cref="UserSettings.RecycleVolumes"/>); durum yanıtında artık olmayanın iki anahtarı silinir. Yalnız Hashido'nun bildirdiği,
/// biçimi doğrulanmış GUID'lere dokunulur.
/// </summary>
public sealed class RecycleVolumeKeys
{
    /// <summary>Gezgin'in birim başına anahtarları (HKCU altında).</summary>
    public static readonly string[] ExplorerKeys =
    [
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2",
    ];

    private readonly RegistryKey _root;
    private readonly string[] _parents;
    private readonly Func<string?> _load;
    private readonly Action<string?> _save;
    private HashSet<string>? _known;

    /// <summary>Tepsinin örneği: HKCU, Gezgin'in anahtarları, liste <see cref="UserSettings.RecycleVolumes"/>.</summary>
    public RecycleVolumeKeys() : this(Registry.CurrentUser, ExplorerKeys, () => UserSettings.RecycleVolumes, v => UserSettings.RecycleVolumes = v) { }

    /// <summary>Testler: başka kök/anahtarlar ve liste deposu.</summary>
    internal RecycleVolumeKeys(RegistryKey root, string[] parents, Func<string?> load, Action<string?> save)
    {
        _root = root;
        _parents = parents;
        _load = load;
        _save = save;
    }

    /// <summary>"{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}" biçimi (başka hiçbir ad anahtar yoluna girmez).</summary>
    public static bool IsGuidName(string? s) =>
        s is { Length: 38 } && s[0] == '{' && s[37] == '}' && Guid.TryParseExact(s.AsSpan(1, 36), "D", out _);

    /// <summary>
    /// Son durum yanıtıyla: yeni GUID'leri listeye ekler, listede olup yanıtta olmayanların Gezgin anahtarlarını siler. Hata
    /// (yetki, G/Ç) sessizce geçilir; silinemeyen sonraki yoklamada yeniden denenir.
    /// </summary>
    public void Sweep(StatusResponse status)
    {
        var current = status.Disks.SelectMany(d => d.Volumes).Select(v => v.VolumeGuid).Where(IsGuidName)
            .Select(g => g!.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        _known ??= (_load() ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Where(IsGuidName)
            .Select(g => g.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        bool changed = false;
        // Giden birim, anahtarları bir yoklamada HİÇ bulunmayana dek listede kalır: Gezgin birimin gidişini geç işleyip anahtarı
        // yeniden yazarsa sonraki yoklama onu da siler (Opus incelemesi)
        foreach (string gone in _known.Where(g => !current.Contains(g)).ToList())
            if (DeleteKeys(gone, out bool found) && !found)
            {
                _known.Remove(gone);
                changed = true;
            }
        foreach (string g in current)
            changed |= _known.Add(g);
        if (changed) _save(_known.Count == 0 ? null : string.Join(';', _known.Order(StringComparer.Ordinal)));
    }

    /// <returns>İki anahtar da artık yok.</returns>
    /// <param name="found">Silinecek anahtar vardı (bu yoklamada bir şey silindi).</param>
    private bool DeleteKeys(string guid, out bool found)
    {
        bool ok = true;
        found = false;
        foreach (string parent in _parents)
        {
            try
            {
                using var key = _root.OpenSubKey(parent, writable: true);
                using (var sub = key?.OpenSubKey(guid)) found |= sub is not null;
                key?.DeleteSubKeyTree(guid, throwOnMissingSubKey: false);
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                ok = false;
            }
        }
        return ok;
    }
}
