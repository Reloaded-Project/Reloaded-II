namespace Reloaded.Mod.Launcher.Lib.Models.ViewModel;

/// <summary>
/// State of an individual item in the <see cref="DownloadQueueViewModel"/>.
/// </summary>
public enum DownloadQueueItemState
{
    /// <summary>Waiting for a free download slot.</summary>
    Queued,

    /// <summary>Currently downloading/extracting.</summary>
    Downloading,

    /// <summary>Finished successfully.</summary>
    Completed,

    /// <summary>Download failed. Can be retried.</summary>
    Failed,

    /// <summary>Cancelled by the user. Can be retried.</summary>
    Cancelled
}

/// <summary>
/// ViewModel for the download queue shown in the main window.
/// Downloads run in the background and can be cancelled or retried individually.
/// </summary>
public class DownloadQueueViewModel : ObservableObject
{
    /// <summary>
    /// Maximum number of packages downloaded at once.
    /// </summary>
    public const int MaxConcurrentDownloads = 3;

    /// <summary>
    /// Delay after which the panel closes once all downloads succeed.
    /// </summary>
    public static readonly TimeSpan AutoCloseDelay = TimeSpan.FromSeconds(6);

    /// <summary>
    /// All items currently displayed in the queue.
    /// </summary>
    public ObservableCollection<DownloadQueueItem> Items { get; } = new();

    /// <summary>
    /// True if the queue has any items, else false.
    /// </summary>
    public bool HasItems { get; private set; }

    /// <summary>
    /// True if any item is queued or downloading, else false.
    /// </summary>
    public bool IsBusy { get; private set; }

