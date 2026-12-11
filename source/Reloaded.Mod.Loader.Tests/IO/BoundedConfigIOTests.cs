using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using IOEx = Reloaded.Mod.Loader.IO.Utility.IOEx;

namespace Reloaded.Mod.Loader.Tests.IO;

public class BoundedConfigIOTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reloaded-io-tests-" + Guid.NewGuid().ToString("N"));
    public BoundedConfigIOTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private string PathFor(string name = "config.json") => Path.GetFullPath(Path.Combine(_root, name));
    private string FileWith(string text = "{\"Number\":42}", string name = "config.json")
    { var path = PathFor(name); Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, text); return path; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOpenAndMoveFailImmediately(bool async)
    {
        var watch = Stopwatch.StartNew();
        if (async)
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() => IOEx.OpenFileAsync(PathFor("missing"), FileMode.Open));
            await Assert.ThrowsAsync<FileNotFoundException>(() => IOEx.MoveFileAsync(PathFor("missing"), PathFor("target")));
        }
        else
        {
            Assert.Throws<FileNotFoundException>(() => IOEx.OpenFile(PathFor("missing"), FileMode.Open));
            Assert.Throws<FileNotFoundException>(() => IOEx.MoveFile(PathFor("missing"), PathFor("target")));
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Throws<FileNotFoundException>(() => IOEx.TryOpenOrCreateFileStream(PathFor("missing"), FileMode.Open));
        Assert.Throws<FileNotFoundException>(() => IOEx.TryMoveFile(PathFor("missing"), PathFor("target")));
        Assert.False(IOEx.CheckFileAccess(PathFor("missing")));
    }

    [Theory]
    [InlineData(false, "{")]
    [InlineData(true, "{")]
    [InlineData(false, "null")]
    [InlineData(true, "null")]
    [InlineData(false, "[]")]
    [InlineData(true, "[]")]
    [InlineData(false, "{\"Number\":\"bad\"}")]
    [InlineData(true, "{\"Number\":\"bad\"}")]
    public async Task InvalidJsonFailsFastWithPath(bool async, string contents)
    {
        var path = FileWith(contents); var watch = Stopwatch.StartNew();
        var error = async ? await Assert.ThrowsAsync<JsonException>(() => IConfig<TestConfig>.FromPathAsync(path))
            : Assert.Throws<JsonException>(() => IConfig<TestConfig>.FromPath(path));
        Assert.Contains(path, error.Message); Assert.IsType<JsonException>(error.InnerException);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConverterFailureIsNotRetried(bool async)
    {
        ThrowingConverter.Reads = 0; var path = FileWith("{}");
        if (async) await Assert.ThrowsAsync<JsonException>(() => IConfig<ConverterConfig>.FromPathAsync(path));
        else Assert.Throws<JsonException>(() => IConfig<ConverterConfig>.FromPath(path));
        Assert.Equal(1, ThrowingConverter.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallbackAndGeneratedConfigsRoundTripAndSanitize(bool async)
    {
        var fallbackPath = PathFor(); var generatedPath = PathFor("ModConfig.json");
        var fallback = new TestConfig { Number = 29 }; var generated = new ModConfig { ModId = "test.fixture", ModName = "fixture" };
        TestConfig read; ModConfig mod;
        if (async)
        {
            await IConfig<TestConfig>.ToPathAsync(fallback, fallbackPath);
            await IConfig<ModConfig>.ToPathAsync(generated, generatedPath);
            read = await IConfig<TestConfig>.FromPathAsync(fallbackPath);
            mod = await IConfig<ModConfig>.FromPathAsync(generatedPath);
        }
        else
        {
            IConfig<TestConfig>.ToPath(fallback, fallbackPath); IConfig<ModConfig>.ToPath(generated, generatedPath);
            read = IConfig<TestConfig>.FromPath(fallbackPath); mod = IConfig<ModConfig>.FromPath(generatedPath);
        }
        Assert.Equal(29, read.Number); Assert.Equal(1, read.Sanitized); Assert.Equal("test.fixture", mod.ModId);
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDefaultsAreSanitizedButAccessErrorsAreNotDefaults(bool async)
    {
        var missing = PathFor("absent/absent.json");
        var result = async ? await IConfig<TestConfig>.FromPathAsyncOrDefault(missing) : IConfig<TestConfig>.FromPathOrDefault(missing);
        Assert.Equal(1, result.Sanitized);
        if (async) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => IConfig<TestConfig>.FromPathAsyncOrDefault(_root));
        else Assert.Throws<UnauthorizedAccessException>(() => IConfig<TestConfig>.FromPathOrDefault(_root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyFileWriteIsDeniedImmediately(bool async)
    {
        var path = FileWith(); File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var watch = Stopwatch.StartNew();
            if (async) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => IOEx.OpenFileAsync(path, FileMode.Open, FileAccess.Write));
            else Assert.Throws<UnauthorizedAccessException>(() => IOEx.OpenFile(path, FileMode.Open, FileAccess.Write));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
            Assert.False(IOEx.CheckFileAccess(path));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldSharingConflictIsBounded(bool async)
    {
        var path = FileWith(); using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Null(IOEx.TryOpenOrCreateFileStream(path)); var watch = Stopwatch.StartNew();
        if (async) await Assert.ThrowsAsync<IOException>(() => IOEx.OpenFileAsync(path));
        else Assert.Throws<IOException>(() => IOEx.OpenFile(path));
        Assert.InRange(watch.Elapsed.TotalMilliseconds, 900, 3000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedSharingConflictSucceeds(bool async)
    {
        var path = FileWith(); using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var task = async ? IOEx.OpenFileAsync(path) : Task.Run(() => IOEx.OpenFile(path));
        await Task.Delay(100); Assert.False(task.IsCompleted); held.Dispose();
        using var opened = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(path, opened.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationInterruptsSharingWaitAndDoesNotReturnNull(bool async)
    {
        var path = FileWith(); using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancel = new CancellationTokenSource(75); var watch = Stopwatch.StartNew();
        if (async) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOEx.OpenFileAsync(path, token: cancel.Token));
        else Assert.ThrowsAny<OperationCanceledException>(() => IOEx.OpenFile(path, token: cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task PreCancellationDoesNotCreateFilesOrClaimMoveSuccess()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => IOEx.OpenFile(PathFor(), token: cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOEx.OpenFileAsync(PathFor(), token: cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => IOEx.TryMoveFile(PathFor(), PathFor("to"), cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => IOEx.MoveFile(PathFor(), PathFor("to"), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOEx.MoveFileAsync(PathFor(), PathFor("to"), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IConfig<TestConfig>.ToPathAsync(new(), PathFor("new/config.json"), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IConfig<TestConfig>.FromPathAsyncOrDefault(PathFor(), cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => IConfig<TestConfig>.FromPath(PathFor(), cancel.Token));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void DiscoveryReportsBadPathAndPreservesValidConfigs()
    {
        var bad = FileWith("{", "bad/config.json"); FileWith(name: "good/config.json");
        var reports = new List<(string, Exception)>();
        void Report(string path, Exception error) => reports.Add((path, error));
        ConfigReadDiagnostics.ReadFailed += Report;
        try
        {
            var configs = ConfigReader<TestConfig>.ReadConfigurations(_root, "config.json", maxDepth: 2);
            Assert.Single(configs); Assert.Equal(42, configs[0].Config.Number);
            var report = Assert.Single(reports); Assert.Equal(bad, report.Item1); Assert.IsType<JsonException>(report.Item2);
        }
        finally { ConfigReadDiagnostics.ReadFailed -= Report; }
    }

    [Fact]
    public void DiagnosticObserverFailureDoesNotDiscardValidConfigs()
    {
        FileWith("{", "bad/config.json"); FileWith(name: "good/config.json");
        void Report(string _, Exception __) => throw new InvalidOperationException("observer");
        ConfigReadDiagnostics.ReadFailed += Report;
        try { Assert.Single(ConfigReader<TestConfig>.ReadConfigurations(_root, "config.json", maxDepth: 2)); }
        finally { ConfigReadDiagnostics.ReadFailed -= Report; }
    }

    [Fact]
    public void DiscoveryCancellationThrowsInsteadOfReturningPartialResults()
    {
        FileWith("{", "bad/config.json"); FileWith(name: "good/config.json"); using var cancel = new CancellationTokenSource();
        void Report(string _, Exception __) => cancel.Cancel();
        ConfigReadDiagnostics.ReadFailed += Report;
        try { Assert.ThrowsAny<OperationCanceledException>(() => ConfigReader<TestConfig>.ReadConfigurations(_root, "config.json", cancel.Token, maxDepth: 2)); }
        finally { ConfigReadDiagnostics.ReadFailed -= Report; }
        Assert.ThrowsAny<OperationCanceledException>(() => IOEx.GetFilesEx(_root, "config.json", 10, 1, true, cancel.Token));
    }

    [Fact]
    public void DiscoveryCancellationReachesLockedConfigRead()
    {
        var path = FileWith(); using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancel = new CancellationTokenSource(75);
        Assert.ThrowsAny<OperationCanceledException>(() => ConfigReader<TestConfig>.ReadConfigurations(_root, "config.json", cancel.Token, maxDepth: 2));
    }

    [Fact]
    public void DirectoryScanHonorsDepthAndRecursionPolicy()
    {
        var parent = FileWith(name: "parent/config.json");
        var child = FileWith(name: "parent/child/config.json");
        Assert.Equal(new[] { parent }, IOEx.GetFilesEx(_root, "config.json", 3, 2, false));
        Assert.Equal(new[] { parent, child }.Order(), IOEx.GetFilesEx(_root, "config.json", 3, 2, true).Order());
        Assert.Equal(new[] { parent }, IOEx.GetFilesEx(_root, "config.json", 2, 2, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReplacementCleansTemporaryFileAndPreservesDestination(bool async)
    {
        var destination = PathFor("existing"); Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "sentinel"), "preserve");
        var error = async ? await Record.ExceptionAsync(() => IConfig<TestConfig>.ToPathAsync(new(), destination))
            : Record.Exception(() => IConfig<TestConfig>.ToPath(new(), destination));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(_root)); Assert.Equal("preserve", File.ReadAllText(Path.Combine(destination, "sentinel")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SerializationFailureNeverReplacesOriginalAndCleansTemp(bool async)
    {
        var path = FileWith("original");
        if (async) await Assert.ThrowsAsync<InvalidOperationException>(() => IConfig<ConverterConfig>.ToPathAsync(new(), path));
        else Assert.Throws<InvalidOperationException>(() => IConfig<ConverterConfig>.ToPath(new(), path));
        Assert.Equal("original", File.ReadAllText(path)); Assert.Single(Directory.GetFiles(_root));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedReplacementFailsFastAndPreservesOriginal(bool async)
    {
        var path = FileWith(); var original = File.ReadAllText(path);
        using (var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var watch = Stopwatch.StartNew();
            if (async) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => IConfig<TestConfig>.ToPathAsync(new() { Number = 99 }, path));
            else Assert.Throws<UnauthorizedAccessException>(() => IConfig<TestConfig>.ToPath(new() { Number = 99 }, path));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        }
        Assert.Equal(original, File.ReadAllText(path)); Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task CancelledSerializationCleansTempAndPreservesOriginal()
    {
        var path = FileWith(); var original = File.ReadAllText(path);
        using var cancel = new CancellationTokenSource();
        CancellingConfig.DuringSerialize = () => { Assert.Equal(2, Directory.GetFiles(_root).Length); cancel.Cancel(); };
        try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IConfig<CancellingConfig>.ToPathAsync(new(), path, cancel.Token)); }
        finally { CancellingConfig.DuringSerialize = null; }
        Assert.Equal(original, File.ReadAllText(path)); Assert.Single(Directory.GetFiles(_root));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedMoveSourceIsBoundedAndPreserved(bool async)
    {
        var source = FileWith(); var target = PathFor("target.json");
        using (var held = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(IOEx.TryMoveFile(source, target)); var watch = Stopwatch.StartNew();
            if (async) await Assert.ThrowsAsync<IOException>(() => IOEx.MoveFileAsync(source, target));
            else Assert.Throws<IOException>(() => IOEx.MoveFile(source, target));
            Assert.InRange(watch.Elapsed.TotalMilliseconds, 900, 3000);
        }
        Assert.True(File.Exists(source)); Assert.False(File.Exists(target));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledMoveSourceWaitPreservesBothFiles(bool async)
    {
        var source = FileWith(); var target = FileWith("original target", "target.json");
        using (var held = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var cancel = new CancellationTokenSource(75);
            if (async) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOEx.MoveFileAsync(source, target, cancel.Token));
            else Assert.ThrowsAny<OperationCanceledException>(() => IOEx.MoveFile(source, target, cancel.Token));
        }
        Assert.True(File.Exists(source)); Assert.Equal("original target", File.ReadAllText(target));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedMoveSourceConflictCommitsWholeFile(bool async)
    {
        var source = FileWith(); var target = PathFor("target.json");
        using var held = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var task = async ? IOEx.MoveFileAsync(source, target) : Task.Run(() => IOEx.MoveFile(source, target));
        await Task.Delay(100); Assert.False(task.IsCompleted); held.Dispose(); await task;
        Assert.False(File.Exists(source)); Assert.Equal(42, IConfig<TestConfig>.FromPath(target).Number);
    }

}

public class TestConfig : IConfig<TestConfig>
{
    public int Number { get; set; }
    [JsonIgnore] public int Sanitized { get; private set; }
    public void SanitizeConfig() => Sanitized++;
    public static JsonTypeInfo<TestConfig> GetJsonTypeInfo(out bool serialize) { serialize = false; return null; }
    public JsonTypeInfo<TestConfig> GetJsonTypeInfoNet5(out bool serialize) => GetJsonTypeInfo(out serialize);
}

[JsonConverter(typeof(ThrowingConverter))]
public class ConverterConfig : IConfig<ConverterConfig>
{
    public static JsonTypeInfo<ConverterConfig> GetJsonTypeInfo(out bool serialize) { serialize = false; return null; }
    public JsonTypeInfo<ConverterConfig> GetJsonTypeInfoNet5(out bool serialize) => GetJsonTypeInfo(out serialize);
}
public class ThrowingConverter : JsonConverter<ConverterConfig>
{
    public static int Reads;
    public override ConverterConfig Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    { Reads++; throw new JsonException("controlled invalid config"); }
    public override void Write(Utf8JsonWriter writer, ConverterConfig value, JsonSerializerOptions options)
    { writer.WriteStartObject(); writer.WriteString("partial", "data"); throw new InvalidOperationException("controlled serialization failure"); }
}
public class WindowsTheoryAttribute : TheoryAttribute
{ public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Windows rename sharing semantics; Unix can replace an open inode."; } }

public class CancellingConfig : IConfig<CancellingConfig>
{
    public static Action DuringSerialize;
    public string Data { get { DuringSerialize?.Invoke(); return new string('x', 128000); } }
    public static JsonTypeInfo<CancellingConfig> GetJsonTypeInfo(out bool serialize) { serialize = false; return null; }
    public JsonTypeInfo<CancellingConfig> GetJsonTypeInfoNet5(out bool serialize) => GetJsonTypeInfo(out serialize);
}
