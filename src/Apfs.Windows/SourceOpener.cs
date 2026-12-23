using System.Text.RegularExpressions;
using Apfs.Container;
using Apfs.Hfs;
using Apfs.Images;
using Apfs.IO;
using Apfs.Partitions;

namespace Apfs.Windows;

/// <summary>Kaynağın seçilen bölümü (1.9.7): APFS kapsayıcısı ya da HFS+ birimi (ikisinden tam biri).</summary>
public sealed class OpenedSource(ApfsContainer? container, HfsVolume? hfs) : IDisposable
{
    public ApfsContainer? Container { get; } = container;
    public HfsVolume? Hfs { get; } = hfs;

    public void Dispose()
    {
        Container?.Dispose();
        Hfs?.Dispose();
    }
}

/// <summary>Kullanıcının verdiği kaynağı (görüntü dosyası veya fiziksel disk) açıp APFS kapsayıcısına ya da HFS+ birimine ulaştırır.</summary>
public static partial class SourceOpener
{
    [GeneratedRegex(@"^(?:\\\\\.\\)?PhysicalDrive(\d{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex PhysicalDriveRegex();

    /// <summary>"\\.\PhysicalDrive2" veya "PhysicalDrive2" ise disk numarasını döndürür.</summary>
    public static int? ParsePhysicalDrive(string source)
    {
        var m = PhysicalDriveRegex().Match(source.Trim());
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    /// <summary>Fiziksel disk ya da disk görüntüsü (ham, DMG, .sparseimage, .sparsebundle). <paramref name="imagePassword"/> yalnız görüntünün
    /// kendisi parolalıysa sorulur. Görüntüyü burada açan, dosyanın içeriğini kendi hesabıyla ayrıştırır: SYSTEM hizmeti bu yolu kullanmaz.</summary>
    public static IBlockDevice OpenDevice(string source, Func<string?>? imagePassword = null) =>
        ParsePhysicalDrive(source) is int n ? new RawDiskDevice(n) : DiskImage.Open(source, imagePassword);

    /// <summary>
    /// Kaynağın <paramref name="partitionIndex"/>. Mac bölümünü açar (1.9.7): önce APFS bölümleri, sonra HFS+ bölümleri sayılır — HFS+
    /// bölümü APFS bölümlerinin numarasını kaydırmaz (<see cref="OpenContainer(IBlockDevice, int, bool)"/> ve yazma aynı sırayı kullanır).
    /// </summary>
    public static OpenedSource OpenVolumes(string source, int partitionIndex = 0, Func<string?>? imagePassword = null)
    {
        var device = OpenDevice(source, imagePassword);
        try
        {
            var survey = PartitionLocator.Survey(device);
            int hfs = partitionIndex - survey.Apfs.Count;
            if (partitionIndex < 0 || hfs < 0 || survey.Hfs.Count == 0)
                return new OpenedSource(OpenContainer(device, partitionIndex, ownsDevice: true), null);
            if (hfs >= survey.Hfs.Count)
                throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.T("Source.PartitionIndex", partitionIndex, survey.Apfs.Count + survey.Hfs.Count));
            return new OpenedSource(null, OpenHfs(device, survey.Hfs[hfs], ownsDevice: true));
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>Açık aygıttaki HFS+ bölümünün birimi. <paramref name="ownsDevice"/>=false ise aygıtı birim kapatmaz.</summary>
    public static HfsVolume OpenHfs(IBlockDevice device, HfsPartition p, bool ownsDevice) =>
        HfsVolume.Open(p.Offset == 0 && p.Length == device.Length ? device : new OffsetDevice(device, p.Offset, p.Length, ownsInner: ownsDevice), ownsDevice);

    /// <summary>Kaynaktaki <paramref name="partitionIndex"/>. APFS kapsayıcısını açar (varsayılan: ilki).</summary>
    public static ApfsContainer OpenContainer(string source, int partitionIndex = 0)
    {
        var device = OpenDevice(source);
        try
        {
            return OpenContainer(device, partitionIndex, ownsDevice: true);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>Açık bir aygıttaki <paramref name="partitionIndex"/>. APFS kapsayıcısı. ownsDevice=false ise aygıtı kapsayıcı kapatmaz.</summary>
    public static ApfsContainer OpenContainer(IBlockDevice device, int partitionIndex, bool ownsDevice)
    {
        var parts = PartitionLocator.FindApfsPartitions(device);
        if (parts.Count == 0)
            throw new ApfsException(ApfsErrorCode.NotApfs, WinText.T("Source.NoApfsPartition"));
        if (partitionIndex < 0 || partitionIndex >= parts.Count)
            throw new ApfsException(ApfsErrorCode.InvalidArgument, WinText.T("Source.PartitionIndex", partitionIndex, parts.Count));
        var p = parts[partitionIndex];
        var window = p.Offset == 0 && p.Length == device.Length ? device : new OffsetDevice(device, p.Offset, p.Length, ownsInner: ownsDevice);
        return ApfsContainer.Open(window, ownsDevice: ownsDevice || !ReferenceEquals(window, device), partitionOverlapsOther: p.OverlapsOther);
    }
}
