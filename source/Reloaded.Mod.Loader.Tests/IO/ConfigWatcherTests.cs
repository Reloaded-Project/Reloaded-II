using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization.Metadata;

namespace Reloaded.Mod.Loader.Tests.IO;

public class ConfigWatcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reloaded-watcher-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _scope = Guid.NewGuid().ToString("N");
    private string Watched => Path.Combine(_root, "watched");
    public ConfigWatcherTests() => Directory.CreateDirectory(Watched);
    public void Dispose() => Directory.Delete(_root, true);
    private string Write(string folder, int value, string scope = null)
    {
        var path = Path.Combine(folder, ModConfig.ConfigFileName);
        IConfig<WatcherConfig>.ToPath(new() { Scope = scope ?? _scope, Value = value }, path);
        return path;
    }

    [Fact]
    public async Task ImportedSubtreePublishesOneCompleteSnapshot()
    {
        var stage = Path.Combine(_root, "stage");
        for (var i = 0; i < 50; i++) Write(Path.Combine(stage, i.ToString()), i);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var events = 0;
        service.Items.CollectionChanged += (_, _) =>
        {
            Assert.Equal(context.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal(50, service.Items.Count);
            Assert.Equal(50, service.ItemsByPath.Count);
            Interlocked.Increment(ref events);
        };
        Directory.Move(stage, Path.Combine(Watched, "imported"));
        await Until(() => service.GetSnapshot().Length == 50);
        await Task.Delay(250);
        Assert.Equal(1, Volatile.Read(ref events));
        Assert.Equal(Enumerable.Range(0, 50), service.GetSnapshot().Select(x => x.Config.Value).OrderBy(x => x));
    }

    [Fact]
    public async Task SubtreeRenameAndDeleteEachPublishOneSnapshot()
    {
        var original = Path.Combine(Watched, "original");
        for (var i = 0; i < 20; i++) Write(Path.Combine(original, i.ToString()), i);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var events = 0; service.Items.CollectionChanged += (_, _) => Interlocked.Increment(ref events);
        var moved = Path.Combine(Watched, "moved"); Directory.Move(original, moved);
        await Until(() => service.GetSnapshot().Length == 20 && service.GetSnapshot().All(x => x.Path.StartsWith(moved + Path.DirectorySeparatorChar)));
        Assert.Equal(1, Volatile.Read(ref events));
        Directory.Delete(moved, true);
        await Until(() => service.GetSnapshot().Length == 0);
        await Task.Delay(250);
        Assert.Equal(2, Volatile.Read(ref events));
    }

    [Fact]
    public async Task RepeatedAtomicWritesCoalesceWithoutReparsingUnchangedFiles()
    {
        // Each file gets its own read counter, so a full re-read (which would also read 'two') can't go unnoticed.
        var twoScope = _scope + "-two";
        var folder = Path.Combine(Watched, "one"); Write(folder, 0); Write(Path.Combine(Watched, "two"), 0, twoScope);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var retained = service.GetSnapshot().Single(x => Path.GetFileName(Path.GetDirectoryName(x.Path)) == "two");
        WatcherConfig.Reads[_scope] = 0; WatcherConfig.Reads[twoScope] = 0;
        for (var i = 1; i <= 30; i++) Write(folder, i);
        File.WriteAllText(Path.Combine(folder, "unrelated.json"), "{}");
        await Until(() => service.GetSnapshot().Any(x => x.Config.Value == 30));
        await Task.Delay(250);
        Assert.InRange(WatcherConfig.Reads[_scope], 1, 10);
        Assert.Equal(0, WatcherConfig.Reads[twoScope]);
        Assert.Contains(service.GetSnapshot(), x => ReferenceEquals(x, retained));
    }

    [Fact]
    public async Task DisposingPendingChangesPreventsLaterPublication()
    {
        var folder = Path.Combine(Watched, "one"); Write(folder, 0);
        var context = new HeldContext();
        using var service = new WatcherService(Watched, context);
        var events = 0; service.Items.CollectionChanged += (_, _) => Interlocked.Increment(ref events);
        Write(folder, 1);
        // Wait until the update has been read and queued on the context, then dispose before it runs.
        await context.Queued.Task.WaitAsync(TimeSpan.FromSeconds(8));
        service.Dispose();
        context.RunQueued();
        Assert.Equal(0, Volatile.Read(ref events));
        Assert.Equal(0, Assert.Single(service.GetSnapshot()).Config.Value);
    }

    [Fact]
    public async Task ContinuousWritesPublishBeforeTheWriterFinishes()
    {
        // Without the cap, an update would only be published after a 75 ms pause between writes.
        // If the machine stalls the writer for that long, this attempt can't tell the two apart, so try again.
        const int quietPeriodMs = 75;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var folder = Path.Combine(Watched, "attempt" + attempt); Write(folder, 0);
            using var context = new ConfigSnapshotTests.SingleThreadContext();
            using var service = new WatcherService(Watched, context);
            var clock = Stopwatch.StartNew();
            var writes = new ConcurrentQueue<long>();
            long published = -1;
            service.Items.CollectionChanged += (_, _) => Interlocked.CompareExchange(ref published, clock.ElapsedMilliseconds, -1);
            var writer = Task.Run(async () =>
            {
                for (var i = 1; i <= 60; i++) { Write(folder, i); writes.Enqueue(clock.ElapsedMilliseconds); await Task.Delay(20); }
            });
            await writer;
            await Until(() => service.GetSnapshot().Any(x => x.Config.Value == 60));
            var first = Interlocked.Read(ref published);
            var times = writes.ToArray();
            Assert.True(first >= 0);
            // Was there a pause of a full quiet period between writes (or after the last one) before the first update?
            var marks = times.Where(x => x <= first).Append(first).ToArray();
            if (marks.Zip(marks.Skip(1), (a, b) => b - a).Any(x => x >= quietPeriodMs)) continue;
            Assert.True(first < times[^1], "The first update was only published after the writer finished.");
            return;
        }
        Assert.Fail("The writer kept stalling, so the debounce cap couldn't be checked.");
    }

    [Fact]
    public async Task ConfigFileNestedInsideAnotherModIsNeverListed()
    {
        // A full re-read doesn't look inside a folder that already has a config, so a file event mustn't list it either.
        var outer = Path.Combine(Watched, "outer"); Write(outer, 0);
        var nested = Path.Combine(outer, "nested"); Directory.CreateDirectory(nested);
        var other = Path.Combine(Watched, "other"); Write(other, 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var listed = false;
        service.Items.CollectionChanged += (_, _) => listed |= service.Items.Any(x => x.Path.StartsWith(nested, StringComparison.Ordinal));
        Write(nested, 5);
        Write(other, 1);
        await Until(() => service.GetSnapshot().Any(x => x.Config.Value == 1));
        context.Send(_ => { }, null);
        Assert.False(listed);
        Assert.Equal(2, service.GetSnapshot().Length);
    }

    [Fact]
    public async Task KnownDeletionIsAppliedEvenIfTheFolderCannotBeFullyListed()
    {
        var one = Path.Combine(Watched, "one"); Write(one, 1);
        Write(Path.Combine(Watched, "two"), 2);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        service.ReadOverride = () => throw new UnauthorizedAccessException("Unrelated folder can't be listed.");
        // Moving the folder out raises only a folder event, no event for the config file itself.
        Directory.Move(one, Path.Combine(_root, "gone"));
        await Until(() => service.GetSnapshot().Length == 1);
        Assert.Equal(2, service.GetSnapshot()[0].Config.Value);
    }

    [Fact]
    public async Task FileLockedPastTheRetryBudgetIsReadAgainLater()
    {
        var folder = Path.Combine(Watched, "one"); var path = Write(folder, 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new WatcherConfig { Scope = _scope, Value = 7 }));
        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Change the file while keeping it locked for longer than a read waits.
            held.SetLength(0); held.Write(json); held.Flush(true);
            await Task.Delay(1500);
        }
        await Until(() => service.GetSnapshot().Single().Config.Value == 7);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFullRefreshCannotUndoANewerFileUpdateOrDeletion(bool delete)
    {
        var folder = Path.Combine(Watched, "one"); var path = Write(folder, 0);
        Write(Path.Combine(Watched, "two"), 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = service.GetSnapshot().ToList();
        service.ReadOverride = () =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            return snapshot;
        };
        var old = Task.Run(service.ForceRefresh);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (delete) File.Delete(path); else Write(folder, 1);
            await Until(() => delete ? service.GetSnapshot().Length == 1 : service.GetSnapshot().Any(x => x.Config.Value == 1));
        }
        finally { release.Set(); }
        await old;
        Assert.Equal(delete ? 1 : 2, service.GetSnapshot().Length);
        if (!delete) Assert.Equal(1, service.GetSnapshot().Single(x => x.Path == path).Config.Value);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, deadline.Token);
    }
    // Holds callbacks posted to it until RunQueued is called; Send runs immediately on the calling thread.
    private sealed class HeldContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object State)> _queue = new();
        public TaskCompletionSource Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Post(SendOrPostCallback callback, object state) { _queue.Enqueue((callback, state)); Queued.TrySetResult(); }
        public override void Send(SendOrPostCallback callback, object state) => callback(state);
        public void RunQueued() { while (_queue.TryDequeue(out var item)) item.Callback(item.State); }
    }

    private sealed class WatcherService : ConfigServiceBase<WatcherConfig>
    {
        public Func<List<PathTuple<WatcherConfig>>> ReadOverride;
        public WatcherService(string root, SynchronizationContext context) =>
            Initialize(root, ModConfig.ConfigFileName, () => ReadOverride?.Invoke() ?? ConfigReader<WatcherConfig>.ReadConfigurations(root,
                ModConfig.ConfigFileName, maxDepth: int.MaxValue, minDepth: 2, recurseOnFound: false), context);
    }
}

public class WatcherConfig : IConfig<WatcherConfig>
{
    public static readonly ConcurrentDictionary<string, int> Reads = new();
    public string Scope { get; set; } = "";
    public int Value { get; set; }
    public override bool Equals(object obj) => obj is WatcherConfig other && Scope == other.Scope && Value == other.Value;
    public override int GetHashCode() => HashCode.Combine(Scope, Value);
    public void SanitizeConfig() => Reads.AddOrUpdate(Scope, 1, (_, value) => value + 1);
    public static JsonTypeInfo<WatcherConfig> GetJsonTypeInfo(out bool serialize) { serialize = false; return null; }
    public JsonTypeInfo<WatcherConfig> GetJsonTypeInfoNet5(out bool serialize) => GetJsonTypeInfo(out serialize);
}
