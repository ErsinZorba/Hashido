using Apfs.Volume;

namespace Apfs.Mount;

/// <summary>Windows yolunun birimde çözümü (iki sürücü de kullanır; her bileşen klasörün <see cref="WindowsNameMap"/>'iyle).</summary>
internal static class WindowsPath
{
    public static string[] Split(string fileName) => fileName.Split('\\', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Ek veri akışı (1.9.4, WinFsp NamedStreams): <c>\yol\dosya:akış</c> adını ana yola ve akış adına ayırır (akış yoksa null; ana
    /// akış <c>dosya::$DATA</c> da null). Akış türü (<c>:$DATA</c>) atılır; başka türü WinFsp iletmez. Mac adlarındaki ":" SFM ile
    /// U+F022 olarak gösterildiği için Windows'tan gelen yolda ":" yalnız akış ayracıdır.
    /// </summary>
    public static string SplitStream(string fileName, out string? stream)
    {
        int colon = fileName.IndexOf(':', fileName.LastIndexOf('\\') + 1);
        if (colon < 0) { stream = null; return fileName; }
        string s = fileName[(colon + 1)..];
        int type = s.IndexOf(':');
        if (type >= 0) s = s[..type];
        stream = s.Length == 0 ? null : s;
        return fileName[..colon];
    }

    /// <summary>
    /// Nesnenin Windows'a akış olarak gösterilen xattr'ları: (xattr adı, boy). <paramref name="shown"/>: hangi adların gösterildiği
    /// (verilmezse <see cref="WindowsStreams.IsStream"/>; salt okunur sürücü <see cref="WindowsStreams.IsShownReadOnly"/>).
    /// </summary>
    public static IEnumerable<(string Name, ulong Size)> Streams(IFileVolume volume, ulong id, Func<string, bool>? shown = null)
    {
        shown ??= WindowsStreams.IsStream;
        foreach (var (name, flags, data) in volume.ListXattrs(id))
        {
            if (!shown(name)) continue;
            if ((flags & ApfsVolume.XattrDataEmbedded) != 0) yield return (name, (ulong)data.Length);
            else if ((flags & ApfsVolume.XattrDataStream) != 0 && data.Length >= 16) yield return (name, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8)));
        }
    }

    /// <summary>Windows'un istediği akışın xattr adı (<see cref="WindowsStreams.Find"/>) ya da null.</summary>
    public static string? FindStream(IFileVolume volume, ulong id, string stream, Func<string, bool>? shown = null) =>
        WindowsStreams.Find(volume.ListXattrs(id).Select(x => x.Name), stream, shown);

    /// <summary>
    /// Yolu bileşen bileşen çözer (Mac adında "\" geçebileceği için yol bir bütün olarak bölünmez). <paramref name="shown"/>:
    /// bileşenlerin Windows'ta gösterilen adları; <paramref name="name"/>: son bileşenin Mac adı (kökte boş);
    /// <paramref name="canonical"/>: BÜTÜN bileşenler bugünkü yolla bulundu — false ise en az biri haritadan (tuhaf ad ya da tuhaf
    /// adlı klasörün altı; yazılabilir sürücüde dokunulmaz: harita yeniden kurulunca "~2" başka bir girdiye kayabilir, yazma yanlış
    /// yere giderdi — 1.9.1). Bulunamazsa ya da aradaki bileşen klasör değilse NotFound. <paramref name="start"/>: çözümün başladığı klasör
    /// (verilmezse kök; 1.9.8'in tarih klasörlerinde anlık görüntünün gösterdiği klasör).
    /// </summary>
    public static Inode Resolve(IFileVolume volume, IReadOnlyList<string> parts, out List<string> shown, out string name, out bool canonical,
        Inode? start = null)
    {
        var inode = start ?? volume.Root;
        shown = new List<string>(parts.Count);
        name = "";
        canonical = true;
        foreach (string part in parts)
        {
            if (!inode.IsDirectory) throw new ApfsException(ApfsErrorCode.NotFound, string.Join('\\', parts));
            var dir = volume.GetDirectory(inode.Id);
            var entry = WindowsNameMap.Find(dir, part, out bool found) ?? throw new ApfsException(ApfsErrorCode.NotFound, string.Join('\\', parts));
            canonical &= found;
            shown.Add(Shown(dir, entry, part));
            name = entry.Name;
            inode = volume.GetInode(entry, inode.Id);
        }
        return inode;
    }

    /// <summary>
    /// Bulunan girdinin WinFsp'ye "gerçek ad" olarak bildirilecek gösterilen adı. Sonu nokta/boşluk olan Mac adı SFM eşlemesiyle
    /// (U+F029/U+F028) gösterilir; ama <c>\\?\</c> yolu adı düz biçimiyle de isteyebilir ("son nokta."). WinFsp çekirdekteki adı
    /// gerçek adla yerinde değiştirir ve ikisi yalnız harf büyüklüğünde ayrılabilir: düz istenen adın sonuna eşlenmiş ad
    /// bildirilince açılış "ad geçersiz" (0x7B) alıyordu (oluşturulan ad aynı adla açılamıyor, taşınamıyordu). Sondaki eşlenmiş
    /// nokta/boşluklar istenen biçimde bırakılır.
    /// </summary>
    public static string Shown(DirectoryIndex dir, DirEntry entry, string requested)
    {
        string shown = WindowsNameMap.Display(dir, entry);
        if (shown.Length != requested.Length) return shown;
        char[]? c = null;
        for (int i = shown.Length - 1; i >= 0 && shown[i] is '' or ''; i--)
            if (requested[i] == (shown[i] == '' ? ' ' : '.')) (c ??= shown.ToCharArray())[i] = requested[i];
        return c is null ? shown : new string(c);
    }

    /// <summary>
    /// Klasörde ek alarak gösterilen ad varsa günlüğe BİR kez (sürücü başına; <paramref name="logged"/> bayrağı) yazılacak ileti,
    /// yoksa null.
    /// </summary>
    public static string? SuffixedNotice(DirectoryIndex dir, ref int logged)
    {
        if (Volatile.Read(ref logged) != 0) return null;
        var map = WindowsNameMap.Of(dir);
        if (map.SuffixedCount == 0 || Interlocked.Exchange(ref logged, 1) != 0) return null;
        return CoreText.T("Fs.NamesSuffixed", map.SuffixedCount, map.FirstSuffixed!);
    }
}
