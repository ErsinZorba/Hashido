using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Apfs.Windows.Ipc;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Windows.Tray;

/// <summary>
/// Gezgin'in "Birlikte aç"ı her dosya için tepsiyi yeniden başlatır (<c>--open-image &lt;yol&gt;</c>, 1.9.8); ikinci örnek yolları çalışan örneğe bu kanaldan verip
/// çıkar. Kanal yalnız aynı kullanıcıya açık (<see cref="PipeOptions.CurrentUserOnly"/>, iki yönde de denetlenir) ve oturuma özgüdür.
/// </summary>
public sealed class ImageInbox : IDisposable
{
    public const string Argument = "--open-image";

    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _stop = new();

    private static string Name
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return $"Hashido.Images.{self.SessionId}" + (PipeProtocol.PipeName == PipeProtocol.DefaultPipeName ? "" : "." + PipeProtocol.PipeName);
        }
    }

    /// <summary>Komut satırındaki bütün <see cref="Argument"/> değerleri.</summary>
    public static IReadOnlyList<string> Paths(string[] args) =>
        [.. args.Select((a, i) => a == Argument && i + 1 < args.Length ? args[i + 1] : null).OfType<string>().Where(p => p.Length > 0)];

    /// <param name="received">Gelen yol (herhangi bir iş parçacığında).</param>
    public ImageInbox(Action<string> received) => _ = Task.Run(() => ListenAsync(Name, received, _stop.Token));

    private static async Task ListenAsync(string name, Action<string> received, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(ReadLimit);
                if (await PipeProtocol.ReadLineAsync(server, limit.Token) is not { } line) continue;
                var paths = JsonSerializer.Deserialize<string[]>(line, PipeProtocol.Json) ?? [];
                foreach (string path in paths.Where(p => !string.IsNullOrEmpty(p))) received(path);
                await PipeProtocol.WriteLineAsync(server, true, limit.Token); // gönderen, tepsi aldıktan sonra çıksın
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                ServiceLog.Write(WinText.T("Image.LogInbox", e.Message));
                try { await Task.Delay(TimeSpan.FromSeconds(1), stop); } catch (OperationCanceledException) { }
            }
        }
    }

    /// <summary>Yolları çalışan tepsiye verir; tepsi yeni açılıyorsa <paramref name="limit"/> kadar bekler. Verilemediyse false.</summary>
    public static async Task<bool> SendAsync(IReadOnlyList<string> paths, TimeSpan limit)
    {
        try
        {
            using var cts = new CancellationTokenSource(limit);
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(cts.Token);
            // Öne gelme hakkı kullanıcının başlattığı bu süreçte: parola ya da hata penceresi arkada kalmasın diye tepsiye devredilir
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid)) AllowSetForegroundWindow(pid);
            await PipeProtocol.WriteLineAsync(client, paths, cts.Token);
            return await PipeProtocol.ReadLineAsync(client, cts.Token) is not null;
        }
        catch (Exception e) when (PipeProtocol.IsChannelFailure(e)) { return false; }
    }

    public void Dispose() => _stop.Cancel();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
