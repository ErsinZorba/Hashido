using System.Security.Cryptography;

namespace Apfs.Windows;

/// <summary>
/// Yayın imzası (1.9.5, surum195Plan P3.1): hizmetin SORMADAN (SYSTEM olarak) kurduğu setup, Release notunun sonundaki gizli imza
/// satırıyla (<see cref="FromReleaseNote"/>) bu programa gömülü açık anahtarlardan biriyle doğrulanmalı. GitHub hesabı ele geçirilse bile özel anahtar (yalnız
/// geliştiricinin makinesinde; <c>tools/release-key.ps1</c>) olmadan imzalanmış setup SYSTEM olarak çalışmaz; tepsinin UAC'li yolu
/// (kullanıcı izni) imzasız setup'ta yedek kalır. Biçim SABİT: dosyanın SHA-256'sı üstünde ECDSA P-256, IEEE P1363 (r‖s, tam 64 bayt;
/// DER biçimi reddedilir). İmzalayan <c>tools/sign-release.ps1</c> (Windows PowerShell / .NET Framework: bağımsız üretici).
/// </summary>
public static class ReleaseSignature
{
    /// <summary>İmza dosyasının boyu (bayt).</summary>
    public const int SignatureBytes = 64;

    /// <summary>
    /// Release notundaki imza satırı (1.9.5, kullanıcı kararı 2026-12-12: Release'te ayrı <c>.sig</c> dosyası yerine): <c>&lt;!--
    /// hashido-signature: &lt;base64, 88 karakter&gt; --&gt;</c>. GitHub Markdown yorumunu sayfada göstermez; API'nin <c>body</c>'sinde
    /// durur (hizmet ve tepsi o yanıtı zaten okuyor). <c>tools/sign-release.ps1</c> yazar.
    /// </summary>
    public const string NotePrefix = "<!-- hashido-signature: ", NoteSuffix = " -->";

    /// <summary>64 baytlık imzanın base64 uzunluğu.</summary>
    public const int NoteBase64Length = 88;

    /// <summary>
    /// Release notundan imza: "hashido-signature" notta TAM BİR KEZ geçmeli ve o satır (baştaki/sondaki boşluk hariç) tam olarak
    /// önek + 88 karakter base64 + sonek olmalı; çözülen 64 bayt. Yoksa, birden fazlaysa ya da biçim tutmazsa null (imzasız yayın).
    /// </summary>
    public static byte[]? FromReleaseNote(string? body)
    {
        const string marker = "hashido-signature";
        if (string.IsNullOrEmpty(body)) return null;
        int at = body.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0 || body.IndexOf(marker, at + 1, StringComparison.Ordinal) >= 0) return null;
        int start = at == 0 ? 0 : body.LastIndexOf('\n', at - 1) + 1;
        int end = body.IndexOf('\n', at);
        string line = body[start..(end < 0 ? body.Length : end)].Trim();
        if (line.Length != NotePrefix.Length + NoteBase64Length + NoteSuffix.Length
            || !line.StartsWith(NotePrefix, StringComparison.Ordinal) || !line.EndsWith(NoteSuffix, StringComparison.Ordinal)) return null;
        string b64 = line.Substring(NotePrefix.Length, NoteBase64Length);
        if (!b64.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')) return null;
        try
        {
            byte[] sig = Convert.FromBase64String(b64);
            return sig.Length == SignatureBytes ? sig : null;
        }
        catch (FormatException) { return null; }
    }

    // Açık anahtarlar: sıkıştırılmamış P-256 noktası (04‖X‖Y, 65 bayt) base64. Asıl anahtar geliştiricinin Windows anahtar deposunda,
    // yedeğin özel anahtarı yalnız çevrimdışı yedekte. Boşsa o anahtar yok sayılır (ikisi de boşsa hiçbir setup doğrulanmaz: sessiz yol
    // kapalı). Değerleri tools/release-key.ps1 üretir (2026-12-11, ProtectHigh, yedekler çevrimdışı); sign-release.ps1 bu satırları okur
    // (biçimi değiştirme). Anahtar değişirse tools/release-public-keys.txt ile birlikte.
    private const string PrimaryKey = "BE0LxxDWFkw5gL8BmdKtTwnrwEsPQcwvW0dd6Z64yn8qipMm7qOWBJCbM0bKTOmGvg+tvOYvUMvbgyQMzkvCCUQ=";
    private const string BackupKey = "BL0xVJklvIThledOckSqkFkvTZrOlfMfle+yqFaIfVg4FxIzVFcKaRI8LPmIP+Yf3XGbZQFxXb+OOr7BT73l66k=";

    /// <summary>Gömülü anahtarlar (base64 nokta; boş olanlar yok sayılır).</summary>
    public static IReadOnlyList<string> EmbeddedKeys { get; } = [PrimaryKey, BackupKey];

    /// <summary>Anahtarlardan en az biri geçerli mi (yoksa sessiz yol kapalı).</summary>
    public static bool HasKeys(IReadOnlyList<string> keys) => Keys(keys).Count > 0;

    /// <summary>
    /// <paramref name="file"/>'ın (baştan sonuna; konum sonda kalır) SHA-256'sı <paramref name="signature"/> ile anahtarlardan biriyle
    /// doğrulanıyor mu. İmza tam 64 bayt değilse, anahtar yoksa ya da herhangi bir hata olursa false.
    /// </summary>
    /// <param name="keys">Açık anahtarlar (base64 nokta): ürün <see cref="EmbeddedKeys"/>, testler kendi test anahtarını verir.</param>
    public static bool Verify(Stream file, ReadOnlySpan<byte> signature, IReadOnlyList<string> keys)
    {
        if (signature.Length != SignatureBytes) return false;
        byte[] hash;
        try
        {
            file.Position = 0;
            hash = SHA256.HashData(file);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or ObjectDisposedException) { return false; }
        foreach (var key in Keys(keys))
        {
            try
            {
                using var ecdsa = ECDsa.Create(key);
                if (ecdsa.VerifyHash(hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return true;
            }
            catch (CryptographicException) { }
        }
        return false;
    }

    private static List<ECParameters> Keys(IReadOnlyList<string> keys)
    {
        var list = new List<ECParameters>();
        foreach (string b64 in keys)
            if (Parse(b64) is { } p) list.Add(p);
        return list;
    }

    /// <summary>Base64 sıkıştırılmamış P-256 noktası → parametreler; biçimsizse null.</summary>
    internal static ECParameters? Parse(string base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        byte[] raw;
        try { raw = Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
        if (raw.Length != 65 || raw[0] != 0x04) return null;
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = raw[1..33], Y = raw[33..] },
        };
    }
}
