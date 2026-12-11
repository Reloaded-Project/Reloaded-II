using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Reloaded.Mod.Loader.Tests.IO;

public class ConfigSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reloaded-snapshot-tests-" + Guid.NewGuid().ToString("N"));
    public ConfigSnapshotTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private PathTuple<ModConfig> Item(string id, string name = "original") => new(Path.Combine(_root, id, "ModConfig.json"), new() { ModId = id, ModName = name });

    [Fact]
    public void BulkSnapshotPublishesOneResetWithConsistentIndexes()
    {
        using var context = new SingleThreadContext();
        using var service = new SnapshotService(_root, context, new[] { Item("a"), Item("b"), Item("removed") });
        var retained = service.GetSnapshot()[0]; var events = 0;
        service.Items.CollectionChanged += (_, args) =>
        {
            Assert.Equal(context.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal(NotifyCollectionChangedAction.Reset, args.Action); events++;
            Assert.Equal(service.Items.Count, service.ItemsByPath.Count);
            Assert.Equal(service.Items.Count, service.ById.Count);
            foreach (var item in service.Items)
            {
                Assert.Same(item, service.ItemsByPath[item.Path]);
                Assert.Same(item, service.ItemsByFolder[Path.GetDirectoryName(item.Path)]);
                Assert.Same(item, service.ById[item.Config.ModId]);
            }
        };
        service.Next = new[] { Item("a"), Item("b", "edited"), Item("new") };
        service.ForceRefresh();
        Assert.Equal(1, events); Assert.Same(retained, service.GetSnapshot()[0]);
        Assert.Equal(new[] { "a", "b", "new" }, service.GetSnapshot().Select(x => x.Config.ModId));
        service.ForceRefresh(); Assert.Equal(1, events);
        Assert.False(service.ById.ContainsKey("removed"));
    }

    [Fact]
    public async Task ConcurrentRefreshAndSnapshotsDoNotExposePartialDictionaries()
    {
        using var context = new SingleThreadContext();
        using var service = new SnapshotService(_root, context, new[] { Item("a") });
        service.Items.CollectionChanged += (_, _) =>
        {
            Assert.Equal(context.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal(service.Items.Count, service.ItemsByPath.Count);
        };
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 60; i++)
            {
                service.Next = Enumerable.Range(0, 20).Select(n => Item(n.ToString(), worker + ":" + i)).ToArray();
                service.ForceRefresh();
                Assert.Equal(20, service.GetSnapshot().Length);
            }
        })));
    }

    [Fact]
    public async Task SlowOlderRefreshCannotRollBackANewerSnapshot()
    {
        using var context = new SingleThreadContext();
        using var service = new SnapshotService(_root, context, new[] { Item("a") });
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        service.Read = () =>
        {
            var snapshot = Volatile.Read(ref service.Next);
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            }
            return snapshot;
        };
        var old = Task.Run(service.ForceRefresh);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            service.Next = new[] { Item("a", "new"), Item("b") };
            service.ForceRefresh();
        }
        finally { release.Set(); }
        await old;
        Assert.Equal(2, service.GetSnapshot().Length);
        Assert.Equal("new", service.GetSnapshot().Single(x => x.Config.ModId == "a").Config.ModName);
    }

    [Fact]
    public void ReplacementAndRemovalUpdateRealModIdIndex()
    {
        var folder = Path.Combine(_root, "mod"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, ModConfig.ConfigFileName);
        IConfig<ModConfig>.ToPath(new() { ModId = "old" }, path);
        using var context = new SingleThreadContext();
        using var service = new ModConfigService(new LoaderConfig { ModConfigDirectory = _root }, context);
        IConfig<ModConfig>.ToPath(new() { ModId = "new" }, path);
        service.ForceRefresh();
        context.Send(_ =>
        {
            Assert.False(service.ItemsById.ContainsKey("old"));
            Assert.Same(service.Items.Single(), service.ItemsById["new"]);
        }, null);
        File.Delete(path); service.ForceRefresh();
        context.Send(_ => Assert.Empty(service.ItemsById), null);
    }

    [Fact]
    public async Task WatcherCreateUpdateRenameDeleteAndRefreshRunOnContext()
    {
        using var context = new SingleThreadContext();
        using var service = new ModConfigService(new LoaderConfig { ModConfigDirectory = _root }, context);
        service.Items.CollectionChanged += (_, _) =>
        {
            Assert.Equal(context.ThreadId, Environment.CurrentManagedThreadId);
            foreach (var item in service.Items) Assert.Same(item, service.ItemsById[item.Config.ModId]);
        };
        var folder = Path.Combine(_root, "one"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, ModConfig.ConfigFileName);
        IConfig<ModConfig>.ToPath(new() { ModId = "fixture", ModName = "original" }, path);
        await Until(() => service.GetSnapshot().Length == 1);
        IConfig<ModConfig>.ToPath(new() { ModId = "fixture", ModName = "edited" }, path);
        await Until(() => service.GetSnapshot().SingleOrDefault()?.Config.ModName == "edited");
        var renamed = Path.Combine(_root, "renamed"); Directory.Move(folder, renamed);
        await Until(() => service.GetSnapshot().Length == 1 && service.GetSnapshot()[0].Path.StartsWith(renamed, StringComparison.Ordinal));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(service.ForceRefresh)));
        Directory.Delete(renamed, true);
        await Until(() => service.GetSnapshot().Length == 0);
        context.Send(_ => Assert.Empty(service.ItemsById), null);
        Assert.Empty(context.Failures);
    }

    [Fact]
    public async Task DisposedServiceIgnoresFurtherFilesystemEvents()
    {
        using var context = new SingleThreadContext();
        var service = new SnapshotService(_root, context, Array.Empty<PathTuple<ModConfig>>());
        var events = 0; service.Items.CollectionChanged += (_, _) => events++;
        service.Dispose(); service.Dispose();
        var folder = Path.Combine(_root, "new"); Directory.CreateDirectory(folder);
        IConfig<ModConfig>.ToPath(new() { ModId = "new" }, Path.Combine(folder, ModConfig.ConfigFileName));
        await Task.Delay(150); Assert.Equal(0, events); Assert.Empty(context.Failures);
    }

    [Fact]
    public void BatchReplacementSupportsSelfEnumerationAndOneNotification()
    {
        var items = new BatchObservableCollection<int>(new[] { 1, 2, 3 }); var count = 0;
        items.CollectionChanged += (_, e) => { count++; Assert.Equal(NotifyCollectionChangedAction.Reset, e.Action); };
        items.ReplaceAll(items); Assert.Equal(new[] { 1, 2, 3 }, items); Assert.Equal(1, count);
    }

    [Fact]
    public void PathIdentityFollowsHostFilesystem()
    {
        using var context = new SingleThreadContext();
        var first = Item("folder"); var second = Item("FOLDER"); second.Config.ModId = "other.id";
        using var service = new SnapshotService(_root, context, new[] { first, second });
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, service.GetSnapshot().Length);
    }

    [Fact]
    public void MissingUserConfigsAreCreatedInConfiguredFolderBeforeConstructorReturns()
    {
        var mods = Path.Combine(_root, "Mods"); var users = Path.Combine(_root, "User");
        Directory.CreateDirectory(Path.Combine(mods, "fixture")); Directory.CreateDirectory(users);
        IConfig<ModConfig>.ToPath(new() { ModId = "test.fixture" }, Path.Combine(mods, "fixture", ModConfig.ConfigFileName));
        var config = new LoaderConfig { ModConfigDirectory = mods, ModUserConfigDirectory = users };
        using var context = new SingleThreadContext();
        using var modService = new ModConfigService(config, context);
        using var userService = new ModUserConfigService(config, modService, context);
        var item = Assert.Single(userService.GetSnapshot());
        Assert.StartsWith(users, item.Path); Assert.Equal("test.fixture", item.Config.ModId);
        context.Send(_ => Assert.Same(item, userService.ItemsById["test.fixture"]), null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenConfigReaderDoesNotBlockAtomicSaveAndKeepsItsOriginalSnapshot(bool async)
    {
        var path = Path.Combine(_root, "config.json"); File.WriteAllText(path, "{\"Number\":42}");
        HoldingConverter.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(); HoldingConverter.Release = release;
        var read = Task.Run(async () => async ? await IConfig<HoldingConfig>.FromPathAsync(path) : IConfig<HoldingConfig>.FromPath(path));
        try
        {
            await HoldingConverter.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await IConfig<TestConfig>.ToPathAsync(new() { Number = 99 }, path);
        }
        finally { release.Set(); }
        Assert.Equal(42, (await read.WaitAsync(TimeSpan.FromSeconds(5))).Number);
        Assert.Equal(99, IConfig<TestConfig>.FromPath(path).Number);
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CancellingCommitWaitingForOwnReaderPreservesOriginalAndReleasesCoordination()
    {
        var path = Path.Combine(_root, "config.json"); File.WriteAllText(path, "{\"Number\":42}");
        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var readerCancel = new CancellationTokenSource())
        using (var writerCancel = new CancellationTokenSource(100))
        {
            var read = IConfig<TestConfig>.FromPathAsync(path, readerCancel.Token);
            Assert.False(read.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IConfig<TestConfig>.ToPathAsync(new() { Number = 99 }, path, writerCancel.Token));
            readerCancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        Assert.Equal(42, IConfig<TestConfig>.FromPath(path).Number);
        await IConfig<TestConfig>.ToPathAsync(new() { Number = 100 }, path);
        Assert.Equal(100, IConfig<TestConfig>.FromPath(path).Number);
        Assert.Single(Directory.GetFiles(_root));
    }

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    private sealed class SnapshotService : ConfigServiceBase<ModConfig>
    {
        public PathTuple<ModConfig>[] Next;
        public Func<PathTuple<ModConfig>[]> Read;
        public Dictionary<string, PathTuple<ModConfig>> ById { get; } = new();
        public SnapshotService(string root, SynchronizationContext context, PathTuple<ModConfig>[] items)
        { Next = items; Initialize(root, ModConfig.ConfigFileName, () => (Read?.Invoke() ?? Volatile.Read(ref Next)).ToList(), context); }
        protected override void OnSnapshotApplied(IReadOnlyList<PathTuple<ModConfig>> items)
        { ById.Clear(); foreach (var item in items) ById[item.Config.ModId] = item; }
    }

    internal sealed class SingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        public int ThreadId => _thread.ManagedThreadId;
        public ConcurrentQueue<Exception> Failures { get; } = new();
        public SingleThreadContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var action in _queue.GetConsumingEnumerable())
                    try { action(); } catch (Exception error) { Failures.Enqueue(error); }
            }) { IsBackground = true };
            _thread.Start();
        }
        public override void Post(SendOrPostCallback callback, object state) => _queue.Add(() => callback(state));
        public override void Send(SendOrPostCallback callback, object state)
        {
            if (Environment.CurrentManagedThreadId == ThreadId) { callback(state); return; }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ => { try { callback(state); done.SetResult(); } catch (Exception error) { done.SetException(error); } }, null);
            done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
        public void Dispose()
        { _queue.CompleteAdding(); Assert.True(_thread.Join(5000)); _queue.Dispose(); Assert.Empty(Failures); }
    }
}

[JsonConverter(typeof(HoldingConverter))]
public class HoldingConfig : IConfig<HoldingConfig>
{
    public int Number { get; set; }
    public static JsonTypeInfo<HoldingConfig> GetJsonTypeInfo(out bool serialize) { serialize = false; return null; }
    public JsonTypeInfo<HoldingConfig> GetJsonTypeInfoNet5(out bool serialize) => GetJsonTypeInfo(out serialize);
}
public class HoldingConverter : JsonConverter<HoldingConfig>
{
    public static TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static ManualResetEventSlim Release = null;
    public override HoldingConfig Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var number = doc.RootElement.GetProperty("Number").GetInt32();
        Started.TrySetResult();
        if (!Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test reader was not released.");
        return new() { Number = number };
    }
    public override void Write(Utf8JsonWriter writer, HoldingConfig value, JsonSerializerOptions options) => throw new NotSupportedException();
}
