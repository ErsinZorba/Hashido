using Apfs.IO;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Images;

/// <summary>
/// Mac'in paket görüntüsü (.sparsebundle): bir klasör; <c>Info.plist</c> boyları, <c>bands\</c> onaltılık adlı bant dosyalarını tutar. Ağ diskindeki
/// Time Machine yedekleri de budur. Olmayan bant hiç yazılmamıştır, kısa bandın kalanı da: sıfır. Şifreliyse anahtar "token" dosyasındadır ve
/// blok numarası her bantta 0'dan başlar.
/// </summary>
internal sealed class SparseBundleDevice : IBlockDevice
{
    private const string BundleType = "com.apple.diskimage.sparsebundle";
    private const int MaxInfoSize = 1 << 20, MaxOpenBands = 64;

    private readonly string _bands;
    private readonly long _bandSize;
    private readonly ImageCipher? _cipher;
    private readonly Lock _lock = new();
    private readonly Dictionary<long, LinkedListNode<(long Band, SafeFileHandle Handle)>> _open = [];
    private readonly LinkedList<(long Band, SafeFileHandle Handle)> _recent = [];
    private bool _disposed;

    public long Length { get; }
    public int SectorSize => 512;

    private SparseBundleDevice(string bands, long length, long bandSize, ImageCipher? cipher)
    {
        _bands = bands;
        Length = length;
        _bandSize = bandSize;
        _cipher = cipher;
    }

    /// <exception cref="ApfsException">Klasöre bakmaya izin yok (<see cref="ApfsErrorCode.AccessDenied"/>): "paket değil" sanılmasın.</exception>
    public static bool IsBundle(string directory)
    {
        return Has("Info.plist") || Has("Info.bckup");

        bool Has(string name)
        {
            string file = Path.Combine(directory, name);
            try { return (File.GetAttributes(file) & FileAttributes.Directory) == 0; }
            catch (UnauthorizedAccessException e) { throw new ApfsException(ApfsErrorCode.AccessDenied, file, e); }
            catch (IOException) { return false; }
        }
    }

    public static SparseBundleDevice Open(string directory, Func<string?>? password)
    {
        var info = ReadInfo(directory);
        if (info.GetValueOrDefault("diskimage-bundle-type") as string != BundleType) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.BundleType"));
        // Yeni macOS'larda "mapped" klasörlü ikinci bir sürüm var (belgesiz, örneği yok): bantları eski kuralla okumak yanlış içerik verebilirdi
        if (info.GetValueOrDefault("bundle-backingstore-version") is not (null or 1L)) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.NewBundle"));
        if (info.GetValueOrDefault("size") is not long size || info.GetValueOrDefault("band-size") is not long bandSize
            || size <= 0 || size % 512 != 0 || bandSize <= 0 || bandSize % 512 != 0) throw Corrupt("Info.plist");
        string bands = Path.Combine(directory, "bands");
        if (!Directory.Exists(bands)) throw Corrupt("bands");

        ImageCipher? cipher = null;
        try
        {
            using var token = new FileImageDevice(Path.Combine(directory, "token"));
            if (token.Length > 0)
            {
                var head = new byte[Math.Min(token.Length, 8)];
                token.Read(0, head);
                if (!EncryptedImage.IsHeader(head)) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.OldEncryption"));
                cipher = EncryptedImage.Unlock(token, password, out _, out _);
            }
        }
        catch (ApfsException e) when (e.Code == ApfsErrorCode.NotFound) { } // token dosyası yok: şifresiz
        if (cipher is null || bandSize % cipher.BlockSize == 0 && bandSize / cipher.BlockSize <= uint.MaxValue) return new(bands, size, bandSize, cipher);
        cipher.Dispose();
        throw Corrupt("Info.plist");
    }

