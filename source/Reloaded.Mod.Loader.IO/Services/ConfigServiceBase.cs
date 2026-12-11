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

    /* Batching of file system events. */
    private readonly HashSet<string> _pendingPaths = new(PathComparer);
    private Timer _changeTimer;
    private bool _refreshPending;
    private bool _processingChanges;
    private const int ChangeQuietPeriodMs = 75;
    private const int MaxChangeDelayMs = 500;
    private long _firstPendingTick;
    private readonly Dictionary<string, int> _lockedRetries = new(PathComparer);
    private const int MaxLockedRetries = 5;

    /*
        Full refreshes and single file updates can be read concurrently and finish out of order.
        Each read gets an increasing sequence number, so an older read never overwrites newer data.
    */
    private long _readSequence;
    private long _lastFullRefreshSequence;
    private readonly Dictionary<string, long> _pathSequences = new(PathComparer);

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
        lock (_stateGate)
        {
            if (_disposed) throw new ObjectDisposedException(GetType().Name);
            if (_getAllConfigs != null) throw new InvalidOperationException("The config service is already initialized.");
            _context = context ?? _context;
            ConfigDirectory = configDirectory;
            ItemFileName = itemFileName;
            _getAllConfigs = getAllConfigs;
        }
        try
        {
            // Create these under the lock, so a Dispose running at the same time either comes first (and this throws)
            // or waits and then stops everything created here.
            lock (_stateGate)
            {
                if (_disposed) throw new ObjectDisposedException(GetType().Name);
                _changeTimer = new Timer(ProcessPendingChanges, null, Timeout.Infinite, Timeout.Infinite);
                _watchers.Add(FileSystemWatcherFactory.CreateForConfigs(ConfigDirectory, ItemFileName, false,
                    OnFileChange, OnFileRename, OnWatcherError, useBigBuffers));
                _watchers.Add(FileSystemWatcherFactory.CreateForConfigs(ConfigDirectory, ItemFileName, true,
                    OnDirectoryChange, OnDirectoryRename, OnWatcherError, useBigBuffers));
            }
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
        var sequence = Interlocked.Increment(ref _readSequence);
        var next = ReadAllConfigs();
        RunOnContext(() => ApplyFullRefresh(next, sequence), wait: true);
    }

    // Reads all configs, leaving out (and reporting) any that are missing required values.
    private List<PathTuple<TConfigType>> ReadAllConfigs()
    {
        var items = _getAllConfigs();
        items.RemoveAll(item =>
        {
            var error = GetConfigError(item.Config);
            if (error != null) ConfigReadDiagnostics.Report(item.Path, new InvalidDataException(error));
            return error != null;
        });
        return items;
    }

    /// <summary>
    /// Returns why a config that was read successfully can't be used (e.g. a required value is missing), or null if it can.
    /// Such configs are reported and treated like a file that failed to read.
    /// </summary>
    protected virtual string GetConfigError(TConfigType config) => null;

    /// <summary>
    /// Returns true if <paramref name="updated"/> can replace <paramref name="current"/> from the same file without
    /// changing which configs a full re-read would find (e.g. the mod ID is unchanged). Otherwise everything is re-read.
    /// </summary>
    protected virtual bool IsSameEntry(TConfigType current, TConfigType updated) => true;

    // Keeps any file updated or deleted after this refresh started, instead of the refresh's older copy.
    private void ApplyFullRefresh(IEnumerable<PathTuple<TConfigType>> incoming, long sequence)
    {
        if (sequence < _lastFullRefreshSequence) { QueueRefresh(); return; }
        var next = new Dictionary<string, PathTuple<TConfigType>>(PathComparer);
        foreach (var item in incoming) next[item.Path] = item;
        foreach (var published in _pathSequences)
        {
            if (published.Value <= sequence) continue;
            if (ItemsByPath.TryGetValue(published.Key, out var current)) next[published.Key] = current;
            else next.Remove(published.Key);
        }
        _lastFullRefreshSequence = sequence;
        foreach (var key in _pathSequences.Where(x => x.Value <= sequence).Select(x => x.Key).ToArray())
            _pathSequences.Remove(key);
        ApplySnapshot(next.Values);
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
    private void RunOnContext(Action action, bool wait = false)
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
            else UpdatePlainCollection(next, removed); // Items was replaced with a plain ObservableCollection.
        }
        foreach (var item in removed) OnRemoveItem?.Invoke(item);
        foreach (var item in added) OnAddItem?.Invoke(item);
    }

    // Updates a plain ObservableCollection item by item, keeping the order of `next`.
    // The lookups already describe the final list while these notifications are raised.
    private void UpdatePlainCollection(List<PathTuple<TConfigType>> next, List<PathTuple<TConfigType>> removed)
    {
        foreach (var item in removed) Items.Remove(item);
        // What's left are the kept items, in the same order as at the start of `next`; replace changed ones in place.
        for (var i = 0; i < next.Count; i++)
        {
            if (i >= Items.Count) Items.Add(next[i]);
            else if (!ReferenceEquals(Items[i], next[i])) Items[i] = next[i];
        }
    }

    protected virtual void AddItem(PathTuple<TConfigType> itemTuple)
    {
        _pathSequences[itemTuple.Path] = Interlocked.Increment(ref _readSequence);
        var next = Items.Where(x => !string.Equals(x.Path, itemTuple.Path, PathComparison)).ToList();
        next.Add(itemTuple);
        ApplySnapshot(next);
    }

    private void OnFileChange(object sender, FileSystemEventArgs e) => QueueFile(e.FullPath);
    private void OnFileRename(object sender, RenamedEventArgs e)
    {
        QueueFile(e.OldFullPath);
        QueueFile(e.FullPath);
    }
    private void OnDirectoryChange(object sender, FileSystemEventArgs e) => QueueRefresh();
    private void OnDirectoryRename(object sender, RenamedEventArgs e) => QueueRefresh();
    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        lock (_stateGate) { if (_disposed) return; }
        ConfigReadDiagnostics.Report(ConfigDirectory, e.GetException());
        QueueRefresh(); // Events may have been lost (e.g. buffer overflow), so re-read everything.
    }

    private void QueueFile(string path)
    {
        if (!IsFileInItemFolder(path) || !Path.GetFileName(path).Equals(ItemFileName, StringComparison.OrdinalIgnoreCase)) return;
        lock (_stateGate)
        {
            if (_disposed) return;
            _pendingPaths.Add(path);
            ScheduleChanges();
        }
    }
    private void QueueRefresh()
    {
        lock (_stateGate)
        {
            if (_disposed) return;
            _refreshPending = true;
            ScheduleChanges();
        }
    }

    // Waits for a short pause in events so a burst (e.g. extracting or deleting a mod) is handled in one go.
    // The total wait is capped so constant writes can't delay updates indefinitely.
    private void ScheduleChanges()
    {
        var now = Environment.TickCount64;
        if (_firstPendingTick == 0) _firstPendingTick = now;
        var delay = (int)Math.Max(0, Math.Min(ChangeQuietPeriodMs, MaxChangeDelayMs - (now - _firstPendingTick)));
        _changeTimer.Change(delay, Timeout.Infinite);
    }

    private void ProcessPendingChanges(object state)
    {
        string[] paths;
        bool refresh;
        lock (_stateGate)
        {
            if (_disposed) return;
            if (_processingChanges) { _changeTimer.Change(ChangeQuietPeriodMs, Timeout.Infinite); return; }
            _processingChanges = true;
            paths = _pendingPaths.ToArray();
            _pendingPaths.Clear();
            _firstPendingTick = 0;
            refresh = _refreshPending;
            _refreshPending = false;
        }
        try
        {
            var sequence = Interlocked.Increment(ref _readSequence);
            if (refresh)
            {
                try
                {
                    var next = ReadAllConfigs();
                    RunOnContext(() => ApplyFullRefresh(next, sequence));
                    return;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    // Part of the folder couldn't be listed. Don't treat that as everything being deleted,
                    // but still remove known configs whose files are gone (e.g. the mod folder that was just deleted).
                    ConfigReadDiagnostics.Report(ConfigDirectory, error);
                    paths = paths.Concat(GetSnapshot().Select(x => x.Path).Where(x => !File.Exists(x))).ToArray();
                }
            }
            // If the full re-read just failed, don't ask for another one; it would most likely fail again straight away.
            if (paths.Length > 0) ApplyFileUpdates(paths, sequence, canRefresh: !refresh);
        }
        catch (IOException error) { ConfigReadDiagnostics.Report(ConfigDirectory, error); }
        catch (UnauthorizedAccessException error) { ConfigReadDiagnostics.Report(ConfigDirectory, error); }
        finally
        {
            lock (_stateGate)
            {
                _processingChanges = false;
                if (!_disposed && (_refreshPending || _pendingPaths.Count > 0))
                    ScheduleChanges();
            }
        }
    }

    // Re-reads the given config files and applies the result.
    private void ApplyFileUpdates(string[] paths, long sequence, bool canRefresh)
    {
        var updates = new Dictionary<string, PathTuple<TConfigType>>(PathComparer);
        foreach (var path in paths)
        {
            try
            {
                var config = IConfig<TConfigType>.FromPath(path);
                var error = GetConfigError(config);
                if (error != null) { ConfigReadDiagnostics.Report(path, new InvalidDataException(error)); continue; }
                updates[path] = new PathTuple<TConfigType>(path, config);
                lock (_stateGate) _lockedRetries.Remove(path);
            }
            catch (FileNotFoundException) { updates[path] = null; }
            catch (DirectoryNotFoundException) { updates[path] = null; }
            catch (IOException error) when (IOEx.IsSharingViolation(error))
            {
                if (!RetryLockedFile(path)) ConfigReadDiagnostics.Report(path, error);
            }
            catch (Exception error) when (error is JsonException || error is IOException || error is UnauthorizedAccessException)
            { ConfigReadDiagnostics.Report(path, error); }
        }
        RunOnContext(() =>
        {
            if (sequence < _lastFullRefreshSequence) { QueueRefresh(); return; }
            var next = new Dictionary<string, PathTuple<TConfigType>>(PathComparer);
            foreach (var item in Items) next[item.Path] = item;
            foreach (var update in updates)
            {
                if (_pathSequences.TryGetValue(update.Key, out var newer) && newer > sequence)
                { QueueRefresh(); continue; }
                var known = ItemsByPath.TryGetValue(update.Key, out var current);
                if (update.Value == null)
                {
                    if (!known) continue;
                    _pathSequences[update.Key] = sequence;
                    next.Remove(update.Key);
                }
                // Only an edit of a config already in the list is applied directly. A new file, or a changed mod ID,
                // can change which configs are found (e.g. a config nested inside another mod's folder, or a duplicate
                // mod ID), so re-read everything to apply the same rules as a full refresh.
                else if (!known || !IsSameEntry(current.Config, update.Value.Config)) { if (canRefresh) QueueRefresh(); }
                else
                {
                    _pathSequences[update.Key] = sequence;
                    next[update.Key] = update.Value;
                }
            }
            ApplySnapshot(next.Values);
            // A full refresh clears the per-file sequence numbers, so they can't grow without limit.
            if (_pathSequences.Count > 4096) QueueRefresh();
        });
    }

    // Another process kept the file locked past the read's retry budget. Read it again a little later (a few times at most),
    // so its final content is picked up even if no further change event arrives once the lock is released.
    private bool RetryLockedFile(string path)
    {
        lock (_stateGate)
        {
            if (_disposed) return true;
            _lockedRetries.TryGetValue(path, out var attempts);
            if (attempts >= MaxLockedRetries) { _lockedRetries.Remove(path); return false; }
            _lockedRetries[path] = attempts + 1;
            _pendingPaths.Add(path);
            return true;
        }
    }

    private bool IsFileInItemFolder(string filePath)
    {
        // Compare with trailing separators so that 'Mod A Extra' doesn't match 'Mod A'.
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(filePath));
        return parent != null && WithSeparator(parent).StartsWith(WithSeparator(ConfigDirectory), PathComparison);
    }

    // A root like 'C:\' already ends in a separator, so only add one when it's missing.
    private static string WithSeparator(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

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
            _pendingPaths.Clear();
            _pathSequences.Clear();
            _lockedRetries.Clear();
            _refreshPending = false;
        }
        _changeTimer?.Dispose();
        foreach (var watcher in watchers) watcher.Dispose();
    }
}