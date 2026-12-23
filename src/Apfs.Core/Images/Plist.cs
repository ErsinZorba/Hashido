using System.Globalization;
using System.Xml;

namespace Apfs.Images;

/// <summary>
/// Apple'ın XML özellik listesi (plist): DMG'nin içindekiler tablosu ve sparsebundle'ın Info.plist'i. Dosya güvenilmez: DTD ve dış kaynak
/// işlenmez, boy ve derinlik sınırlıdır. Değerler: metin, tam sayı (long), doğru/yanlış, veri (byte[]), dizi, sözlük; tarih ve ondalık metin kalır.
/// </summary>
internal static class Plist
{
    private const int MaxDepth = 32;

    /// <summary>Kök sözlük. Geçersiz XML, başka kök ya da bozuk değer → <see cref="ApfsErrorCode.Corrupt"/>.</summary>
    public static Dictionary<string, object> Parse(byte[] xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = xml.Length + 1L,
            IgnoreComments = true, IgnoreWhitespace = true, IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(xml, writable: false), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "plist" || reader.IsEmptyElement) throw Corrupt("root");
            reader.Read();
            return reader.NodeType == XmlNodeType.Element && Value(reader, 0) is Dictionary<string, object> root ? root : throw Corrupt("root");
        }
        catch (Exception e) when (e is XmlException or FormatException or OverflowException) { throw Corrupt(e.Message, e); }
    }

    /// <summary>Okuyucunun üzerinde durduğu öğenin değeri; dönüşte okuyucu öğenin ardındadır.</summary>
    private static object Value(XmlReader reader, int depth)
    {
        if (depth > MaxDepth) throw Corrupt("depth");
        switch (reader.Name)
        {
            case "dict":
                var dictionary = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var _ in Children(reader))
                {
                    if (reader.Name != "key") throw Corrupt("dict");
                    string key = reader.ReadElementContentAsString();
                    if (reader.NodeType != XmlNodeType.Element) throw Corrupt("dict");
                    dictionary[key] = Value(reader, depth + 1);
                }
                return dictionary;
            case "array":
                var array = new List<object>();
                foreach (var _ in Children(reader)) array.Add(Value(reader, depth + 1));
                return array;
            case "data": return Convert.FromBase64String(reader.ReadElementContentAsString());
            case "integer": return long.Parse(reader.ReadElementContentAsString().Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            case "true": reader.Skip(); return true;
            case "false": reader.Skip(); return false;
            default: return reader.ReadElementContentAsString();
        }
    }

    /// <summary>Öğenin alt öğelerinde sırayla durur (her adımda çağıran öğeyi tüketmelidir), sonunda kapanışını geçer.</summary>
    private static IEnumerable<int> Children(XmlReader reader)
    {
        bool empty = reader.IsEmptyElement;
        reader.Read();
        if (empty) yield break;
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element) throw Corrupt("content");
            yield return 0;
        }
        reader.Read();
    }

    private static ApfsException Corrupt(string what, Exception? inner = null) => new(ApfsErrorCode.Corrupt, CoreText.T("Image.PlistInvalid", what), inner);
}