    /// <summary>Info.plist; okunamıyor ya da bozuksa Mac'in yanında tuttuğu kopyası (Info.bckup).</summary>
    private static Dictionary<string, object> ReadInfo(string directory)
    {
        try { return Read("Info.plist"); }
        catch (ApfsException first)
        {
            try { return Read("Info.bckup"); }
            catch (ApfsException) { throw first; }
        }

        Dictionary<string, object> Read(string name)
        {
            using var file = new FileImageDevice(Path.Combine(directory, name));
            if (file.Length > MaxInfoSize) throw Corrupt(name);
            var data = new byte[file.Length];
            file.Read(0, data);
            return Plist.Parse(data);
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
            throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsideDevice", offset, buffer.Length));
        while (!buffer.IsEmpty)
        {
            long band = offset / _bandSize, inside = offset % _bandSize;
            var part = buffer[..(int)Math.Min(buffer.Length, _bandSize - inside)];
            if (_cipher is null) ReadBand(band, inside, part);
            else EncryptedImageDevice.ReadAligned(_cipher, inside, part, (at, data) => ReadBand(band, at, data));
            offset += part.Length;
            buffer = buffer[part.Length..];
        }
    }

    /// <summary>Banttan okur; olmayan bant ve dosyanın bittiği yerden ötesi sıfırdır.</summary>
    private void ReadBand(long band, long inside, Span<byte> buffer)
    {
        while (true)
        {
            int done = 0;
            try
            {
                if (OpenBand(band) is { } handle)
                    while (done < buffer.Length)
                    {
                        int n = RandomAccess.Read(handle, buffer[done..], inside + done);
                        if (n <= 0) break;
                        done += n;
                    }
            }
            catch (ObjectDisposedException) when (!_disposed) { continue; } // tutamak o sırada listeden düştü: yeniden aç
            catch (ObjectDisposedException e) { throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Io.DeviceClosed"), e); }
            catch (UnauthorizedAccessException e) { throw new ApfsException(ApfsErrorCode.AccessDenied, e.Message, e); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { throw new ApfsException(ApfsErrorCode.IoError, e.Message, e); } // iptal: sürücüsü kalkmış (WinFsp, 995)
            if (_cipher is not null && done % _cipher.BlockSize != 0) throw Corrupt($"bands/{band:x}");
            buffer[done..].Clear();
            return;
        }
    }

    /// <summary>
    /// Bandın tutamağı; dosya yoksa null. En çok <see cref="MaxOpenBands"/> tutamak açık durur. "Dosya yok" yalnız bant klasörü yerindeyse
    /// boş yer demektir: ağ diski koptuğunda okunan yer sıfır sanılmasın.
    /// </summary>
    private SafeFileHandle? OpenBand(long band)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_open.TryGetValue(band, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                return node.Value.Handle;
            }
        }
        SafeFileHandle handle;
        try { handle = File.OpenHandle(Path.Combine(_bands, band.ToString("x", System.Globalization.CultureInfo.InvariantCulture)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) when (Directory.Exists(_bands)) { return null; }
        lock (_lock)
        {
            if (_disposed || _open.TryGetValue(band, out _))
            {
                // Başka bir okuma aynı bandı bu arada açtı (ya da görüntü kapandı): fazlasını kapat
                handle.Dispose();
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _open[band].Value.Handle;
            }
            _open[band] = _recent.AddFirst((band, handle));
            if (_recent.Count > MaxOpenBands)
            {
                var (oldest, unused) = _recent.Last!.Value;
                _recent.RemoveLast();
                _open.Remove(oldest);
                unused.Dispose();
            }
        }
        return handle;
    }

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Image.BundleInvalid", what));

    /// <summary>Açık bant tutamaklarını bırakır: sonraki okuma bandı yeniden açar (dosya yenisiyle değiştirilmiş ya da ağ bağlantısı yenilenmiş olabilir).</summary>
    public void CloseBands()
    {
        lock (_lock)
        {
            foreach (var (_, handle) in _recent) handle.Dispose(); // o sırada okuyan iş parçacığı yeniden açar
            _recent.Clear();
            _open.Clear();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseBands();
        }
        _cipher?.Dispose();
    }
}
