using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;

namespace Reloaded.Mod.Loader.Tests.IO;

public class ConfigWatcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reloaded-watcher-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _scope = Guid.NewGuid().ToString("N");
    private string Watched => Path.Combine(_root, "watched");
    public ConfigWatcherTests() => Directory.CreateDirectory(Watched);
    public void Dispose() => Directory.Delete(_root, true);
    private string Write(string folder, int value)
    {
        var path = Path.Combine(folder, ModConfig.ConfigFileName);
        IConfig<WatcherConfig>.ToPath(new() { Scope = _scope, Value = value }, path);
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
        var folder = Path.Combine(Watched, "one"); Write(folder, 0); Write(Path.Combine(Watched, "two"), 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var retained = service.GetSnapshot().Single(x => Path.GetFileName(Path.GetDirectoryName(x.Path)) == "two");
        WatcherConfig.Reads[_scope] = 0;
        for (var i = 1; i <= 30; i++) Write(folder, i);
        File.WriteAllText(Path.Combine(folder, "unrelated.json"), "{}");
        await Until(() => service.GetSnapshot().Any(x => x.Config.Value == 30));
        await Task.Delay(250);
        Assert.InRange(WatcherConfig.Reads[_scope], 1, 10);
        Assert.Contains(service.GetSnapshot(), x => ReferenceEquals(x, retained));
    }

    [Fact]
    public async Task DisposingPendingChangesPreventsLaterPublication()
    {
        var folder = Path.Combine(Watched, "one"); Write(folder, 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var events = 0; service.Items.CollectionChanged += (_, _) => Interlocked.Increment(ref events);
        Write(folder, 1); service.Dispose();
        await Task.Delay(250);
        Assert.Equal(0, Volatile.Read(ref events));
        Assert.Equal(0, Assert.Single(service.GetSnapshot()).Config.Value);
    }

    [Fact]
    public async Task ContinuousWritesPublishBeforeTheWriterFinishes()
    {
        var folder = Path.Combine(Watched, "one"); Write(folder, 0);
        using var context = new ConfigSnapshotTests.SingleThreadContext();
        using var service = new WatcherService(Watched, context);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Items.CollectionChanged += (_, _) => first.TrySetResult();
        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 60; i++) { Write(folder, i); await Task.Delay(20); }
        });
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(writer.IsCompleted);
        }
        finally { await writer; }
        await Until(() => service.GetSnapshot().Any(x => x.Config.Value == 60));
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