    /// <summary>
    /// True if any download is queued, running or still stopping after being dismissed, else false.
    /// </summary>
    /// <remarks>Reads the items directly. <see cref="IsBusy"/> may lag behind, it's updated once per UI frame.</remarks>
    public bool HasPendingWork
    {
        get
        {
            if (Volatile.Read(ref _runningCount) > 0)
                return true;

            lock (Items)
            {
                for (int x = 0; x < Items.Count; x++)
                {
                    if (Items[x].IsActive)
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Number of queued or downloading items.
    /// </summary>
    public int ActiveCount { get; private set; }

    /// <summary>
    /// Overall progress of all active items, range 0-100.
    /// </summary>
    public double OverallProgress { get; private set; }

    /// <summary>
    /// Summary of the queue's state, e.g. "2 downloading, 1 queued".
    /// </summary>
    public string Summary { get; private set; } = "";

    /// <summary>
    /// True if the item list is expanded, else false.
    /// </summary>
    public bool IsExpanded { get; set; } = true;

    /// <summary>
    /// True if the download panel is visible, else false.
    /// Opens when a download starts, closes after <see cref="AutoCloseDelay"/> once all downloads succeed.
    /// </summary>
    public bool IsPanelOpen { get; set; }

    /// <summary>
    /// Toggles <see cref="IsPanelOpen"/>.
    /// </summary>
    public RelayCommand TogglePanelCommand { get; }

    /// <summary>
    /// Closes the panel.
    /// </summary>
    public RelayCommand ClosePanelCommand { get; }

    // Incremented on panel open & download start. Used to cancel a pending auto close.
    private int _autoCloseVersion;

    /// <summary>
    /// Removes all finished (completed, failed or cancelled) items.
    /// </summary>
    public RelayCommand ClearFinishedCommand { get; }

    /// <summary>
    /// Toggles <see cref="IsExpanded"/>.
    /// </summary>
    public RelayCommand ToggleExpandedCommand { get; }

    /// <summary>
    /// Raised after an item downloads successfully. Not raised on the UI thread.
    /// </summary>
    public event Action<DownloadQueueItem>? ItemCompleted;

    /// <summary>
    /// Raised before an item starts downloading. Not raised on the UI thread.
    /// </summary>
    public event Action<DownloadQueueItem>? ItemStarted;

    private readonly SemaphoreSlim _slots = new(MaxConcurrentDownloads);
    private int _runningCount;
    private int _summaryQueued;
    private readonly Action _updateSummaryNow;
    private readonly LoaderConfig _config;

    /// <inheritdoc />
    public DownloadQueueViewModel(LoaderConfig config)
    {
        _config = config;
        _updateSummaryNow = UpdateSummaryNow;
        ClearFinishedCommand = new RelayCommand(_ => ClearFinished());
        ToggleExpandedCommand = new RelayCommand(_ => IsExpanded = !IsExpanded);
        TogglePanelCommand = new RelayCommand(_ => SetPanelOpen(!IsPanelOpen));
        ClosePanelCommand = new RelayCommand(_ => SetPanelOpen(false));
        Items.CollectionChanged += (_, _) => UpdateSummary();
    }

    /// <summary>
    /// Adds a package to the queue, downloading it once a slot is free.
    /// </summary>
    /// <param name="package">The package to download.</param>
    /// <param name="isDependency">True if the package is downloaded as a dependency of another mod.</param>
    /// <param name="key">Identifies duplicate requests. Defaults to the package ID.</param>
    /// <returns>The queued item.</returns>
    public DownloadQueueItem Enqueue(IDownloadablePackage package, bool isDependency = false, string? key = null)
    {
        var item = new DownloadQueueItem(this, package, isDependency, key ?? package.Id);
        DownloadQueueItem? existing = null;

        // Find & insert in one step, so the same package can't be queued twice.
        ActionWrappers.ExecuteWithApplicationDispatcher(() =>
        {
            lock (Items)
            {
                // Note: Index loop. foreach boxes the enumerator.
                if (!string.IsNullOrEmpty(item.Key))
                {
                    for (int x = 0; x < Items.Count; x++)
                    {
                        var other = Items[x];
                        if (other.IsActive && string.Equals(other.Key, item.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            existing = other;
                            break;
                        }
                    }
                }

                if (existing == null)
                    Items.Insert(0, item); // Newest first.
            }
        });

        if (existing != null)
            return existing;

        SetPanelOpen(true);
        Start(item);
        return item;
    }

    /// <summary>
    /// Removes all items that are no longer downloading.
    /// </summary>
    public void ClearFinished()
    {
        ActionWrappers.ExecuteWithApplicationDispatcher(() =>
        {
            lock (Items)
            {
                // Backwards, so removing doesn't shift the items not yet checked.
                for (int x = Items.Count - 1; x >= 0; x--)
                {
                    if (!Items[x].IsActive)
                        Items.RemoveAt(x);
                }
            }
        });
    }

    internal void Remove(DownloadQueueItem item) => ActionWrappers.ExecuteWithApplicationDispatcher(() => { lock (Items) Items.Remove(item); });

    internal void Start(DownloadQueueItem item)
    {
        Interlocked.Increment(ref _autoCloseVersion);
        _ = RunAsync(item);
    }

    /// <summary>
    /// Opens or closes the download panel.
    /// </summary>
    public void SetPanelOpen(bool isOpen)
    {
        Interlocked.Increment(ref _autoCloseVersion);
        IsPanelOpen = isOpen;
    }

    private async Task RunAsync(DownloadQueueItem item)
    {
        // Tracked separately from Items, so dismissed downloads count until they stop.
        Interlocked.Increment(ref _runningCount);
        try { await RunAttemptAsync(item).ConfigureAwait(false); }
        finally
        {
            Interlocked.Decrement(ref _runningCount);
            UpdateSummary();
        }
    }

    private async Task RunAttemptAsync(DownloadQueueItem item)
    {
        var token = item.BeginAttempt();
        UpdateSummary();

        try
        {
            await _slots.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            item.Finish(DownloadQueueItemState.Cancelled, null);
            UpdateSummary();
            return;
        }

        try
        {
            try { ItemStarted?.Invoke(item); }
            catch (Exception) { /* ignored */ }

            item.State = DownloadQueueItemState.Downloading;
            UpdateSummary();

            var progress = new Progress<double>(d =>
            {
                // Reports may run late or out of order on the thread pool. Ignore stale ones.
                // Only whole % changes are visible. A 58MB download reports ~2600 times, but only ~100 whole %.
                var value = Math.Clamp(d * 100, 0, 100);
                if (item.State != DownloadQueueItemState.Downloading || Math.Floor(value) <= Math.Floor(item.Progress))
                    return;

                item.Progress = value;
                UpdateSummary();
            });

            var folder = await Task.Run(() => item.Package.DownloadAsync(_config.GetModConfigDirectory(), progress, token), token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                item.Finish(DownloadQueueItemState.Cancelled, null);
            }
            else if (string.IsNullOrEmpty(folder))
            {
                // Nothing got installed so fail it or we'd keep downloading it as a missing dependency
                item.Finish(DownloadQueueItemState.Failed, new InvalidDataException(Resources.DownloadQueueErrorNoMods.Get()));
            }
            else
            {
                item.Progress = 100;
                item.DownloadedFolder = folder;
                item.Finish(DownloadQueueItemState.Completed, null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            item.Finish(DownloadQueueItemState.Cancelled, null);
        }
        catch (Exception e)
        {
            item.Finish(DownloadQueueItemState.Failed, e);
        }
        finally
        {
            _slots.Release();
            UpdateSummary();
        }

        if (item.State == DownloadQueueItemState.Completed)
        {
            try { ItemCompleted?.Invoke(item); }
            catch (Exception) { /* ignored */ }

            _ = AutoCloseWhenIdleAsync();
        }
    }

    /// <summary>
    /// Closes the panel after <see cref="AutoCloseDelay"/> if all downloads succeeded.
    /// Skipped if the panel is reopened or another download starts.
    /// </summary>
    private async Task AutoCloseWhenIdleAsync()
    {
        var version = Volatile.Read(ref _autoCloseVersion);
        await Task.Delay(AutoCloseDelay).ConfigureAwait(false);

        if (version != Volatile.Read(ref _autoCloseVersion))
            return;

        lock (Items)
        {
            for (int x = 0; x < Items.Count; x++)
            {
                if (Items[x].IsActive || Items[x].State == DownloadQueueItemState.Failed)
                    return;
            }
        }

        IsPanelOpen = false;
    }

    /// <summary>
    /// Queues a summary update on the UI thread. Calls before it runs are merged into one.
    /// </summary>
    private void UpdateSummary()
    {
        if (Interlocked.Exchange(ref _summaryQueued, 1) == 0)
            ActionWrappers.ExecuteWithApplicationDispatcherAsync(_updateSummaryNow);
    }

    private void UpdateSummaryNow()
    {
        // Note: Runs on the UI thread, which is the only thread that modifies Items. So no lock needed.
        // Clear first, so changes made while this runs queue another update.
        Volatile.Write(ref _summaryQueued, 0);

        int active = 0, downloading = 0, failed = 0;
        double progressSum = 0;
        for (int x = 0; x < Items.Count; x++)
        {
            var item = Items[x];
            if (item.IsActive)
            {
                active++;
                progressSum += item.Progress;
                if (item.State == DownloadQueueItemState.Downloading)
                    downloading++;
            }
            else if (item.State == DownloadQueueItemState.Failed)
            {
                failed++;
            }
        }

        HasItems = Items.Count > 0;
        IsBusy = active > 0;
        ActiveCount = active;
        OverallProgress = active > 0 ? progressSum / active : 100;

        var summary = active > 0
            ? string.Format(Resources.DownloadQueueSummaryActive.Get(), downloading, active - downloading)
            : Items.Count > 0 ? Resources.DownloadQueueSummaryIdle.Get() : Resources.DownloadQueueEmpty.Get();

        if (failed > 0)
            summary += " | " + string.Format(Resources.DownloadQueueSummaryFailed.Get(), failed);

        Summary = summary;
    }
}

/// <summary>
/// An individual download in the <see cref="DownloadQueueViewModel"/>.
/// </summary>
public class DownloadQueueItem : ObservableObject
{
    /// <summary>
    /// The package being downloaded.
    /// </summary>
    public IDownloadablePackage Package { get; }

    /// <summary>
    /// Identifies duplicate requests. Package ID, or URL for one-click downloads.
    /// </summary>
    public string? Key { get; }

    /// <summary>
    /// True if this package was downloaded as a dependency of another mod.
    /// </summary>
    public bool IsDependency { get; }

    /// <summary>
    /// True if the user retried this item, else false.
    /// </summary>
    public bool WasRetried { get; private set; }

    /// <summary>
    /// Current state of the download.
    /// </summary>
    public DownloadQueueItemState State { get; internal set; } = DownloadQueueItemState.Queued;

    /// <summary>
    /// Progress of the download, range 0-100.
    /// </summary>
    public double Progress { get; internal set; }

    /// <summary>
    /// Error message if the download failed.
    /// </summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>
    /// The exception that caused the download to fail.
    /// </summary>
    public Exception? Error { get; private set; }

    /// <summary>
    /// Folder the package was extracted to (if completed).
    /// </summary>
    public string? DownloadedFolder { get; internal set; }

    /// <summary>
    /// Custom state attached by users of the queue.
    /// </summary>
    public object? Tag { get; set; }

    /// <summary>
    /// True if the item is queued or downloading, else false.
    /// </summary>
    public bool IsActive => State is DownloadQueueItemState.Queued or DownloadQueueItemState.Downloading;

    /// <summary>
    /// True if the item can be retried, else false.
    /// </summary>
    public bool CanRetry => State is DownloadQueueItemState.Failed or DownloadQueueItemState.Cancelled;

    /// <summary>
    /// True if progress is unknown, i.e. waiting for a slot.
    /// </summary>
    public bool IsIndeterminate => State == DownloadQueueItemState.Queued;

    /// <summary>
    /// Localized status text. Includes the download size if known.
    /// </summary>
    public string StatusText => State switch
    {
        DownloadQueueItemState.Queued => Resources.DownloadQueueStateQueued.Get(),
        DownloadQueueItemState.Downloading => WithSize($"{Progress:0}%"),
        DownloadQueueItemState.Completed => WithSize(Resources.DownloadQueueStateCompleted.Get()),
        DownloadQueueItemState.Failed => Resources.DownloadQueueStateFailed.Get(),
        DownloadQueueItemState.Cancelled => Resources.DownloadQueueStateCancelled.Get(),
        _ => ""
    };

    /// <summary>
    /// Cancels the download.
    /// </summary>
    public RelayCommand CancelCommand { get; }

    /// <summary>
    /// Restarts a failed/cancelled download.
    /// </summary>
    public RelayCommand RetryCommand { get; }

    /// <summary>
    /// Removes the item from the queue (cancelling it if needed).
    /// </summary>
    public RelayCommand DismissCommand { get; }

    private readonly DownloadQueueViewModel _owner;
    private CancellationTokenSource _tokenSource = new();
    private TaskCompletionSource<DownloadQueueItemState> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal DownloadQueueItem(DownloadQueueViewModel owner, IDownloadablePackage package, bool isDependency, string? key)
    {
        Key = key;
        _owner = owner;
        Package = package;
        IsDependency = isDependency;
        CancelCommand = new RelayCommand(_ => Cancel());

        // Size is often only known once the download starts.
        package.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IDownloadablePackage.FileSize))
                RaisePropertyChangedEvent(nameof(StatusText));
        };
        RetryCommand = new RelayCommand(_ => Retry());
        DismissCommand = new RelayCommand(_ => Dismiss());
    }

    /// <summary>
    /// Waits until the current download attempt completes, fails or is cancelled.
    /// </summary>
    public Task<DownloadQueueItemState> WaitForCompletionAsync() => _completion.Task;

    /// <summary>
    /// Cancels the download if it is active.
    /// </summary>
    public void Cancel()
    {
        if (IsActive)
            _tokenSource.Cancel();
    }

    /// <summary>
    /// Restarts the download if it failed or was cancelled.
    /// </summary>
    public void Retry()
    {
        if (!CanRetry)
            return;

        // Old source may already be cancelled.
        _tokenSource = new CancellationTokenSource();
        WasRetried = true;
        _owner.Start(this);
    }

    /// <summary>
    /// Cancels and removes the item from the queue.
    /// </summary>
    public void Dismiss()
    {
        Cancel();
        _owner.Remove(this);
    }

    internal CancellationToken BeginAttempt()
    {
        if (_completion.Task.IsCompleted)
            _completion = new TaskCompletionSource<DownloadQueueItemState>(TaskCreationOptions.RunContinuationsAsynchronously);

        Error = null;
        ErrorMessage = null;
        Progress = 0;
        State = DownloadQueueItemState.Queued;
        return _tokenSource.Token;
    }

    internal void Finish(DownloadQueueItemState state, Exception? error)
    {
        Error = error;
        ErrorMessage = error == null ? null : GetErrorMessage(error);

        // Set the result first. A retry can start once State changes, and must not get this result.
        _completion.TrySetResult(state);
        State = state;
    }

    private static string GetErrorMessage(Exception e)
    {
        while (e is AggregateException { InnerException: not null } agg)
            e = agg.InnerException;

        return e switch
        {
            HttpRequestException { StatusCode: not null } http => $"HTTP {(int)http.StatusCode.Value} ({System.Text.RegularExpressions.Regex.Replace(http.StatusCode.Value.ToString(), "(?<=[a-z])(?=[A-Z])", " ")})",
            TaskCanceledException => Resources.DownloadQueueErrorTimeout.Get(),
            _ => e.Message
        };
    }

    private string WithSize(string text) => Package.FileSize is { } size && size > 0 ? $"{text} · {size / 1000.0 / 1000.0:0.0} MB" : text;

    [SuppressPropertyChangedWarnings]
    private void OnStateChanged() => RaiseDerived();

    [SuppressPropertyChangedWarnings]
    private void OnProgressChanged() => RaisePropertyChangedEvent(nameof(StatusText));

    private void RaiseDerived()
    {
        RaisePropertyChangedEvent(nameof(IsActive));
        RaisePropertyChangedEvent(nameof(CanRetry));
        RaisePropertyChangedEvent(nameof(IsIndeterminate));
        RaisePropertyChangedEvent(nameof(StatusText));
    }
}
