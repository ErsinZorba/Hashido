using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Images;

/// <summary>
/// Mac'in parolalı disk görüntülerinin şifre katmanı ("encrcdsa", sürüm 2): DMG ve .sparseimage'da dosyanın başında, .sparsebundle'da ayrı
/// "token" dosyasında durur. Parola → PBKDF2-HMAC-SHA1 → sarma anahtarı (eskide 3DES, yenide AES-192) → veri anahtarı + blok anahtarı.
/// Her blok kendi başına AES-CBC; başlangıç değeri HMAC-SHA1(blok anahtarı, blok numarası).
/// </summary>
internal static class EncryptedImage
{
    /// <summary>Başlık, anahtar koruyucuların tanımları ve kendileri bundan küçük bir alanda durur (Mac hep 122 368 bayt ayırır).</summary>
    private const int MaxHeaderSize = 1 << 20;
    private const int ProtectorEntry = 20, MaxProtectors = 64, PassphraseSize = 616;
    /// <summary>Bugünkü Mac ~0,6 milyon yineleme kullanıyor; sınır, sahte başlığın programı dakikalarca oyalamasını önler.</summary>
    private const ulong MaxIterations = 10_000_000;
    private const uint AlgorithmAes = 0x80000001, AlgorithmHmacSha1 = 91, AlgorithmPbkdf2 = 103;
    private static readonly byte[] KeyTrailer = [(byte)'C', (byte)'K', (byte)'I', (byte)'E', 0];

    public static bool IsHeader(ReadOnlySpan<byte> head) => head.StartsWith("encrcdsa"u8);

    /// <summary>Sürüm 1 (Mac OS X 10.2–10.4): imza dosyanın sonunda.</summary>
    public static bool IsOldTrailer(ReadOnlySpan<byte> lastEightBytes) => lastEightBytes.SequenceEqual("cdsaencr"u8);

