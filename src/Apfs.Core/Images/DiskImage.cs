using System.Security.Cryptography;
using Apfs.IO;

namespace Apfs.Images;

/// <summary>
/// Disk görüntüsünü biçimine göre açar: DMG (UDIF), .sparseimage, .sparsebundle, bunların parolalıları ve ham görüntü. Biçim uzantıdan değil
/// içerikten tanınır. Sonuç diskin kendisidir (bölüm tablosuyla); hiçbiri yazılamaz.
/// </summary>
public static class DiskImage
{
    /// <param name="path">Görüntü dosyası ya da .sparsebundle klasörü.</param>
    /// <param name="password">Yalnız görüntünün kendisi parolalıysa çağrılır; null döndürürse <see cref="ApfsErrorCode.Encrypted"/>.</param>
    public static IBlockDevice Open(string path, Func<string?>? password = null) => OpenSource(path, password).Device;

    /// <summary><see cref="Open"/>, içeriğin sonradan değişip değişmediğini izlemek için gerekenlerle (<see cref="WatchedImage"/>).</summary>
    public static ImageSource OpenSource(string path, Func<string?>? password = null)
    {
        if (Directory.Exists(path))
        {
            if (!SparseBundleDevice.IsBundle(path)) throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.U("Image.NotBundle"));
            var bundle = SparseBundleDevice.Open(path, password);
            return new ImageSource(bundle, MayChange: true, _ => bundle.CloseBands());
        }
        var file = new FileImageDevice(path);
        IBlockDevice device = file;
        try
        {
            var head = new byte[(int)Math.Min(device.Length, 8)];
            device.Read(0, head);
            if (EncryptedImage.IsHeader(head))
            {
                device = EncryptedImage.Open(device, password);
                head = new byte[(int)Math.Min(device.Length, 8)];
                device.Read(0, head);
            }
            else if (device.Length >= 8)
            {
                var last = new byte[8];
                device.Read(device.Length - 8, last);
                if (EncryptedImage.IsOldTrailer(last)) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.OldEncryption"));
            }
            if (device.Length >= UdifDevice.TrailerSize)
            {
                var trailer = new byte[UdifDevice.TrailerSize];
                device.Read(device.Length - trailer.Length, trailer);
                if (UdifDevice.IsTrailer(trailer)) return new ImageSource(device = UdifDevice.Open(device, trailer), MayChange: false, file.AppendStamp, file.IsFileAtPath);
            }
            if (SparseImageDevice.IsHeader(head))
            {
                var sparse = new SparseImageDevice(device);
                return new ImageSource(device = sparse, MayChange: true, sparse.AppendIndexes, file.IsFileAtPath);
            }
            if (head.AsSpan().StartsWith("shdw"u8)) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.Asif"));
            return new ImageSource(device, MayChange: true, _ => { }, file.IsFileAtPath);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }
}

/// <summary>Açılmış görüntü ve değişikliğini anlamanın yolu.</summary>
/// <param name="MayChange">Mac'in içine yazabildiği biçim (paket, büyüyen dosya, ham): açıkken başka bir bilgisayar yazıyor olabilir. DMG bir kez yazılır.</param>
/// <param name="Refresh">Dosyaya yeniden bakar: diskin kendisinden görülmeyen değişikliği (DMG'nin boyu ve tarihi, büyüyen dosyanın dizinleri) özete ekler.</param>
/// <param name="IsFileAtPath">Yolda şimdi duran dosya açık olanla aynı mı (<see cref="FileImageDevice.IsFileAtPath"/>); pakette null, onun dosyaları her bakışta yoldan yeniden açılır.</param>
public sealed record ImageSource(IBlockDevice Device, bool MayChange, Action<IncrementalHash> Refresh, Func<bool>? IsFileAtPath = null);
