using System.Buffers.Binary;
using System.Text;
using Apfs.Util;

namespace Apfs.Volume;

/// <summary>
/// Windows'un ek veri akışları (ör. <c>Zone.Identifier</c>) ve DOS nitelikleri ↔ APFS xattr (1.9.4). Akış adı = xattr adı birebir
/// (macOS'un SMB'de yaptığı gibi; kullanıcı kararı). Sistemin xattr'ları (<c>com.apple.*</c>: decmpfs, kaynak çatalı,
/// karantina, Finder bilgisi) ve kendi nitelik xattr'ımız Windows'a akış olarak GÖSTERİLMEZ ve yazılamaz. Windows'ta yazılan akış
/// kayda gömülü saklanır (en çok <see cref="MaxEmbedded"/> bayt; macOS ve linux-apfs-rw aynı biçimde yazar: bayrak
/// XATTR_DATA_EMBEDDED, veri olduğu gibi). Ölçüm: surum194Plan P3.1.
/// </summary>
public static class WindowsStreams
{
    /// <summary>XATTR_MAX_EMBEDDED_SIZE: kayda gömülen en büyük değer (linux-apfs-rw 3805 baytı veri akışına koydu).</summary>
    public const int MaxEmbedded = 3804;

    /// <summary>xattr adının en çok UTF-8 baytı (macOS XATTR_MAXNAMELEN).</summary>
    public const int MaxNameBytes = 127;

    /// <summary>
    /// Windows'tan konan DOS niteliklerinin xattr'ı (değer: 4 bayt, küçük sonlu, <see cref="StoredMask"/> bitleri). Gizli nitelik
    /// burada değil, macOS'un kendi bayrağında (UF_HIDDEN). Hiç nitelik yoksa xattr yoktur.
    /// </summary>
    public const string AttributesXattr = "dev.zorba.hashido.dosattrib";

    public const uint ReadOnly = 0x1, System = 0x4;

    /// <summary>
    /// Saklanan DOS nitelikleri. Arşiv (0x20) SAKLANMAZ (kullanıcı kararı 2026-12-07): Windows'ta oluşan/kopyalanan hemen her dosyada açık
    /// olduğundan her dosyaya Mac'te görünen bir xattr ("@") eklerdi (ölçüldü: CopyFileEx 0x20 getiriyor).
    /// </summary>
    public const uint StoredMask = ReadOnly | System;

    private const string ApplePrefix = "com.apple.";

    /// <summary>
    /// Bu xattr Windows'a ek veri akışı olarak gösterilir mi: sistemin ya da bizim değil ve adı Windows'ta akış adı olabilir
    /// (boş değil, ≤ 127 bayt, denetim karakteri ve <c>\ / : * ? " &lt; &gt; |</c> yok, geçersiz UTF-8 değil).
    /// </summary>
    public static bool IsStream(string xattrName) => !IsReservedName(xattrName) && IsValidName(xattrName);

    /// <summary>
    /// Salt okunur sürücüde akış olarak gösterilir mi (kullanıcı 2026-12-08): <see cref="IsStream"/> ve ters alan adı biçiminde
    /// (<c>com.dropbox.attrs</c>, <c>org.x.y</c>: küçük harfli ilk etiket, en az iki nokta) DEĞİL. Mac uygulamalarının kendi xattr'ları
    /// salt okunurda gizli kalır: yoksa FAT32/exFAT'e kopyada Gezgin her dosyada "özellikleri olmadan kopyalansın mı?" sorar (1.9.3'te
    /// hiç sormuyordu). Windows'un yazdıkları (<c>Zone.Identifier</c>…) görünür; yazılabilir sürücüde hepsi gösterilir.
    /// </summary>
    public static bool IsShownReadOnly(string xattrName) => IsStream(xattrName) && !IsReverseDomain(xattrName);

    private static bool IsReverseDomain(string name)
    {
        int first = name.IndexOf('.');
        if (first < 2) return false;
        for (int i = 0; i < first; i++)
            if (name[i] is < 'a' or > 'z') return false;
        int second = name.IndexOf('.', first + 1);
        return second > first + 1;
    }

    /// <summary>Windows'tan bu adla akış yazılabilir mi (gösterilen akışlarla aynı kural).</summary>
    public static bool IsWritableName(string streamName) => IsStream(streamName);

    /// <summary>Sistemin (<c>com.apple.</c>) ya da bizim nitelik xattr'ımız: harf büyüklüğüne bakılmadan (Windows akış adları duyarsız).</summary>
    private static bool IsReservedName(string name) =>
        StartsWithAsciiFold(name, ApplePrefix) || (name.Length == AttributesXattr.Length && StartsWithAsciiFold(name, AttributesXattr));

    private static bool StartsWithAsciiFold(string s, string prefix)
    {
        if (s.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            char a = s[i], b = prefix[i];
            if (a is >= 'A' and <= 'Z') a = (char)(a + 32);
            if (a != b) return false;
        }
        return true;
    }

    private static bool IsValidName(string name)
    {
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > MaxNameBytes) return false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c < 0x20 || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '�') return false;
            if (c is >= Bin.NameEscapeFirst and <= Bin.NameEscapeLast) return false;
            if (char.IsHighSurrogate(c) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) { i++; continue; }
            if (char.IsSurrogate(c)) return false; // yarım vekil çifti: UTF-8'e aynı baytlarla gidip dönmez
        }
        return true;
    }

    /// <summary>Nitelik xattr'ının değeri → saklanan bitler (kısa ya da bilinmeyen değer: 0).</summary>
    public static uint ParseAttributes(ReadOnlySpan<byte> data) =>
        data.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data) & StoredMask : 0;

    public static byte[] EncodeAttributes(uint attributes)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, attributes & StoredMask);
        return b;
    }

    /// <summary>
    /// Windows'un istediği akış adının xattr'ı: önce birebir, yoksa harf büyüklüğüne bakmadan (NTFS'te akış adları duyarsız) tek
    /// eşleşen. Yalnız gösterilen xattr'lar aranır (<paramref name="shown"/>; verilmezse <see cref="IsStream"/>); yoksa null.
    /// </summary>
    public static string? Find(IEnumerable<string> xattrNames, string streamName, Func<string, bool>? shown = null)
    {
        shown ??= IsStream;
        string? folded = null;
        int foldedCount = 0;
        string key = ApfsNames.FoldKey(streamName);
        foreach (var n in xattrNames)
        {
            if (!shown(n)) continue;
            if (string.Equals(n, streamName, StringComparison.Ordinal)) return n;
            if (ApfsNames.FoldKey(n) == key) { folded = n; foldedCount++; }
        }
        return foldedCount == 1 ? folded : null;
    }

    /// <summary>
    /// Bu adla yeni akış oluşturmak var olan bir akışla çakışır mı: birebir ya da harf büyüklüğüne bakmadan eşleşen gösterilen xattr varsa
    /// (Mac'te yalnız harf büyüklüğüyle ayrılan iki xattr varken üçüncü bir biçim oluşturulmaz).
    /// </summary>
    public static bool Collides(IEnumerable<string> xattrNames, string streamName)
    {
        string key = ApfsNames.FoldKey(streamName);
        return xattrNames.Any(n => IsStream(n) && ApfsNames.FoldKey(n) == key);
    }
}
