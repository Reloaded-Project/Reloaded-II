using static Reloaded.Mod.Loader.IO.Utility.FileSystemWatcherFactory;

namespace Reloaded.Mod.Loader.IO.Services;

/// <summary>
/// Keeps an up to date list of configs in a folder, monitoring it for changes.
/// Configs may be read on any thread, but <see cref="Items"/>, <see cref="ItemsByPath"/> and <see cref="ItemsByFolder"/>
/// are only modified on the synchronization context passed to <see cref="Initialize"/>, and always together.
/// </summary>
public abstract class ConfigServiceBase<TConfigType> : ObservableObject, IDisposable where TConfigType : IConfig<TConfigType>, new()
{
    /// <summary>
    /// Current up to date list of all items.
    /// </summary>
    public ObservableCollection<PathTuple<TConfigType>> Items { get; set; } = new BatchObservableCollection<PathTuple<TConfigType>>();

    /// <summary>
    /// Current mapping of all items by their physical on disk location.
    /// </summary>
    public Dictionary<string, PathTuple<TConfigType>> ItemsByPath { get; set; } = new(PathComparer);

    /// <summary>
    /// Current mapping of all items by their physical on disk folder.
    /// </summary>
    public Dictionary<string, PathTuple<TConfigType>> ItemsByFolder { get; set; } = new(PathComparer);

    /// <summary>
    /// The folder containing all of the folders of mod profiles.
    /// </summary>
    public string ConfigDirectory { get; private set; }

    /// <summary>
    /// File name of an individual config item.
    /// </summary>
    public string ItemFileName { get; private set; }

    public event Action<PathTuple<TConfigType>> OnAddItem;
    public event Action<PathTuple<TConfigType>> OnRemoveItem;

    private static readonly StringComparer PathComparer = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly object _stateGate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private SynchronizationContext _context = SynchronizationContext.Current;
    private Func<List<PathTuple<TConfigType>>> _getAllConfigs;
    private bool _disposed;

    /// <summary>
    /// Creates the service instance given an instance of the configuration.
    /// </summary>
    /// <param name="configDirectory">The directory containing subdirectories storing JSON configurations.</param>
    /// <param name="itemFileName">File name of an individual item.</param>
    /// <param name="getAllConfigs">A function that retrieves all configurations.</param>
    /// <param name="context">Context to which background events should be synchronized. <see cref="Items"/> is only modified on this context.</param>
    /// <param name="useBigBuffers">True to use large <see cref="FileSystemWatcher"/> buffers.</param>
    public void Initialize(string configDirectory, string itemFileName, Func<List<PathTuple<TConfigType>>> getAllConfigs, SynchronizationContext context = null, bool useBigBuffers = false)
    {
        if (_getAllConfigs != null) throw new InvalidOperationException("The config service is already initialized.");
        _context = context ?? _context;
        ConfigDirectory = configDirectory;
        ItemFileName = itemFileName;
        _getAllConfigs = getAllConfigs;
        try
        {
            _watchers.Add(Create(ConfigDirectory, null, OnRename, FileSystemWatcherEvents.Renamed, true, "*.json", useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, OnCreateFolder, null, FileSystemWatcherEvents.Created, true, "*.*", useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, OnCreateFile, null, FileSystemWatcherEvents.Created, true, "*.json", useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, OnUpdateFile, null, FileSystemWatcherEvents.Changed, true, "*.json", useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, OnDeleteFile, null, FileSystemWatcherEvents.Deleted, true, useBigBuffers: useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, OnDeleteDirectory, null, FileSystemWatcherEvents.Deleted, true, "*.*", useBigBuffers));
            _watchers.Add(Create(ConfigDirectory, null, OnRenameDirectory, FileSystemWatcherEvents.Renamed, true, "*.*", useBigBuffers));
            RefreshCore();
        }
        catch { Dispose(); throw; }
    }

    /// <summary>
    /// Attempts to move the folder used for storing mod profiles to a new directory.
    /// </summary>
    /// <param name="newDirectory">Path to the new directory.</param>
    public void MoveFolder(string newDirectory)
    {
        throw new NotImplementedException("This feature will be implemented in the future.");
    }

    /// <summary>
    /// Re-reads all configs and updates <see cref="Items"/>.
    /// Configs are read on the calling thread; the update is then applied on the synchronization context and this waits for it.
    /// </summary>
    public virtual void ForceRefresh() => RefreshCore();

    private void RefreshCore()
    {
        var next = _getAllConfigs();
        OnOwner(() => ApplySnapshot(next), wait: true);
    }

    /// <summary>
    /// Returns a copy of the current items. Safe to call from any thread, unlike reading <see cref="Items"/> directly.
    /// </summary>
    public PathTuple<TConfigType>[] GetSnapshot()
    {
        lock (_stateGate) return Items.ToArray();
    }

    /// <summary>
    /// Runs an action on the synchronization context (directly if already on it), unless the service is disposed.
    /// </summary>
    private void OnOwner(Action action, bool wait = false)
    {
        void Apply() { lock (_stateGate) { if (!_disposed) action(); } }
        lock (_stateGate)
        {
            if (_disposed) return;
            if (_context == null || ReferenceEquals(SynchronizationContext.Current, _context)) { action(); return; }
            // Post under the lock so nothing new is queued after Dispose returns.
            if (!wait) { _context.Post(_ => Apply(), null); return; }
        }
        // Don't hold the lock while waiting on the context, or a callback already queued there could deadlock on it.
        _context.Send(_ => Apply(), null);
    }

    /// <summary>
    /// Called after a new list of items has been applied, but before <see cref="Items"/> raises its change notification.
    /// Use this to keep any additional lookups in sync with <see cref="Items"/>.
    /// </summary>
    protected virtual void OnSnapshotApplied(IReadOnlyList<PathTuple<TConfigType>> items) { }

