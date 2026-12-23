using Apfs.IO;

namespace Apfs.Service;

/// <summary>Yalnız geliştirme modu (testler, <c>APFS_DEV_RECOVERY_BAD</c>): verilen yerleri okunamayan disk.</summary>
internal sealed class DevBadSectorDevice(IBlockDevice inner, IReadOnlyList<(long Offset, long Length)> bad) : IBlockDevice
{
    public long Length => inner.Length;
    public int SectorSize => inner.SectorSize;

    public void Read(long offset, Span<byte> buffer)
    {
        foreach (var (at, length) in bad)
            if (at < offset + buffer.Length && offset < at + length) throw new ApfsException(ApfsErrorCode.IoError, "APFS_DEV_RECOVERY_BAD") { NativeError = 23 };
        inner.Read(offset, buffer);
    }

    public void Dispose() => inner.Dispose();
}
