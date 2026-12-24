using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Apfs.IO;

/// <summary>
/// Disk görüntüsü dosyası. Dosya yalnızca okuma izniyle açılır. Fiziksel disk gibi başka süreçler görüntüye yazabilir
/// (hizmetin "disk içeriği değişti" denetimi bununla sınanır).
/// </summary>
public sealed class FileImageDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly string _path;

    public FileImageDevice(string path)
    {
        if (Directory.Exists(path))
            throw new ApfsException(ApfsErrorCode.InvalidArgument, CoreText.T("Io.PathIsDirectory", path));
        try
        {
            _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException e) { throw new ApfsException(ApfsErrorCode.NotFound, path, e); }
        catch (DirectoryNotFoundException e) { throw new ApfsException(ApfsErrorCode.NotFound, path, e); }
        catch (UnauthorizedAccessException e) { throw new ApfsException(ApfsErrorCode.AccessDenied, path, e); }
        catch (IOException e) { throw new ApfsException(ApfsErrorCode.IoError, e.Message, e); }
        _path = Path.GetFullPath(path);
        Length = RandomAccess.GetLength(_handle);
    }

    public long Length { get; }
    public int SectorSize => 512;

    public void Read(long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > Length - buffer.Length)
            throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsideDevice", offset, buffer.Length));
        int done = 0;
        try
        {
            while (done < buffer.Length)
            {
                int n = RandomAccess.Read(_handle, buffer[done..], offset + done);
                if (n <= 0) throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Io.UnexpectedEof"));
                done += n;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { throw new ApfsException(ApfsErrorCode.IoError, e.Message, e); } // iptal: sürücüsü kalkmış (WinFsp, 995)
        catch (ObjectDisposedException e) { throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Io.DeviceClosed"), e); }
    }

    /// <summary>Dosyanın o anki boyu ve son yazılma zamanı (açık tutamaktan: yerine başka dosya konduysa okunan yine eskisidir).</summary>
    internal void AppendStamp(System.Security.Cryptography.IncrementalHash hash)
    {
        try
        {
            hash.AppendData(BitConverter.GetBytes(RandomAccess.GetLength(_handle)));
            hash.AppendData(BitConverter.GetBytes(File.GetLastWriteTimeUtc(_handle).Ticks));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { throw new ApfsException(ApfsErrorCode.IoError, e.Message, e); }
        catch (ObjectDisposedException e) { throw new ApfsException(ApfsErrorCode.IoError, CoreText.T("Io.DeviceClosed"), e); }
    }

    /// <summary>
    /// Yolda şimdi duran dosya bu tutamağınki mi (boy ve tarih)? Silinen dosyanın adı hemen boşalır, yerine başkası konabilir; tutamak eskisini okumayı sürdürür.
    /// </summary>
    /// <returns>Yoldaki dosya başka ya da bu tutamak artık yanıt vermiyor (diski çekildi): false.</returns>
    /// <exception cref="ApfsException">Yoldaki dosya açılamadı (yok, izin yok, başka program yazıyor).</exception>
    internal bool IsFileAtPath()
    {
        using var now = new FileImageDevice(_path);
        try { return RandomAccess.GetLength(_handle) == now.Length && File.GetLastWriteTimeUtc(_handle) == File.GetLastWriteTimeUtc(now._handle) && IsAlive(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException) { return false; }
    }

    /// <summary>
    /// Dosya sistemi bu tutamağı hâlâ tanıyor mu? Diski çekilip takılınca Windows ölü tutamağın boyunu, tarihini ve okunmuş yerlerini önbellekten yanıtlamayı
    /// sürdürür (1.9.9, gerçek diskte görüldü); tutamaktan yeniden açmak ise hep dosya sistemine gider.
    /// </summary>
    private bool IsAlive()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var again = ReOpenFile(_handle, GenericRead, FileShare.ReadWrite | FileShare.Delete, 0);
        return !again.IsInvalid;
    }

    private const uint GenericRead = 0x80000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, FileShare share, uint flags);

    public void Dispose() => _handle.Dispose();
}
