using Apfs.Container;
using Apfs.Crypto;
using Apfs.Volume;
using Apfs.Windows;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    // ---------------- Güncellemede anahtar devri (1.9.5, kullanıcı kararı 2026-12-12) ----------------

    /// <summary>Önceki hizmetten devralınıp henüz birimine uygulanmamış anahtarlar (<see cref="_gate"/> altında).</summary>
    private List<VolumeKey> _handover = [];
    private Timer? _handoverExpiry;

    /// <summary>Devralınan anahtarlar en çok bu kadar bekler (takılı disk açılışın ilk taramasında bağlanır; geç uyanan USB için pay).</summary>
    public static readonly TimeSpan HandoverKeep = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Eski hizmet, setup'tan hemen önce: bütün disklerin kilidi açık birimlerinin anahtarları <see cref="KeyHandover"/> bölümüne
    /// (ad <paramref name="name"/>, sahip <paramref name="owner"/>). Anahtar yoksa ya da yazılamazsa null (yeni sürüm parola sorar).
    /// </summary>
    public KeyHandover.Section? WriteKeyHandover(string name, System.Security.Principal.SecurityIdentifier owner)
    {
        lock (_gate) // ReleaseDisk anahtarları bu kilit altında sıfırlar: kopyalarken bırakılmasın
        {
            var keys = _disks.Values.SelectMany(d => d.Keys.Values).Take(KeyHandover.MaxEntries).ToList();
            if (keys.Count == 0) return null;
            try
            {
                var section = KeyHandover.Write(name, owner, keys);
                ServiceLog.Write(section is null ? WinText.T("Svc.KeyHandoverFailed", "exists") : WinText.T("Svc.KeyHandoverWritten", keys.Count));
                return section;
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                ServiceLog.Write(WinText.T("Svc.KeyHandoverFailed", e.NativeErrorCode));
                return null;
            }
            catch (ObjectDisposedException) // bırakılmakta olan diskin anahtarı (güvenli yön: devir yok)
            {
                ServiceLog.Write(WinText.T("Svc.KeyHandoverFailed", "released"));
                return null;
            }
        }
    }

    /// <summary>
    /// Yeni hizmet, açılışta ve ilk taramadan önce: devralınan anahtarlar beklemeye alınır. Taramada YALNIZ aynı UUID'li ve onunla
    /// gerçekten açılan birime uygulanır (<see cref="AdoptHandover"/>); <see cref="HandoverKeep"/> sonra kullanılmayanlar sıfırlanır.
    /// </summary>
    public void AcceptHandover(IReadOnlyList<VolumeKey> keys)
    {
        if (keys.Count == 0) return;
        lock (_gate)
        {
            if (_disposed) { foreach (var k in keys) k.Dispose(); return; }
            _handover.AddRange(keys);
            // Arka plan zamanlayıcısı isteğin bağlamını taşımaz (🔴 mimari.md); açılışta da aynı kalıp
            using (ExecutionContext.SuppressFlow()) _handoverExpiry ??= new Timer(_ => DropHandover(logUnused: true), null, HandoverKeep, Timeout.InfiniteTimeSpan);
        }
        ServiceLog.Write(WinText.T("Svc.KeyHandoverReceived", keys.Count));
    }

    private void DropHandover(bool logUnused)
    {
        List<VolumeKey> left;
        lock (_gate)
        {
            left = _handover;
            _handover = [];
            _handoverExpiry?.Dispose();
            _handoverExpiry = null;
        }
        foreach (var k in left) k.Dispose();
        if (logUnused && left.Count > 0) ServiceLog.Write(WinText.T("Svc.KeyHandoverUnused", left.Count));
    }

    /// <summary>
    /// Bağlamadan önce: kapsayıcının birimlerinden UUID'si devralınan bir anahtarla eşleşen ve o anahtarla AÇILAN birimin anahtarı diske
    /// geçer (parola sorulmaz). Açmayan anahtar bırakılır: birim olağan yoldan "parola bekliyor" olur.
    /// </summary>
    private void AdoptHandover(TrackedDisk disk, ApfsContainer c)
    {
        lock (_gate) if (_handover.Count == 0) return;
        for (int index = 0; index < c.Superblock.FsOids.Count; index++)
        {
            ulong oid = c.Superblock.FsOids[index];
            if (oid == 0) continue;
            VolumeKey? key;
            Guid uuid;
            try { uuid = c.VolumeUuid(oid); }
            catch (Exception e) when (e is ApfsException or ObjectDisposedException) { continue; }
            lock (_gate)
            {
                if (disk.Keys.ContainsKey(uuid)) continue;
                key = _handover.FirstOrDefault(k => k.VolumeUuid == uuid);
            }
            if (key is null) continue;
            bool opens = false;
            try
            {
                using var v = ApfsVolume.Open(c, oid, key);
                opens = true;
            }
            catch (Exception e) when (e is ApfsException or ObjectDisposedException or System.Security.Cryptography.CryptographicException) { }
            lock (_gate)
            {
                if (!_handover.Remove(key)) continue; // bu arada süresi doldu (sıfırlandı)
                if (opens && !disk.Keys.ContainsKey(uuid)) disk.Keys[uuid] = key;
                else key.Dispose();
            }
            ServiceLog.Write(opens ? WinText.T("Svc.KeyHandoverUsed", disk.Key, index) : WinText.T("Svc.KeyHandoverRejected", disk.Key, index));
        }
    }

    /// <summary>
    /// Yalnız geliştirme modu ("dev-handover"): sessiz kurulumun devir adımı, gerçek setup yerine <paramref name="processId"/> sürecine
    /// (testin aradaki süreci): iz dosyası (<see cref="ServiceUpdatePolicy.DevPendingPath"/>) + <c>Local\</c> bölüm. Nesnenin adı ya da null.
    /// </summary>
    public string? DevHandover(int processId, string pipe)
    {
        if (_imageSources is null) return null;
        var now = ServiceUpdateHost.WallClock(); // iz duvar saatiyle (hizmet yeniden başlasa da geçerli; ServiceUpdateHost)
        var version = UpdateChecker.CurrentVersion();
        string path = ServiceUpdatePolicy.DevPendingPath(pipe);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ServiceUpdatePolicy.Format(new ServiceUpdatePolicy.Pending(version, version, now, null)));
        string name = KeyHandover.NameFor(now, pipe);
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var section = WriteKeyHandover(name, me.User!);
        if (section is null) return null;
        using var target = KeyHandover.OpenForHandover(processId);
        return section.GiveTo(target) ? name : null;
    }
}
