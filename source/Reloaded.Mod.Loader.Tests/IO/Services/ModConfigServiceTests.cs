namespace Reloaded.Mod.Loader.Tests.IO.Services;

public class ModConfigServiceTests
{
    [Fact]
    public void GetMissingDependencies_WithDifferentCase_IsNotMissing()
    {
        // Arrange
        // This used to count as missing and got redownloaded on every launch until 'Stuck in Download Loop'
        using var modsFolder = new TemporaryFolderAllocation();
        WriteMod(modsFolder.FolderPath, new ModConfig() { ModId = "Test.Dependency" });
        WriteMod(modsFolder.FolderPath, new ModConfig() { ModId = "Test.Dependent", ModDependencies = new[] { "test.dependency" } });
        var service = CreateService(modsFolder.FolderPath);

        // Act
        var result = service.GetMissingDependencies();

        // Assert
        Assert.True(result.AllAvailable);
    }

    [Fact]
    public void GetMissingDependencies_WithMissingMod_IsMissing()
    {
        // Arrange
        using var modsFolder = new TemporaryFolderAllocation();
        WriteMod(modsFolder.FolderPath, new ModConfig() { ModId = "Test.Dependent", ModDependencies = new[] { "Test.Dependency" } });
        var service = CreateService(modsFolder.FolderPath);

        // Act
        var result = service.GetMissingDependencies();

        // Assert
        Assert.Single(result.Items);
        Assert.Equal("Test.Dependency", result.Items[0].Dependencies[0]);
    }

    private static ModConfigService CreateService(string modsFolder)
    {
        return new ModConfigService(new LoaderConfig() { ModConfigDirectory = modsFolder }, new NoWatcherEventsContext());
    }

    private static void WriteMod(string modsFolder, ModConfig config)
    {
        IConfig<ModConfig>.ToPath(config, Path.Combine(modsFolder, config.ModId, ModConfig.ConfigFileName));
    }

    /// <summary>
    /// Runs refreshes inline and drops file watcher events.
    /// Otherwise the watcher events from deleting the temp folder race each other on xUnit's context.
    /// </summary>
    private sealed class NoWatcherEventsContext : SynchronizationContext
    {
        public override void Send(SendOrPostCallback d, object state) => d(state);
        public override void Post(SendOrPostCallback d, object state) { }
    }
}