    /// <summary>Şifreli dosyanın içi. Başarılıysa dosya döndürülen aygıtındır.</summary>
    public static IBlockDevice Open(IBlockDevice file, Func<string?>? password)
    {
        var cipher = Unlock(file, password, out long dataOffset, out long length);
        try { return new EncryptedImageDevice(file, dataOffset, length, cipher); }
        catch
        {
            cipher.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Başlığı okur, parolayı sorar ve anahtarları açar. Sağlayıcı yoksa ya da null verirse <see cref="ApfsErrorCode.Encrypted"/>, parola tutmazsa
    /// <see cref="ApfsErrorCode.WrongPassword"/>.
    /// </summary>
    public static ImageCipher Unlock(IBlockDevice file, Func<string?>? password, out long dataOffset, out long length)
    {
        var header = new byte[(int)Math.Min(file.Length, MaxHeaderSize)];
        file.Read(0, header);
        uint version = Be.U32(header, 8), blockSize = Be.U32(header, 52), keyBits = Be.U32(header, 24), count = Be.U32(header, 72);
        ulong size = Be.U64(header, 56), offset = Be.U64(header, 64);
        if (version != 2 || Be.U32(header, 20) != AlgorithmAes || keyBits is not (128 or 256) || !IsCbc(Be.U32(header, 16)) || Be.U32(header, 12) != 16
            || Be.U32(header, 28) != AlgorithmHmacSha1 || Be.U32(header, 32) != 160)
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.Cipher", version, $"0x{Be.U32(header, 20):X}", keyBits));
        if (blockSize is < 512 or > 65536 || (blockSize & (blockSize - 1)) != 0 || count > MaxProtectors || size > long.MaxValue || offset > long.MaxValue) throw Corrupt("header");
        (dataOffset, length) = ((long)offset, (long)size);

        var protectors = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            var e = Bin.Slice(header, 76 + i * ProtectorEntry, ProtectorEntry);
            ulong at = Be.U64(e, 4), bytes = Be.U64(e, 12);
            if (Be.U32(e, 0) != 1) continue; // sertifika ya da anahtar kasası
            if (bytes < PassphraseSize || header.Length < PassphraseSize || at > (ulong)(header.Length - PassphraseSize)) throw Corrupt("key protector");
            protectors.Add(header.AsSpan((int)at, PassphraseSize).ToArray());
        }
        // Yanlış parolada hepsi denenir: düşmanca başlık dakikalarca hesaplatmasın (gerçekte bir parola kaydı olur)
        if (protectors.Sum(p => (decimal)Be.U64(p, 4)) > 2 * MaxIterations) throw Corrupt("key protector");
        if (protectors.Count == 0) throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.U("Image.NoPassphrase"));
        if (password?.Invoke() is not { } text) throw new ApfsException(ApfsErrorCode.Encrypted, CoreText.U("Image.Encrypted"));

        var secret = Encoding.UTF8.GetBytes(text);
        try
        {
            foreach (var protector in protectors)
            {
                if (Unwrap(protector, secret, (int)keyBits / 8 + 20) is not { } keys) continue;
                try { return new ImageCipher(keys.AsSpan(0, (int)keyBits / 8), keys.AsSpan((int)keyBits / 8), (int)blockSize); }
                finally { CryptographicOperations.ZeroMemory(keys); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
        throw new ApfsException(ApfsErrorCode.WrongPassword);
    }

    /// <summary>Koruyucuyu parolayla açar: veri anahtarı + blok anahtarı; parola tutmuyorsa null.</summary>
    private static byte[]? Unwrap(byte[] p, byte[] secret, int expected)
    {
        ulong iterations = Be.U64(p, 4);
        uint saltSize = Be.U32(p, 12), ivSize = Be.U32(p, 48), keyBits = Be.U32(p, 84), algorithm = Be.U32(p, 88), padding = Be.U32(p, 92), wrappedSize = Be.U32(p, 100);
        bool aes = algorithm == AlgorithmAes;
        // 17 ve 77: CSSM'in iki 3DES adı; dolgu 6 ve 7: PKCS#5 / PKCS#7 (aynı şey)
        if (Be.U32(p, 0) != AlgorithmPbkdf2 || !(aes ? keyBits is 128 or 192 or 256 : algorithm is 17 or 77 && keyBits == 192)
            || padding is not (6 or 7) || !IsCbc(Be.U32(p, 96)))
            throw new ApfsException(ApfsErrorCode.Unsupported, CoreText.T("Image.KeyWrap", Be.U32(p, 0), $"0x{algorithm:X}", keyBits));
        if (iterations is 0 or > MaxIterations || saltSize is 0 or > 32 || ivSize > 32 || wrappedSize is 0 or > 64 * 4) throw Corrupt("key protector");

        var key = Rfc2898DeriveBytes.Pbkdf2(secret, p.AsSpan(16, (int)saltSize), (int)iterations, HashAlgorithmName.SHA1, (int)keyBits / 8);
        byte[]? plain = null;
        try
        {
            using SymmetricAlgorithm cipher = aes ? Aes.Create() : TripleDES.Create();
            cipher.Key = key;
            var iv = new byte[aes ? 16 : 8]; // 8 baytlık değer AES'te sıfırla uzatılır
            p.AsSpan(52, Math.Min((int)ivSize, iv.Length)).CopyTo(iv);
            plain = cipher.DecryptCbc(p.AsSpan(104, (int)wrappedSize), iv, PaddingMode.PKCS7);
            return plain.Length == expected + KeyTrailer.Length && plain.AsSpan(expected).SequenceEqual(KeyTrailer) ? plain[..expected] : null;
        }
        catch (CryptographicException) { return null; } // dolgu tutmadı: parola yanlış
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>CSSM kipleri 4–6: CBC, 8 baytlık başlangıç değeriyle CBC, onun dolgulusu.</summary>
    private static bool IsCbc(uint mode) => mode is 4 or 5 or 6;

    private static ApfsException Corrupt(string what) => ApfsException.Corrupt(CoreText.T("Image.EncryptionInvalid", what));
}

/// <summary>Açılmış görüntü anahtarı: blokları numarasıyla çözer. Eşzamanlı kullanılabilir; atılınca anahtarlar sıfırlanır.</summary>
internal sealed class ImageCipher : IDisposable
{
    private readonly Aes _aes;
    private readonly byte[] _blockKey;
    private readonly Lock _lock = new();
    private bool _disposed;

    public int BlockSize { get; }

    public ImageCipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> blockKey, int blockSize)
    {
        _aes = Aes.Create();
        _aes.Key = key.ToArray();
        _blockKey = blockKey.ToArray();
        BlockSize = blockSize;
    }

    /// <summary>
    /// Art arda blokları yerinde çözer (uzunluk blok boyunun katı). Tamamı sıfır olan şifreli blok hiç yazılmamış yerdir (büyüyen
    /// görüntülerde dosyanın atlanmış kısmı): çöp değil sıfır verilir.
    /// </summary>
    public void Decrypt(Span<byte> data, uint firstBlock)
    {
        int blocks = data.Length / BlockSize;
        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            var plain = rented.AsSpan(0, data.Length);
            lock (_lock)
            {
                if (_disposed) throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Io.DeviceClosed"));
                // CBC'yi tek çağrıda: AES blokları ECB ile çözülür, sonra her biri kendinden önceki şifreli blokla (ilki başlangıç değeriyle) XOR'lanır
                _aes.DecryptEcb(data, plain, PaddingMode.None);
            }
            Span<byte> number = stackalloc byte[4], mac = stackalloc byte[HMACSHA1.HashSizeInBytes];
            for (int b = 0; b < blocks; b++)
            {
                var cipher = data.Slice(b * BlockSize, BlockSize);
                var output = plain.Slice(b * BlockSize, BlockSize);
                if (!cipher.ContainsAnyExcept((byte)0)) { output.Clear(); continue; }
                BinaryPrimitives.WriteUInt32BigEndian(number, firstBlock + (uint)b);
                HMACSHA1.HashData(_blockKey, number, mac);
                Xor(output[..16], mac);
                Xor(output[16..], cipher);
            }
            plain.CopyTo(data);
        }
        finally { ArrayPool<byte>.Shared.Return(rented, clearArray: false); }
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> with)
    {
        var t = MemoryMarshal.Cast<byte, ulong>(target);
        var w = MemoryMarshal.Cast<byte, ulong>(with[..target.Length]);
        for (int i = 0; i < t.Length; i++) t[i] ^= w[i];
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_blockKey);
            _aes.Dispose();
        }
    }
}

