using System.Text.Json;
using System.Text.Json.Nodes;

namespace Apfs.Windows.Reporting;

/// <summary>
/// Otomatik raporlara izin vermemiş kullanıcıya hangi sorunun tek tek sorulacağı (1.9.9, "Sorunu bildir"). Tek karar yeri: olağan durumlar
/// (yanlış parola, çekilen kablo, uyku, kullanımdaki disk, bilinen yazma kuralları, yanıtsız güncelleme denetimi) sorulmaz.
/// </summary>
public static class ProblemPolicy
{
    /// <summary>Kendiliğinden açılan pencere, sorun görüldükten bu kadar sonra (kullanıcı önce olanı görsün).</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    /// <summary>Okuma hatasında: 15 sn'lik tarama yeniden denesin, çekilen disk düşsün.</summary>
    public static readonly TimeSpan IoSettle = TimeSpan.FromSeconds(30);

    /// <summary>Tek pencerede sorulan en çok sorun.</summary>
    public const int MaxAsked = 5;

    private const string IoError = nameof(ApfsErrorCode.IoError);

    /// <summary>Yazma kapısının ret nedenlerinden diskte bozukluk gösterenler; öbürleri bilinen kurallar (anlık görüntü, kota…).</summary>
    private static readonly HashSet<string> DamageGates = ["Gate.Inconsistent", "Gate.VolumeUnreadable", "Gate.OmapUnreadable"];

    /// <summary>Yazmaya açmanın uyku ya da çekilen disk yüzünden düşmesi.</summary>
    private static readonly HashSet<string> InterruptedEnables = ["Svc.SleptDuringEnable", "Svc.WritesFrozenForSleep", "Svc.DiskRemovedMeanwhile"];

    public static bool Offers(JsonElement e)
    {
        string? code = Text(e, "code"), result = Text(e, "result");
        switch (Text(e, "type"))
        {
            case "crash": return true;
            case "mount":
                return result == "fail"
                    && code is not (nameof(ApfsErrorCode.AccessDenied) or nameof(ApfsErrorCode.NotFound) or nameof(ApfsErrorCode.NotApfs) or nameof(ApfsErrorCode.Encrypted))
                    && !(code == IoError && IsImage(e));
            case "unlock": return result == "fail" && code != nameof(ApfsErrorCode.WrongPassword);
            case "write-enable":
                return result == "fail" ? !InterruptedEnables.Contains(Text(e, "detail") ?? "")
                    : result == "refused" && Gates(e).Any(DamageGates.Contains);
            case "write-session":
                string? close = Text(e, "write", "close");
                return close is not ("removed" or "changed" or "service-stop") && (result == "fail" || (result == "abandoned" && close == "failed"));
            case "update":
                return result == "fail" && code is not null
                    && (code.StartsWith("SetupExit", StringComparison.Ordinal) || code is "NotApplied" or "StartFailed" or "BadSignature" or "Unverifiable");
            default: return false;
        }
    }

    /// <summary>Aynı sorunu tanıyan metin: aynı imza sürüm başına bir kez sorulur. Yalnız şemanın sabit alanlarından; ";" içermez.</summary>
    public static string Signature(JsonElement e) =>
        $"{Text(e, "app")}:{Text(e, "type")}|{Text(e, "result")}|{Text(e, "code")}|{Text(e, "detail")}|{Gates(e).FirstOrDefault()}|{Text(e, "crash", "exType")}|{Frame(e)}";

    /// <summary>Pencerenin başlığını belirleyen sıra; küçük olan önce.</summary>
    public static int Priority(JsonElement e) => Text(e, "type") switch
    {
        "crash" => 0,
        "write-session" => 1,
        "mount" => 2,
        "unlock" => 3,
        "write-enable" => 4,
        _ => 5,
    };

    /// <summary>Sorulmadan önceki bekleme.</summary>
    public static TimeSpan WaitFor(JsonElement e) => IsCrash(e) ? TimeSpan.Zero : IsIoError(e) ? IoSettle : Settle;

    /// <summary>Günde bir pencere sınırına girmeyenler: çökme ve kaydedilemeyen değişiklik.</summary>
    public static bool IgnoresDailyLimit(JsonElement e) => Text(e, "type") is "crash" or "write-session";

    public static bool IsCrash(JsonElement e) => Text(e, "type") == "crash";

    public static bool IsIoError(JsonElement e) => Text(e, "code") == IoError;

    /// <summary>Kullanıcının açtığı disk görüntüsünün hatası: yalnız tepsi yazar (geliştirme hizmetinin diskleri de "image"dir).</summary>
    public static bool IsImage(JsonElement e) => Text(e, "disk", "bus") == "image" && Text(e, "process") == "tray";

    /// <summary>Gönderilecek hâli: aynı olay + "kullanıcı kendisi bildirdi" işareti.</summary>
    public static JsonObject Approved(JsonElement e)
    {
        var o = JsonNode.Parse(e.GetRawText())!.AsObject();
        o["asked"] = true;
        return o;
    }

    /// <summary>Alanın metni; yol nesnelerden geçer. Yoksa ya da metin değilse null.</summary>
    internal static string? Text(JsonElement e, params ReadOnlySpan<string> path)
    {
        foreach (string name in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var inner)) return null;
            e = inner;
        }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    private static IEnumerable<string> Gates(JsonElement e) =>
        e.TryGetProperty("gate", out var g) && g.ValueKind == JsonValueKind.Array ? g.EnumerateArray().Select(x => x.GetString() ?? "") : [];

    private static string? Frame(JsonElement e) =>
        e.TryGetProperty("crash", out var c) && c.TryGetProperty("frames", out var f) && f.ValueKind == JsonValueKind.Array && f.GetArrayLength() > 0 ? f[0].GetString() : null;
}