    /// <summary>
    /// Replaces the current items with <paramref name="incoming"/>, updating the lookups and <see cref="Items"/> in one go.
    /// Must be called on the synchronization context.
    /// </summary>
    private void ApplySnapshot(IEnumerable<PathTuple<TConfigType>> incoming)
    {
        var remaining = new Dictionary<string, PathTuple<TConfigType>>(PathComparer);
        foreach (var item in incoming) remaining[item.Path] = item;
        var next = new List<PathTuple<TConfigType>>(remaining.Count);
        var removed = new List<PathTuple<TConfigType>>();
        // Keep existing items in their current order, and keep the same instance if the config didn't change.
        foreach (var existing in Items)
        {
            if (!remaining.Remove(existing.Path, out var value)) { removed.Add(existing); continue; }
            next.Add(existing.Equals(value) ? existing : value);
        }
        var added = remaining.Values.ToArray();
        next.AddRange(added);
        var changed = next.Count != Items.Count;
        for (var i = 0; !changed && i < next.Count; i++) changed = !ReferenceEquals(next[i], Items[i]);

        ItemsByPath.Clear();
        ItemsByFolder.Clear();
        foreach (var item in next)
        {
            ItemsByPath[item.Path] = item;
            ItemsByFolder[Path.GetDirectoryName(item.Path)] = item;
        }
        OnSnapshotApplied(next);
        if (changed)
        {
            if (Items is BatchObservableCollection<PathTuple<TConfigType>> batch) batch.ReplaceAll(next);
            else Collections.ModifyObservableCollection(Items, next); // Items was replaced with a plain ObservableCollection.
        }
        foreach (var item in removed) OnRemoveItem?.Invoke(item);
        foreach (var item in added) OnAddItem?.Invoke(item);
    }

    protected virtual void AddItem(PathTuple<TConfigType> itemTuple)
    {
        var next = Items.Where(x => !string.Equals(x.Path, itemTuple.Path, PathComparison)).ToList();
        next.Add(itemTuple);
        ApplySnapshot(next);
    }

    private void OnRename(object sender, RenamedEventArgs e)
    {
        CreateFileHandler(e.FullPath);
        OnOwner(() => RemoveWhere(x => string.Equals(x.Path, e.OldFullPath, PathComparison)));
    }

    private void OnRenameDirectory(object sender, RenamedEventArgs e)
    {
        if (!Directory.Exists(e.FullPath) || Directory.Exists(e.OldFullPath)) return;
        OnDeleteDirectory(sender, new FileSystemEventArgs(WatcherChangeTypes.Deleted, e.OldFullPath, null));
        OnCreateFolder(sender, new FileSystemEventArgs(WatcherChangeTypes.Created, e.FullPath, null));
    }

    private void OnCreateFolder(object sender, FileSystemEventArgs e)
    {
        if (!Directory.Exists(e.FullPath)) return;
        try
        {
            var configs = ConfigReader<TConfigType>.ReadConfigurations(Path.TrimEndingDirectorySeparator(e.FullPath), ItemFileName, maxDepth: int.MaxValue, recurseOnFound: false);
            OnOwner(() => { foreach (var item in configs) AddItem(item); });
        }
        catch (IOException error) { ConfigReadDiagnostics.Report(e.FullPath, error); }
        catch (UnauthorizedAccessException error) { ConfigReadDiagnostics.Report(e.FullPath, error); }
    }

    private void OnDeleteDirectory(object sender, FileSystemEventArgs e)
    {
        var deleted = Path.TrimEndingDirectorySeparator(e.FullPath);
        var prefix = deleted + Path.DirectorySeparatorChar;
        OnOwner(() => RemoveWhere(x =>
        {
            var folder = Path.GetDirectoryName(x.Path);
            return string.Equals(folder, deleted, PathComparison) || folder.StartsWith(prefix, PathComparison);
        }));
    }

    private void OnDeleteFile(object sender, FileSystemEventArgs e) =>
        OnOwner(() => RemoveWhere(x => string.Equals(x.Path, e.FullPath, PathComparison)));

    private void RemoveWhere(Func<PathTuple<TConfigType>, bool> predicate) => ApplySnapshot(Items.Where(x => !predicate(x)).ToArray());
    private void OnCreateFile(object sender, FileSystemEventArgs e) => CreateFileHandler(e.FullPath);
    private void OnUpdateFile(object sender, FileSystemEventArgs e) => CreateFileHandler(e.FullPath);
    private void CreateFileHandler(string fullPath)
    {
        if (!IsFileInItemFolder(fullPath) || !Path.GetFileName(fullPath).Equals(ItemFileName, StringComparison.OrdinalIgnoreCase)) return;
        if (ConfigReader<TConfigType>.TryReadConfiguration(fullPath, out var config))
            OnOwner(() => AddItem(new PathTuple<TConfigType>(fullPath, config)));
    }

    private bool IsFileInItemFolder(string filePath)
    {
        // Compare with trailing separators so that 'Mod A Extra' doesn't match 'Mod A'.
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(filePath));
        var prefix = Path.TrimEndingDirectorySeparator(ConfigDirectory) + Path.DirectorySeparatorChar;
        return parent != null && (parent + Path.DirectorySeparatorChar).StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Stops monitoring the config folder. Updates already queued on the synchronization context are discarded.
    /// </summary>
    public virtual void Dispose()
    {
        FileSystemWatcher[] watchers;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            watchers = _watchers.ToArray();
            _watchers.Clear();
        }
        foreach (var watcher in watchers) watcher.Dispose();
    }
}