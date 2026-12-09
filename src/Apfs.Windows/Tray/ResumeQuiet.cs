namespace Apfs.Windows.Tray;

/// <summary>
/// Uyanıştan hemen sonraki bildirimi bekletir (1.9.4): Windows uyanışın ilk saniyelerinde gösterilen bildirimi kilit ekranında açmadan
/// doğrudan bildirim merkezine koyuyor (ölçüldü 2026-12-08: uyanıştan ~2,5 sn sonraki "salt okunur yeniden bağlandı" uyarısı kilit ekranında
/// görünmedi; +12 sn ve sonrası göründü). Tepsi uyku/uyanış iletilerini <see cref="Suspended"/> ve <see cref="Resumed"/> ile bildirir; bildirim
/// göstermeden önce <see cref="WaitAsync"/> bekler. Hizmetin uyanış uyarısı tepsinin uyanış iletisinden ÖNCE gelebilir: uykudan sonra uyanış
/// iletisi gelmediyse de beklenir (en çok <see cref="MaxWait"/>).
/// </summary>
public sealed class ResumeQuiet(TimeProvider? time = null)
{
    /// <summary>Uyanıştan sonra bildirimin bekletildiği süre.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(15);

    /// <summary>Bir bildirimin en çok bekletileceği süre (uyanış iletisi hiç gelmezse).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private bool _suspended;
    private DateTimeOffset? _resumedAt;

    /// <summary>Bilgisayar uyku ya da hazırda bekletmeye giriyor.</summary>
    public void Suspended()
    {
        lock (_lock) _suspended = true;
    }

    /// <summary>Bilgisayar uyandı. Windows uyanışı iki iletiyle bildirebilir; süre ilkinden sayılır.</summary>
    public void Resumed()
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (_suspended || _resumedAt is not { } r || now - r >= Window) _resumedAt = now;
            _suspended = false;
        }
    }

    /// <summary>Bildirim şimdi gösterilse ne kadar erken olur: sıfır = hemen gösterilebilir.</summary>
    public TimeSpan Remaining()
    {
        lock (_lock)
        {
            if (_suspended) return Window;
            if (_resumedAt is { } r)
            {
                var left = Window - (_time.GetUtcNow() - r);
                if (left > TimeSpan.Zero) return left;
            }
            return TimeSpan.Zero;
        }
    }

    /// <summary>Uyanıştan hemen sonraysa bildirim gösterilebilir olana dek bekler (en çok <see cref="MaxWait"/>).</summary>
    public async Task WaitAsync()
    {
        var start = _time.GetUtcNow();
        while (true)
        {
            var left = Remaining();
            if (left <= TimeSpan.Zero) return;
            var budget = MaxWait - (_time.GetUtcNow() - start);
            if (budget <= TimeSpan.Zero) return;
            await Task.Delay(Min(Min(left, Step), budget), _time).ConfigureAwait(false);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
