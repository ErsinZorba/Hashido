using System.Text.Json;

namespace Apfs.Windows.Reporting;

/// <summary>Kullanıcıya sorulmayı bekleyen sorun (1.9.9).</summary>
/// <param name="Scope">Sorunun yeri: "&lt;disk&gt;#&lt;bölüm&gt;", "crash", "update"… Yalnız bu bilgisayarda kullanılır, rapora girmez.</param>
/// <param name="Text">Ekranda gösterilecek neden cümlesi (disk adı geçebilir); rapora GİRMEZ.</param>
/// <param name="Event">Bildirilirse gönderilecek olay (şemadan geçmiş).</param>
public sealed record HeldProblem(long Id, string Scope, string? Text, JsonElement Event);

/// <summary>
/// Otomatik raporlara izin yokken oluşan sorunlar, YALNIZ bellekte (1.9.9): kullanıcı "Sorunu bildir" demeden diske yazılmaz ve gönderilmez;
/// <see cref="Lifetime"/> sonra ya da süreç bitince kaybolur. Kendi kilidi var; içinden dışarı çağrı yapılmaz.
/// </summary>
/// <param name="milliseconds">Tekdüze saat (testler); null = <see cref="Environment.TickCount64"/>.</param>
public sealed class HeldProblems(Func<long>? milliseconds = null)
{
    public const int MaxHeld = 10;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>Çökmenin yeri: ömrü yok (dosyası cevaplanana dek durur, <see cref="ReportRecorder.PeekCrash"/>).</summary>
    public const string CrashScope = "crash";

    private readonly Func<long> _now = milliseconds ?? (() => Environment.TickCount64);
    private readonly Lock _gate = new();
    private readonly List<(HeldProblem Problem, long At)> _held = [];
    private long _lastId;

    /// <summary>Bir bölümün yeri.</summary>
    public static string Partition(string disk, int container) => $"{disk}#{container}";

    /// <summary>Ekler; aynı yerdeki aynı sorun yenisiyle değişir. Yer yoksa en eski sorun düşer (çökme hariç).</summary>
    public long Add(string scope, string? text, JsonElement e)
    {
        string signature = ProblemPolicy.Signature(e);
        lock (_gate)
        {
            Expire();
            _held.RemoveAll(h => h.Problem.Scope == scope && ProblemPolicy.Signature(h.Problem.Event) == signature);
            if (_held.Count >= MaxHeld) _held.RemoveAt(Math.Max(0, _held.FindIndex(h => h.Problem.Scope != CrashScope)));
            _held.Add((new HeldProblem(++_lastId, scope, text, e), _now()));
            return _lastId;
        }
    }

    /// <summary><paramref name="id"/>'den sonrakiler, eskiden yeniye.</summary>
    public List<HeldProblem> After(long id)
    {
        lock (_gate)
        {
            Expire();
            return [.. _held.Where(h => h.Problem.Id > id).Select(h => h.Problem)];
        }
    }

    /// <summary>Bekleyen en büyük kimlik; yoksa 0.</summary>
    public long Latest
    {
        get
        {
            lock (_gate)
            {
                Expire();
                return _held.Count == 0 ? 0 : _held[^1].Problem.Id;
            }
        }
    }

    /// <summary>Kimliği <paramref name="upto"/>'yu aşmayanlar işlendi (soruldu ya da sorulmayacak). Aralarında çökme var mıydı.</summary>
    public bool Drop(long upto)
    {
        lock (_gate)
        {
            bool crash = _held.Any(h => h.Problem.Id <= upto && h.Problem.Scope == CrashScope);
            _held.RemoveAll(h => h.Problem.Id <= upto);
            return crash;
        }
    }

    /// <summary>
    /// Sorun kendiliğinden çözüldü: YALNIZ bu yerin bu türü düşer. Kaydedilemeyen değişikliği (<c>write-session</c>) hiçbir başarı çözmez:
    /// bölüm hemen ardından salt okunur bağlanır, kayıp yine de kayıptır.
    /// </summary>
    public void Solved(string scope, string type)
    {
        lock (_gate) _held.RemoveAll(h => h.Problem.Scope == scope && ProblemPolicy.Text(h.Problem.Event, "type") == type);
    }

    /// <summary>Disk çekildi: son <paramref name="within"/> içindeki sorunları kablonun sonucu sayılır, sorulmaz.</summary>
    public void Removed(string disk, TimeSpan within)
    {
        lock (_gate)
        {
            long since = _now() - (long)within.TotalMilliseconds;
            _held.RemoveAll(h => h.At >= since && h.Problem.Scope.StartsWith(disk + "#", StringComparison.OrdinalIgnoreCase));
        }
    }

    private void Expire()
    {
        long since = _now() - (long)Lifetime.TotalMilliseconds;
        _held.RemoveAll(h => h.At < since && h.Problem.Scope != CrashScope);
    }
}
