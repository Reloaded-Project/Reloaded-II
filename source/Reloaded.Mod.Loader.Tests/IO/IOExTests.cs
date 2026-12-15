using IOEx = Reloaded.Mod.Loader.IO.Utility.IOEx;

namespace Reloaded.Mod.Loader.Tests.IO;

public class IOExTests
{
    // Fail instead of hanging forever if this regresses
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly string MissingFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
    private static readonly string MissingDirFile = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}", ModConfig.ConfigFileName);

    [Fact]
    public Task OpenFile_MissingFile_Throws() => Assert.ThrowsAsync<FileNotFoundException>(() =>
        Task.Run(() => IOEx.OpenFile(MissingFile, FileMode.Open, FileAccess.Read)).WaitAsync(Timeout));

    [Fact]
    public Task OpenFile_MissingDirectory_Throws() => Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
        Task.Run(() => IOEx.OpenFile(MissingDirFile, FileMode.Create, FileAccess.Write)).WaitAsync(Timeout));

    [Fact]
    public Task OpenFileAsync_MissingDirectory_Throws() => Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
        IOEx.OpenFileAsync(MissingDirFile, FileMode.Open, FileAccess.Read).WaitAsync(Timeout));

    [Fact]
    public async Task TryReadConfiguration_MissingFile_ReturnsFalse() => Assert.False(await
        Task.Run(() => ConfigReader<ModConfig>.TryReadConfiguration(MissingDirFile, out _)).WaitAsync(Timeout));
}
