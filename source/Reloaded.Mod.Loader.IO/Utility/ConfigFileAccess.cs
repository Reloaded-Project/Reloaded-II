namespace Reloaded.Mod.Loader.IO.Utility;

/// <summary>
/// Per-path lock so that, within this process, reading a config file and replacing it with a newly saved
/// copy don't overlap. Otherwise a save can hit a sharing violation because a read has the file open,
/// or a read can open the file mid-replace.
/// Only the file open/read/move is done under the lock; JSON parsing and serialization happen outside it.
/// </summary>
internal static class ConfigFileAccess
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// Waits (up to one second) for exclusive access to the given config path. Dispose the result to release it.
    /// </summary>
    public static IDisposable Enter(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var entry = Rent(path);
        try
        {
            if (!entry.Semaphore.Wait(1000, token)) throw new IOException($"Timed out waiting for configuration IO: '{path}'.");
            return new Lease(path, entry);
        }
        catch { Return(path, entry); throw; }
    }

    /// <inheritdoc cref="Enter"/>
    public static async Task<IDisposable> EnterAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var entry = Rent(path);
        try
        {
            if (!await entry.Semaphore.WaitAsync(1000, token).ConfigureAwait(false))
                throw new IOException($"Timed out waiting for configuration IO: '{path}'.");
            return new Lease(path, entry);
        }
        catch { Return(path, entry); throw; }
    }

    private static Entry Rent(string path)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(path, out var entry)) Entries[path] = entry = new Entry();
            entry.Users++;
            return entry;
        }
    }

    private static void Return(string path, Entry entry)
    {
        lock (Gate)
        {
            if (--entry.Users != 0) return;
            Entries.Remove(path);
            entry.Semaphore.Dispose();
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class Lease : IDisposable
    {
        private readonly string _path;
        private Entry _entry;
        public Lease(string path, Entry entry) { _path = path; _entry = entry; }
        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry == null) return;
            entry.Semaphore.Release();
            Return(_path, entry);
        }
    }
}
