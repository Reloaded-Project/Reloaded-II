namespace Reloaded.Mod.Loader.IO.Utility;

/// <summary>
/// Factory class which provides convenience methods to create instances of <see cref="FileSystemWatcher"/>.
/// </summary>
public static class FileSystemWatcherFactory
{
    /// <summary>
    /// A factory method that creates a <see cref="FileSystemWatcher"/> which calls a specified method
    /// <see cref="Action{T}"/> when files at a given path change.
    /// </summary>
    /// <param name="configDirectory">The path of the directory containing the configurations.</param>
    /// <param name="action">The function to run when a configuration is altered or changed.</param>
    /// <param name="renamedEventHandler">The function to run when an item is renamed.</param>
    /// <param name="events">The events which trigger the launching of given action.</param>
    /// <param name="enableSubdirectories">Decides whether subdirectories in a given path should be monitored.</param>
    /// <param name="filter">The filter used to determine which files are being watched for.</param>
    /// <param name="useBigBuffers">If true, uses a big internal buffer for receiving changes.</param>
    public static FileSystemWatcher Create(string configDirectory, FileSystemEventHandler action, RenamedEventHandler renamedEventHandler, FileSystemWatcherEvents events, bool enableSubdirectories = true, string filter = "*.json", bool useBigBuffers = true)
    {
        var watcher = new FileSystemWatcher(configDirectory);
        watcher.IncludeSubdirectories = enableSubdirectories;
        watcher.Filter = filter;
        watcher.NotifyFilter = 0;

        if (useBigBuffers)
            watcher.InternalBufferSize = 65536;

        if (events.HasFlag(FileSystemWatcherEvents.Deleted))
        {
            watcher.Deleted += action;
            watcher.NotifyFilter |= NotifyFilters.DirectoryName | NotifyFilters.FileName;
        }

        if (events.HasFlag(FileSystemWatcherEvents.Changed))
        {
            watcher.Changed += action;
            watcher.NotifyFilter |= NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite;
        }

        if (events.HasFlag(FileSystemWatcherEvents.Created))
        {
            watcher.Created += action;
            watcher.NotifyFilter |= NotifyFilters.DirectoryName | NotifyFilters.FileName;
        }

        if (events.HasFlag(FileSystemWatcherEvents.Renamed))
        {
            watcher.Renamed += renamedEventHandler;
            watcher.NotifyFilter |= NotifyFilters.DirectoryName | NotifyFilters.FileName;
        }

        return StartConfiguredWatcher(watcher);
    }

    /// <summary>
    /// Creates a watcher for a config folder that reports all changes through one set of handlers.
    /// With <paramref name="directories"/> false it watches config files named <paramref name="fileName"/> (create, change, delete, rename);
    /// with true it watches folders being created, deleted or renamed anywhere below <paramref name="directory"/>.
    /// </summary>
    internal static FileSystemWatcher CreateForConfigs(string directory, string fileName, bool directories,
        FileSystemEventHandler changed, RenamedEventHandler renamed, ErrorEventHandler error, bool useBigBuffers)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            Filter = directories ? "*" : fileName,
            NotifyFilter = directories ? NotifyFilters.DirectoryName : NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        if (useBigBuffers) watcher.InternalBufferSize = 65536;
        watcher.Created += changed;
        watcher.Changed += changed;
        watcher.Deleted += changed;
        watcher.Renamed += renamed;
        watcher.Error += error;
        return StartConfiguredWatcher(watcher);
    }

    // Start raising events only after the watcher is fully configured, and don't leak it if starting fails.
    private static FileSystemWatcher StartConfiguredWatcher(FileSystemWatcher watcher)
    {
        try { watcher.EnableRaisingEvents = true; return watcher; }
        catch { watcher.Dispose(); throw; }
    }

    [Flags]
    public enum FileSystemWatcherEvents
    {
        Deleted = 0b00000001,
        Changed = 0b00000010,
        Created = 0b00000100,
        Renamed = 0b00001000
    }
}