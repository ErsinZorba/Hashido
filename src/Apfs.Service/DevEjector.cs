using Apfs.Windows;

namespace Apfs.Service;

/// <summary>
/// Yalnız geliştirme modu (testler): görüntü dosyasının çıkarılacak aygıtı yoktur; <c>APFS_DEV_EJECT_VETO</c> verilirse çıkarma
/// adımı bu sahteyle koşar. Değer virgüllü ret türü dizisidir (Windows'un PNP_VETO_TYPE sayıları; 0 = çıkarıldı): her deneme
/// sıradakini alır, dizi bitince son değer yinelenir. Ör. "6" hep reddeder, "6,0" bir kez reddedip sonra çıkarır.
/// <c>APFS_DEV_EJECT_VETO_DELAY_MS</c>: her deneme yanıtlamadan önce bu kadar bekler (Windows'un geç verdiği ret).
/// <c>APFS_DEV_EJECT_SAMEBOX=1</c>: bütün görüntüler aynı kutunun (tek USB aygıtının) diskleri sayılır.
/// </summary>
internal sealed class DevEjector(int[] vetoes) : IDiskEjector
{
    private int _next;

    public static DevEjector? FromEnvironment()
    {
        string? v = Environment.GetEnvironmentVariable("APFS_DEV_EJECT_VETO");
        if (string.IsNullOrWhiteSpace(v)) return null;
        var list = new List<int>();
        foreach (var part in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(part, out int n)) list.Add(n);
        return list.Count > 0 ? new DevEjector([.. list]) : null;
    }

    /// <summary>Görüntünün taklit aygıtı: her görüntünün kendi kutusu var.</summary>
    public DiskEjector.Target Find(string diskKey) =>
        new(diskKey, Environment.GetEnvironmentVariable("APFS_DEV_EJECT_SAMEBOX") == "1" ? "dev-box" : diskKey, Removable: true);

    DiskEjector.Target? IDiskEjector.Find(int diskNumber) => Find($"dev-{diskNumber}");

    public DiskEjector.Result Eject(DiskEjector.Target target)
    {
        int i = Math.Min(Interlocked.Increment(ref _next) - 1, vetoes.Length - 1);
        int veto = vetoes[i];
        if (int.TryParse(Environment.GetEnvironmentVariable("APFS_DEV_EJECT_VETO_DELAY_MS"), out int delay) && delay > 0) Thread.Sleep(delay);
        ServiceLog.Write($"APFS_DEV_EJECT_VETO {veto}");
        const uint crSuccess = 0, crRemoveVetoed = 0x17;
        return DiskEjector.Interpret(veto == 0 ? crSuccess : crRemoveVetoed, veto, "");
    }
}
