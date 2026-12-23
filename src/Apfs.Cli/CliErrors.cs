using Apfs.Container;
using Apfs.Windows;

namespace Apfs.Cli;

/// <summary>Yalnız APFS'te çalışan komutların HFS+ bölümündeki anlaşılır reddi (1.9.7).</summary>
internal static class CliErrors
{
    public static ApfsException ApfsOnly(string command) => new(ApfsErrorCode.Unsupported, WinText.T("Cli.ApfsOnly", command));

    /// <summary>Komutun kaynağındaki APFS kapsayıcısı; seçilen bölüm HFS+ ise <see cref="ApfsOnly"/>.</summary>
    public static ApfsContainer OpenApfs(CliOptions o, string command)
    {
        var opened = SourceOpener.OpenVolumes(o.Require(0, WinText.T("Cli.ArgSource")), o.Partition, Passwords.ForImage(o));
        if (opened.Container is { } container) return container;
        opened.Dispose();
        throw ApfsOnly(command);
    }
}
