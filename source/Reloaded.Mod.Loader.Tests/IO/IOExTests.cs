using IOEx = Reloaded.Mod.Loader.IO.Utility.IOEx;

namespace Reloaded.Mod.Loader.Tests.IO;

public class IOExTests
{
    // Note: Missing files used to spin forever, so each call runs w/ a timeout to fail instead of hanging.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly string MissingDir = Path.Combine(Path.GetTempPath(), "r2-ioex-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public Task OpenFile_MissingFile_Throws()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        return AssertThrowsInTime<FileNotFoundException>(Task.Run(() => IOEx.OpenFile(path, FileMode.Open, FileAccess.Read)));
    }

    [Fact]
    public Task OpenFile_MissingDirectory_Throws()
    {
        var path = Path.Combine(MissingDir, "file.json");
        return AssertThrowsInTime<DirectoryNotFoundException>(Task.Run(() => IOEx.OpenFile(path, FileMode.Create, FileAccess.Write)));
    }

    [Fact]
    public Task OpenFileAsync_MissingDirectory_Throws()
    {
        var path = Path.Combine(MissingDir, "file.json");
        return AssertThrowsInTime<DirectoryNotFoundException>(IOEx.OpenFileAsync(path, FileMode.Open, FileAccess.Read));
    }

    [Fact]
    public async Task TryReadConfiguration_MissingFile_ReturnsFalse()
    {
        var path = Path.Combine(MissingDir, ModConfig.ConfigFileName);
        var task = Task.Run(() => ConfigReader<ModConfig>.TryReadConfiguration(path, out _));
        Assert.True(await Task.WhenAny(task, Task.Delay(Timeout)) == task, "Read of missing config did not return.");
        Assert.False(await task);
    }

    private static async Task AssertThrowsInTime<TException>(Task task) where TException : Exception
    {
        Assert.True(await Task.WhenAny(task, Task.Delay(Timeout)) == task, "Open of missing file did not return.");
        await Assert.ThrowsAsync<TException>(() => task);
    }
}
