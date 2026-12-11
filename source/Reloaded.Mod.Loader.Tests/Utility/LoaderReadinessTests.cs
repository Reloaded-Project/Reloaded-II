extern alias server;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Reloaded.Mod.Launcher.Lib.Utility;
using MappedFile = server::Reloaded.Mod.Loader.IPC.ReloadedMappedFile;
using State = server::Reloaded.Mod.Loader.IPC.ReloadedLoaderState;
using Status = server::Reloaded.Mod.Loader.IPC.LoaderInitializationStatus;

namespace Reloaded.Mod.Loader.Tests.Utility;

public class LoaderReadinessTests
{
    [Fact]
    public void NoticeThresholdDoesNotReleaseLoadingApplication()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var notice = false;
        var readyRead = false;
        LoaderInitializationWaiter.Wait(() =>
        {
            if (!notice) return Current(Status.Loading);
            readyRead = true;
            return Current(Status.Ready);
        }, () => false, () => "failure", 10, 1, cancel.Token,
            new ProgressSink(p => notice |= p.IsTakingLonger));
        Assert.True(notice);
        Assert.True(readyRead);
    }

    [Theory]
    [InlineData(Status.Ready)]
    [InlineData(Status.Deferred)]
    public void ExplicitReadyOrDeferredCanProceed(Status status)
    {
        LoaderInitializationWaiter.Wait(() => Current(status), () => false, () => "failure", 0, 1,
            CancellationToken.None, null);
    }

    [Fact]
    public void LegacyReadyIsAccepted()
    {
        LoaderInitializationWaiter.Wait(() => new State { IsInitialized = true }, () => false,
            () => "failure", 0, 1, CancellationToken.None, null);
    }

    [Fact]
    public void VersionedLoadingDoesNotTrustLegacyReadyFlag()
    {
        var reads = 0;
        LoaderInitializationWaiter.Wait(() =>
        {
            var state = Current(++reads < 5 ? Status.Loading : Status.Ready);
            state.IsInitialized = true;
            return state;
        }, () => false, () => "failure", 0, 1, CancellationToken.None, null);
        Assert.Equal(5, reads);
    }

    [Fact]
    public void FailurePropagatesItsMessage()
    {
        var state = Current(Status.Failed);
        state.IsInitialized = true;
        var error = Assert.Throws<InvalidOperationException>(() => LoaderInitializationWaiter.Wait(
            () => state, () => false, () => "synthetic initialization failure", 0, 1, CancellationToken.None, null));
        Assert.Equal("synthetic initialization failure", error.Message);
    }

    [Fact]
    public void ProcessExitDoesNotReportSuccess()
    {
        Assert.Throws<InvalidOperationException>(() => LoaderInitializationWaiter.Wait(
            () => throw new Exception("Must not read a departed process"), () => true,
            () => "failure", 0, 1, CancellationToken.None, null));
    }

    [Fact]
    public void MissingMappingCanBeCancelled()
    {
        using var cancel = new CancellationTokenSource();
        var reads = 0;
        Assert.Throws<OperationCanceledException>(() => LoaderInitializationWaiter.Wait(() =>
        {
            if (++reads == 3) cancel.Cancel();
            return null;
        }, () => false, () => "failure", 0, 1, cancel.Token, null));
        Assert.Equal(3, reads);
    }

    [Fact]
    public void PreCancelledWaitDoesNotReadOrInspectTheProcess()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => LoaderInitializationWaiter.Wait(
            () => throw new Exception("read"), () => throw new Exception("process"),
            () => "failure", 0, 1, cancel.Token, null));
    }

    [Theory]
    [InlineData(2, Status.Ready)]
    [InlineData(1, (Status)99)]
    public void UnsupportedProtocolOrStateNeverReportsReady(int version, Status status)
    {
        var state = new State { ProtocolVersion = version, Status = status, IsInitialized = true };
        Assert.Throws<InvalidOperationException>(() => LoaderInitializationWaiter.Wait(
            () => state, () => false, () => "failure", 0, 1, CancellationToken.None, null));
    }

    private static State Current(Status status) => new() { ProtocolVersion = State.CurrentProtocolVersion, Status = status };
    private sealed class ProgressSink(Action<LoaderInitializationProgress> report) : IProgress<LoaderInitializationProgress>
    {
        public void Report(LoaderInitializationProgress value) => report(value);
    }
}

public class LoaderMappingOwnershipTests
{
    // Negative IDs name test-owned mappings without colliding with a real process mapping.
    private static int _mappingId = -System.Environment.ProcessId;
    private static int NextMappingId() => Interlocked.Decrement(ref _mappingId);
    [Fact]
    public void LegacyLayoutAndMappingSizeArePreserved()
    {
        Assert.Equal(4096, Marshal.SizeOf<State>());
        Assert.Equal(0, Marshal.OffsetOf<State>(nameof(State.Port)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<State>(nameof(State.IsInitialized)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<State>(nameof(State.ProtocolVersion)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<State>(nameof(State.Status)).ToInt32());
    }

    [Fact]
    public void ReadersDoNotCreateMappingsAndKeepOnlyTheirOwnReference()
    {
        var pid = NextMappingId();
        Assert.False(MappedFile.TryOpenExisting(pid, out _));
        Assert.False(MappedFile.Exists(pid));
        using (var owner = new MappedFile(pid))
        {
            owner.BeginInitialization();
            owner.SetPort(1234);
            Assert.True(MappedFile.TryOpenExisting(pid, out var reader));
            using (reader)
            {
                owner.SetInitializationStatus(Status.Deferred);
                var state = reader.GetState();
                Assert.Equal(Status.Deferred, state.Status);
                Assert.True(state.IsInitialized);
                Assert.Equal(1234, state.Port);
                owner.Dispose();
                Assert.True(MappedFile.Exists(pid));
            }
        }
        Assert.False(MappedFile.Exists(pid));
    }

    [Fact]
    public void FailureMessageIsBoundedAndPreservesUnicode()
    {
        var pid = NextMappingId();
        using var owner = new MappedFile(pid);
        owner.BeginInitialization();
        owner.SetInitializationStatus(Status.Ready);
        var message = "🩷 " + new string('é', 2000);
        owner.SetInitializationStatus(Status.Failed, message);
        Assert.True(MappedFile.TryOpenExisting(pid, out var reader));
        using (reader)
        {
            Assert.Equal(Status.Failed, reader.GetState().Status);
            Assert.False(reader.GetState().IsInitialized);
            Assert.Equal(message.Substring(0, State.MaximumFailureCharacters), reader.GetFailureMessage());
        }
    }

    [Fact]
    public void RepeatedProbesAndReadersReleaseNativeHandlesWithoutForcedGc()
    {
        var pid = NextMappingId();
        using var owner = new MappedFile(pid);
        using var process = Process.GetCurrentProcess();
        for (var i = 0; i < 20; i++) Probe();
        process.Refresh();
        var before = process.HandleCount;
        for (var i = 0; i < 2000; i++) Probe();
        process.Refresh();
        Assert.True(process.HandleCount - before <= 8, $"Handle count grew from {before} to {process.HandleCount}.");
        void Probe()
        {
            Assert.True(MappedFile.Exists(pid));
            Assert.True(MappedFile.TryOpenExisting(pid, out var reader));
            using (reader) Assert.Equal(0, reader.GetState().Port);
        }
    }
}
