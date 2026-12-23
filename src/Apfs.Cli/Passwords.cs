using Apfs.Volume;

namespace Apfs.Cli;

/// <summary>
/// Parolalı disk görüntüleri ve şifreli birimler için parola sağlayıcısı. Parola komut satırı argümanı olarak ALINMAZ (işlem listesinde
/// görünürdü): --password-prompt konsoldan yankısız okur, --password-stdin standart girdinin satırlarını kullanır. Görüntü parolalıysa ilk
/// satır onun, sonraki satır içindeki şifreli birimlerindir; değilse ilk satır birimlerindir.
/// </summary>
internal static class Passwords
{
    // Konsolun kod sayfasına (ör. 857) bırakılırsa Türkçe harfler bozulur: girdiyi açıkça UTF-8 oku (BOM varsa atlanır). Tek okuyucu:
    // ikincisi, birincinin önden okuduğu satırları göremezdi.
    private static readonly Lazy<StreamReader> Input = new(() =>
        new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false), detectEncodingFromByteOrderMarks: true));

    /// <summary>Şifreli birimlerin parolası.</summary>
    public static Func<VolumeLockInfo, string?>? FromOptions(CliOptions o)
    {
        if (o.Has("--password-stdin"))
        {
            string? line = ReadLine();
            return _ => line;
        }
        if (o.Has("--password-prompt"))
            return info => Prompt(WinText.T("Cli.VolumeEncrypted", info.Name, (info.Hint is null ? "" : WinText.T("Cli.PasswordHint", info.Hint))));
        return null;
    }

    /// <summary>Görüntünün kendi parolası; yalnız görüntü parolalıysa çağrılır (girdiden o zaman satır alınır).</summary>
    public static Func<string?>? ForImage(CliOptions o) =>
        o.Has("--password-stdin") ? ReadLine
        : o.Has("--password-prompt") ? () => Prompt(WinText.T("Cli.ImageEncrypted"))
        : null;

    private static string? ReadLine() => Input.Value.ReadLine()?.TrimEnd('\r');

    private static string? Prompt(string about)
    {
        Console.Error.WriteLine(about);
        Console.Error.Write(WinText.T("Cli.PasswordPrompt"));
        var chars = new List<char>();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Escape) { Console.Error.WriteLine(); return null; }
            if (k.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); continue; }
            if (!char.IsControl(k.KeyChar)) chars.Add(k.KeyChar);
        }
        Console.Error.WriteLine();
        var s = new string([.. chars]);
        chars.Clear();
        return s;
    }
}
