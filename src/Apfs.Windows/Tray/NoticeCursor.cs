using System.Globalization;

namespace Apfs.Windows.Tray;

/// <summary>
/// Tepsinin gördüğü son hizmet bildirimi (1.9.4): hizmet çalışmasının kimliği (<see cref="Ipc.StatusResponse.Instance"/>) ve o çalışmadaki
/// son bildirim kimliği. Kayıtta "kimlik|numara" metni (<see cref="UserSettings.NoticeCursor"/>).
/// </summary>
public sealed record NoticeCursor(string Instance, long LastId)
{
    public override string ToString() => Instance + "|" + LastId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Kayıttaki metin; yoksa ya da bozuksa null (tepsi o zaman yalnız son dakikaların bildirimlerini gösterir).</summary>
    public static NoticeCursor? Parse(string? text)
    {
        int bar = text?.LastIndexOf('|') ?? -1;
        if (bar <= 0) return null;
        return long.TryParse(text![(bar + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out long id)
            ? new NoticeCursor(text[..bar], id) : null;
    }
}
