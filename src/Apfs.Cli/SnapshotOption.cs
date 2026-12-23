using System.Globalization;
using Apfs.Util;
using Apfs.Volume;
using Apfs.Windows;

namespace Apfs.Cli;

/// <summary><c>--snapshot &lt;ad|sıra&gt;</c> (1.9.8): <c>ls</c>, <c>extract</c> ve <c>mount</c> birimin canlı hâli yerine bir anlık görüntüsüyle çalışır.</summary>
internal static class SnapshotOption
{
    /// <summary>
    /// Seçenek verilmediyse birimin kendisi; verildiyse anlık görüntüsü (atılınca birim de atılır). Bulunamazsa ya da açılamazsa birim
    /// burada atılır. Tam ad önce gelir, sonra <c>info</c>'nun yazdığı sıra (0'dan).
    /// </summary>
    public static IFileVolume Apply(IFileVolume volume, CliOptions o)
    {
        if (o.Snapshot is not { } wanted) return volume;
        try
        {
            if (volume is not ApfsVolume v) throw CliErrors.ApfsOnly("--snapshot");
            var found = v.Snapshots.FirstOrDefault(s => string.Equals(s.Name, wanted, StringComparison.Ordinal));
            if (found is null && int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out int i) && i < v.Snapshots.Count)
                found = v.Snapshots[i];
            if (found is null) throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.T("Cli.NoSuchSnapshot", wanted, v.Snapshots.Count));
            return v.OpenSnapshot(found, ownsThis: true);
        }
        catch
        {
            volume.Dispose();
            throw;
        }
    }

    /// <summary><c>info</c>: sayı, uyarılar ve her anlık görüntünün sırası, zamanı, adı.</summary>
    public static void Print(ApfsVolume v)
    {
        foreach (var w in v.SnapshotWarnings) Console.WriteLine(WinText.T("Cli.Warning", w));
        if (v.Snapshots.Count == 0) return;
        Console.WriteLine(WinText.T("Cli.InfoSnapshots", v.Snapshots.Count));
        for (int i = 0; i < v.Snapshots.Count; i++)
        {
            var s = v.Snapshots[i];
            Console.WriteLine($"    [{i}] {Inode.ToDateTime(s.CreateTimeNs).ToLocalTime():yyyy-MM-dd HH:mm:ss}  {TextSafety.ForDisplay(s.Name)}");
        }
    }
}
