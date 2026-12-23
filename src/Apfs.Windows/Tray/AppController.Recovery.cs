using Apfs.Windows.Ipc;

namespace Apfs.Windows.Tray;

public sealed partial class AppController
{
    // ---------------- Bozuk diskten kurtarma (1.9.8) ----------------

    private RecoveryFlow? _recovery;

    /// <summary>Kurtarma akışı (tek); pencere kapalıyken de sürebilir.</summary>
    public RecoveryFlow Recovery => _recovery ??= new RecoveryFlow(this, _ui, _sync, _services, _time);

    /// <summary>Süren bir kurtarma var mı.</summary>
    public bool Recovering => _recovery is { Active: true };

    /// <summary>"Dosyaları kurtar…": pencereyi açar (açıksa öne getirir).</summary>
    /// <param name="diskId">Sorunlu satırdan açıldıysa diski ve bölümü.</param>
    public async Task RecoverAsync(string? diskId = null, int container = -1)
    {
        _ui.ShowRecovery(Recovery);
        await Recovery.OpenAsync(diskId, container);
    }

    /// <summary>Kurtarmanın sonucu; pencere önde ve açıksa zaten görünüyor.</summary>
    internal void NotifyRecovery(string text, bool completed, bool inWindow)
    {
        if (inWindow && _ui.IsForeground) return;
        Notify(text, completed ? NoticeLevel.Info : NoticeLevel.Warning, requested: true);
    }

    /// <summary>Bir satırın sorunu kurtarmayla ilgili olabilir mi: hizmetin diski (görüntü dosyası değil) ve açılamamış birim.</summary>
    private bool CanRecover(DiskStatus? d, VolumeStatus v) => d is not null && ImageOf(d.Id) is null && v.State == VolumeStatus.Failed && v.Damaged;
}