/// <summary>Şifreli DMG ya da .sparseimage'ın çözülmüş hâli: bloklar dosyada <c>dataOffset</c>'ten başlayarak 0'dan numaralıdır.</summary>
internal sealed class EncryptedImageDevice : IBlockDevice
{
    private readonly IBlockDevice _file;
    private readonly ImageCipher _cipher;
    private readonly long _dataOffset;

    public long Length { get; }
    public int SectorSize => 512;

    public EncryptedImageDevice(IBlockDevice file, long dataOffset, long length, ImageCipher cipher)
    {
        // Şifreli veri tam bloklardır; açık boy son blokta bitebilir
        long blocks = length / cipher.BlockSize + (length % cipher.BlockSize != 0 ? 1 : 0);
        if (blocks > uint.MaxValue || dataOffset > file.Length || blocks * cipher.BlockSize > file.Length - dataOffset)
            throw ApfsException.Corrupt(CoreText.T("Image.EncryptionInvalid", "data range"));
        _file = file;
        _cipher = cipher;
        _dataOffset = dataOffset;
        Length = length;
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
            throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsideDevice", offset, buffer.Length));
        ReadAligned(_cipher, offset, buffer, (at, data) => _file.Read(_dataOffset + at, data));
    }

    public delegate void Reader(long offset, Span<byte> buffer);

    /// <summary>Blok sınırlarına genişletip okur, çözer, istenen yeri verir. Hizalı istek doğrudan çağıranın belleğinde çözülür.</summary>
    public static void ReadAligned(ImageCipher cipher, long offset, Span<byte> buffer, Reader read)
    {
        if (buffer.IsEmpty) return;
        int size = cipher.BlockSize;
        long first = offset / size;
        int head = (int)(offset - first * size);
        if (head == 0 && buffer.Length % size == 0)
        {
            read(offset, buffer);
            cipher.Decrypt(buffer, (uint)first);
            return;
        }
        int length = checked((int)((offset + buffer.Length + size - 1) / size - first) * size);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var data = rented.AsSpan(0, length);
            read(first * size, data);
            cipher.Decrypt(data, (uint)first);
            data.Slice(head, buffer.Length).CopyTo(buffer);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public void Dispose()
    {
        _cipher.Dispose();
        _file.Dispose();
    }
}
