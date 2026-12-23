using System.Globalization;
using System.Text;

namespace Apfs.Windows;

/// <summary>Dosyanın "internetten indi" işareti: tarayıcının NTFS'te yazdığı <c>Zone.Identifier</c> akışı.</summary>
public static class ZoneMark
{
    private const int Internet = 3, MaxSize = 4096;

    /// <summary>Dosya (ya da klasör) internetten ya da daha güvenilmez bir yerden geldiyse işaretin baytları; değilse null.</summary>
    public static byte[]? Read(string path)
    {
        try
        {
            using var stream = new FileStream(Path.TrimEndingDirectorySeparator(path) + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[MaxSize];
            int n = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            string text = Encoding.UTF8.GetString(data, 0, n);
            foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries))
                if (line.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out int zone))
                    // Sığmayan işaretin yalnız bölgesi taşınır
                    return zone < Internet ? null : n < MaxSize ? data[..n] : Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
