using System.Drawing;

namespace Apfs.Windows.Tray;

/// <summary>Bir ekran: çalışma alanı (görev çubuğu hariç, fiziksel piksel; soldaki ekranda X eksi) ve ölçeği (96 DPI = 1).</summary>
public readonly record struct ScreenArea(Rectangle Work, double Scale);

/// <summary>
/// Pencerenin açılacağı ekran ve yeri (1.9.9; saf hesap). Yer ve boy HEDEF ekranın ölçeğiyle hesaplanır: ekranların ölçeği ayrı olabilir (ör. %175
/// ana, %125 ikinci) ve pencerenin tutamağı ana ekranda kurulduğu için onun ölçeği hedefinki olmayabilir.
/// </summary>
public static class WindowPlace
{
    /// <summary>
    /// Pencere hangi ekranda açılır (kullanıcı 2026-12-24): ana pencere açık ve görünürse (simge durumunda değilken) onun ekranı, değilse imlecin
    /// ekranı, o da bilinmiyorsa ana ekran. null = o ekran yok ya da okunamadı.
    /// </summary>
    public static ScreenArea Pick(ScreenArea? main, bool mainShown, bool mainMinimized, ScreenArea? cursor, ScreenArea primary) =>
        (mainShown && !mainMinimized ? main : null) ?? cursor ?? primary;

    /// <summary>
    /// <paramref name="width"/> × <paramref name="height"/> (DIP) boyundaki pencerenin fiziksel yeri: <paramref name="over"/> alanının (sahip pencere ya da
    /// ekranın kendisi) ortası, ama ekranın çalışma alanının içinde; alandan büyükse sol üst köşesi görünür.
    /// </summary>
    public static Rectangle Center(double width, double height, Rectangle over, ScreenArea screen)
    {
        // WPF gibi yuvarlanır (yarım yukarı): boyu WPF'in verdiğinden 1 piksel ayrı çıkarsa pencere gösterildikten sonra oynar
        int w = (int)Math.Floor(width * screen.Scale + 0.5), h = (int)Math.Floor(height * screen.Scale + 0.5);
        var work = screen.Work;
        int x = Math.Clamp(over.Left + (over.Width - w) / 2, work.Left, Math.Max(work.Left, work.Right - w));
        int y = Math.Clamp(over.Top + (over.Height - h) / 2, work.Top, Math.Max(work.Top, work.Bottom - h));
        return new Rectangle(x, y, w, h);
    }
}
