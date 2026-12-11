namespace Reloaded.Mod.Launcher.Lib.Utility;

/// <summary>Elapsed initialization time and whether the configured notice threshold has passed.</summary>
public readonly struct LoaderInitializationProgress
{
    /// <summary>Time spent waiting for the loader.</summary>
    public TimeSpan Elapsed { get; }
    /// <summary>The notice threshold has passed; waiting continues until an explicit outcome.</summary>
    public bool IsTakingLonger { get; }
    /// <summary/>
    public LoaderInitializationProgress(TimeSpan elapsed, bool isTakingLonger)
    {
        Elapsed = elapsed;
        IsTakingLonger = isTakingLonger;
    }
}

internal static class LoaderInitializationWaiter
{
    internal static void Wait(Func<ReloadedLoaderState?> readState, Func<bool> hasExited, Func<string> failureMessage,
        int noticeAfterMs, int pollMs, CancellationToken cancellationToken,
        IProgress<LoaderInitializationProgress>? progress)
    {
        var clock = Stopwatch.StartNew();
        var lastReport = -250L;
        var reportedSlow = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hasExited())
                throw new InvalidOperationException("The application exited before loader initialization completed.");

            var state = readState();
            if (state.HasValue)
            {
                if (state.Value.ProtocolVersion == 0)
                {
                    if (state.Value.IsInitialized) return;
                }
                else if (state.Value.ProtocolVersion != ReloadedLoaderState.CurrentProtocolVersion)
                    throw new InvalidOperationException("The loader initialization protocol is unsupported. Update the loader and launcher together.");
                else
                {
                    switch (state.Value.Status)
                    {
                        case LoaderInitializationStatus.Ready:
                        case LoaderInitializationStatus.Deferred:
                            return;
                        case LoaderInitializationStatus.Failed:
                            throw new InvalidOperationException(failureMessage());
                        case LoaderInitializationStatus.Loading:
                            break;
                        default:
                            throw new InvalidOperationException("The loader reported an invalid initialization status.");
                    }
                }
            }

            var slow = clock.ElapsedMilliseconds >= Math.Max(0, noticeAfterMs);
            if (clock.ElapsedMilliseconds - lastReport >= 250 || slow != reportedSlow)
            {
                progress?.Report(new LoaderInitializationProgress(clock.Elapsed, slow));
                lastReport = clock.ElapsedMilliseconds;
                reportedSlow = slow;
            }
            if (cancellationToken.WaitHandle.WaitOne(Math.Max(1, pollMs)))
                cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
