namespace Apfs.Mount;

/// <summary>
/// Açık dosya tanıtıcılarından hangilerinin "kullanımda" sayılacağı (1.9.3). Önceden açık her dosya diski meşgul gösteriyordu:
/// duraklatılmış oynatıcı ya da bir programın açık unuttuğu dosya Güvenle çıkar'ı hep uyarıyla karşılıyordu. Artık tanıtıcı
/// yalnız şu durumlarda etkin:
/// <list type="bullet">
/// <item>yazma erişimiyle ya da sıralı okuma isteğiyle açıldıysa (Windows'un kopyalaması dosyayı böyle açar) — açık kaldıkça;</item>
/// <item>son <see cref="IdleMs"/> içinde açıldıysa ya da DOSYASI okunup yazıldıysa.</item>
/// </list>
/// Okuma dosya başına izlenir, tanıtıcı başına değil: aynı dosya iki kez açıksa Windows okumaları önbellekten karşılar ve dosya
/// sistemine gelenler hangi tanıtıcının istediğinden bağımsız olarak ilk açılışın üstünden gelir (ölçüldü).
/// </summary>
public sealed class HandleActivity
{
    /// <summary>Okumayan/yazmayan tanıtıcının "boşta" sayıldığı süre. Birimin 3 sn'lik sessizlik ölçüsünden bilerek uzun:
    /// yavaş hedefe kopyalamada iki okuma arasındaki bekleme süren kopyayı boşta göstermesin.</summary>
    public const int IdleMs = 10_000;

    /// <summary>Yeni dosya sistemlerinin başlangıç değeri; yalnız geliştirme modunda (testler) kısaltılır.</summary>
    public static int DefaultIdleMs { get; set; } = IdleMs;

    /// <summary>FILE_SEQUENTIAL_ONLY (CreateOptions): Gezgin'in ve CopyFile'ın veri tanıtıcısı.</summary>
    public const uint FileSequentialOnly = 0x4;

    /// <summary>İçeriği değiştirebilen erişim hakları: FILE_WRITE_DATA, FILE_APPEND_DATA, DELETE.</summary>
    public const uint ChangingAccess = 0x2 | 0x4 | 0x10000;

    private sealed record Entry(ulong File, bool Always, long OpenTicks);

    private sealed class FileState
    {
        public int Handles;
        public long LastIo = long.MinValue / 2;
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<object, Entry> _open = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, FileState> _files = []; // yalnız açık tanıtıcısı olan dosyalar

    /// <param name="always">Açık kaldıkça etkin (yazma erişimi, sıralı okuma, yeni oluşturulan dosya).</param>
    public void Opened(object handle, ulong file, bool always)
    {
        lock (_sync)
        {
            if (!_open.TryAdd(handle, new Entry(file, always, Environment.TickCount64))) return;
            if (!_files.TryGetValue(file, out var f)) _files[file] = f = new FileState();
            f.Handles++;
        }
    }

    public void Closed(object handle)
    {
        lock (_sync)
        {
            if (!_open.Remove(handle, out var e)) return;
            if (_files.TryGetValue(e.File, out var f) && --f.Handles <= 0) _files.Remove(e.File);
        }
    }

    /// <summary>Dosya okundu ya da yazıldı (açık tanıtıcısı olmayan dosya için kayıt tutulmaz).</summary>
    public void Io(ulong file)
    {
        lock (_sync)
            if (_files.TryGetValue(file, out var f)) f.LastIo = Environment.TickCount64;
    }

    /// <summary>Şu anda etkin (çıkarmayı durduran) açık dosya tanıtıcısı sayısı.</summary>
    public int ActiveCount(int idleMs)
    {
        long now = Environment.TickCount64;
        int n = 0;
        lock (_sync)
            foreach (var e in _open.Values)
                if (e.Always || now - Math.Max(e.OpenTicks, _files[e.File].LastIo) < idleMs) n++;
        return n;
    }
}
