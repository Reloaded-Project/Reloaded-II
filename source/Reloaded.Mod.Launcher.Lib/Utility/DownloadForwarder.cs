using System.IO.Pipes;
using System.Security.Cryptography;

namespace Reloaded.Mod.Launcher.Lib.Utility;

/// <summary>
/// Forwards one-click (r2:) downloads to an already running launcher instance.
/// </summary>
public static class DownloadForwarder
{
    private const string AcknowledgeMessage = "OK";
    private static bool _serverStarted;

    /// <summary>
    /// Name of the pipe. Unique per user & install folder.
    /// The protocol is registered on every boot, so downloads go to the last booted install.
    /// </summary>
    private static string PipeName
    {
        get
        {
            var folder = AppContext.BaseDirectory.TrimEnd('\\', '/').ToLowerInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{System.Environment.UserName}|{folder}")))[..16];
            return $"Reloaded-II.Launcher.{hash}";
        }
    }

    /// <summary>
    /// Tries to send a download URL to a running launcher instance.
    /// </summary>
    /// <returns>True if a running instance accepted the download, else false.</returns>
    public static bool TryForward(string downloadUrl)
    {
        try
        {
            // Connect to the running instance, if any.
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(500);

            // Send the URL.
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, false, 1024, leaveOpen: true);
            writer.WriteLine(downloadUrl);

            // Wait for the ACK.
            var readTask = reader.ReadLineAsync();
            return readTask.Wait(TimeSpan.FromSeconds(3)) && readTask.Result == AcknowledgeMessage;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts listening for download URLs forwarded by other launcher instances.
    /// </summary>
    /// <param name="onDownloadReceived">Executed for every received URL. Not called on the UI thread.</param>
    public static void StartServer(Action<string> onDownloadReceived)
    {
        if (_serverStarted)
            return;

        _serverStarted = true;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    // Open the pipe & wait for a client.
                    await using var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync().ConfigureAwait(false);

                    // Create readers.
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
                    await using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                    // Read the URL. Timeout, so a client that never sends doesn't block the pipe.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var url = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(url))
                        continue;

                    // Reply with ACK.
                    await writer.WriteLineAsync(AcknowledgeMessage).ConfigureAwait(false);

                    // Queue without waiting. Queueing waits on the UI thread, and the next click needs the pipe.
                    _ = Task.Run(() =>
                    {
                        try { onDownloadReceived(url); }
                        catch (Exception) { /* ignored */ }
                    });
                }
                catch (Exception)
                {
                    // Pipe busy, broken or owned by another instance. Retry after a delay.
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        });
    }
}
