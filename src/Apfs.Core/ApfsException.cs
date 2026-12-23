namespace Apfs;

/// <summary>Kullanıcıya gösterilebilecek hata türleri. Mesajlar Türkçe ve teknik olmayan dildedir.</summary>
public enum ApfsErrorCode
{
    NotApfs,
    NoValidCheckpoint,
    Corrupt,
    ChecksumMismatch,
    Unsupported,
    Encrypted,
    NotFound,
    IoError,
    AccessDenied,
    InvalidArgument,
    WrongPassword,
    DiskFull,
    AlreadyExists,
    DirectoryNotEmpty,
    /// <summary>Ad 255 UTF-16 birimini aşıyor (1.9.6: Windows'un ve macOS'un sınırı; 1.9.5'e dek UTF-8'de 255 bayttı). Sıradan hata:
    /// sürücü "dosya adı çok uzun" der, bildirim yok.</summary>
    NameTooLong,
    /// <summary>Ad bu sürücüde yazılamaz (1.9.1: geçersiz Mac adlarının kaçış aralığından karakter). Sıradan hata: sürücü
    /// "dosya adı geçersiz" der (STATUS_OBJECT_NAME_INVALID), bildirim yok.</summary>
    InvalidName,
    /// <summary>Değer bu sürücüde saklanamayacak kadar büyük (1.9.4: Windows'tan yazılan ek veri akışı en çok 3 804 bayt). Sıradan
    /// hata: sürücü STATUS_FILE_TOO_LARGE der, bildirim yok.</summary>
    TooLarge,
}

public sealed class ApfsException : Exception
{
    public ApfsErrorCode Code { get; }
    public string? Detail { get; }

    /// <summary>
    /// Ayrıntı metninin kaynak anahtarı (ör. "Omap.ObjectNotFound"; 1.9.2): ayrıntı <c>CoreText.T</c>'nin az önce ürettiği
    /// metnin kendisiyse; başka yoldan kurulmuşsa null. Rapora iletinin yerine yalnız bu gider (ad ya da içerik taşımaz).
    /// </summary>
    public string? DetailKey { get; }

    /// <summary>
    /// Hata Windows'tan geldiyse yerel hata numarası (Win32, ör. 1167 = aygıt bağlı değil; 1.9.6): ham disk G/Ç'si doldurur.
    /// Rapora <c>code</c> olarak "Win&lt;numara&gt;" gider (iletisi değil); yoksa null.
    /// </summary>
    public int? NativeError { get; init; }

    public ApfsException(ApfsErrorCode code, string? detail = null, Exception? inner = null)
        : base(Describe(code, detail), inner)
    {
        Code = code;
        Detail = detail;
        DetailKey = CoreText.KeyOf(detail);
    }

    public static string Describe(ApfsErrorCode code, string? detail) => code switch
    {
        ApfsErrorCode.NotApfs => CoreText.U("Error.NotApfs") + Suffix(detail),
        ApfsErrorCode.NoValidCheckpoint =>
            CoreText.U("Error.NoValidCheckpoint") + Suffix(detail),
        ApfsErrorCode.Corrupt =>
            CoreText.U("Error.Corrupt") + Suffix(detail),
        ApfsErrorCode.ChecksumMismatch =>
            CoreText.U("Error.ChecksumMismatch") + Suffix(detail),
        ApfsErrorCode.Unsupported => CoreText.U("Error.Unsupported") + Suffix(detail),
        ApfsErrorCode.Encrypted => CoreText.U("Error.Encrypted") + Suffix(detail),
        ApfsErrorCode.NotFound => CoreText.U("Error.NotFound") + Suffix(detail),
        ApfsErrorCode.IoError => CoreText.U("Error.IoError") + Suffix(detail),
        ApfsErrorCode.AccessDenied => CoreText.U("Error.AccessDenied") + Suffix(detail),
        ApfsErrorCode.InvalidArgument => CoreText.U("Error.InvalidArgument") + Suffix(detail),
        ApfsErrorCode.WrongPassword => CoreText.U("Error.WrongPassword") + Suffix(detail),
        ApfsErrorCode.DiskFull => CoreText.U("Error.DiskFull") + Suffix(detail),
        ApfsErrorCode.AlreadyExists => CoreText.U("Error.AlreadyExists") + Suffix(detail),
        ApfsErrorCode.DirectoryNotEmpty => CoreText.U("Error.DirectoryNotEmpty") + Suffix(detail),
        ApfsErrorCode.NameTooLong => CoreText.U("Error.InvalidArgument") + Suffix(detail),
        ApfsErrorCode.InvalidName => CoreText.U("Error.InvalidArgument") + Suffix(detail),
        ApfsErrorCode.TooLarge => CoreText.U("Error.InvalidArgument") + Suffix(detail),
        _ => CoreText.U("Error.Unknown") + Suffix(detail),
    };

    private static string Suffix(string? detail) => string.IsNullOrEmpty(detail) ? "" : $" ({detail})";

    internal static ApfsException Corrupt(string detail) => new(ApfsErrorCode.Corrupt, detail);

    /// <summary>Dosyanın içeriği diskte değil, yalnız bulutta (iCloud Drive ve benzerleri): boş ya da sıfır dolu içerik yerine hata.</summary>
    internal static ApfsException ContentNotOnDisk() => new(ApfsErrorCode.Unsupported, CoreText.U("Volume.ContentNotOnDisk"));
}
