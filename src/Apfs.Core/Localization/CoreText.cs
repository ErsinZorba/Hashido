using System.Resources;
using Apfs.Localization;

namespace Apfs;

/// <summary>
/// Core ve Mount metinleri. <see cref="U"/>: kullanıcıya dönük (her arayüz dilinde), <see cref="T"/>: teknik (İngilizce ve
/// Türkçe). Değerler <c>string.Format</c> biçimindedir; anahtarların varlığını ve çevirilerin tutarlılığını ResourceTests denetler.
/// </summary>
public static class CoreText
{
    private static readonly ResourceManager UserResources = new("Apfs.Resources.User", typeof(CoreText).Assembly);
    private static readonly ResourceManager TechResources = new("Apfs.Resources.Tech", typeof(CoreText).Assembly);

    public static string U(string key, params object?[] args) => Languages.Format(UserResources, key, args);

    public static string T(string key, params object?[] args) => Remember(key, Languages.Format(TechResources, key, args));

    /// <summary>Teknik metni ve anahtarını bu iş parçacığının "son metni" yapar (<see cref="KeyOf"/>); metni olduğu gibi döndürür.
    /// Başka derlemenin teknik metin kataloğu (<c>WinText.T</c>) da bunu kullanır.</summary>
    public static string Remember(string key, string text)
    {
        _lastTechKey = key;
        _lastTechText = text;
        return text;
    }

    // Bu iş parçacığında T'nin son ürettiği metin ve anahtarı (1.9.2): hata kaydı metnin KENDİSİYSE anahtarını yakalar,
    // yüzlerce throw satırına dokunmadan raporlara sabit iç hata tanımlayıcısı (ör. "Omap.ObjectNotFound") girer.
    [ThreadStatic] private static string? _lastTechKey;
    [ThreadStatic] private static string? _lastTechText;

    /// <summary>
    /// <paramref name="text"/> bu iş parçacığında <see cref="T"/>'nin en son döndürdüğü dize nesnesinin KENDİSİYSE (aynı içerik
    /// yetmez) onun anahtarı, değilse null: arada başka bir T çağrısı olduysa ya da metin başka yoldan kurulduysa yanlış anahtar
    /// yerine hiç anahtar dönmez.
    /// </summary>
    public static string? KeyOf(string? text) => text is not null && ReferenceEquals(text, _lastTechText) ? _lastTechKey : null;
}
