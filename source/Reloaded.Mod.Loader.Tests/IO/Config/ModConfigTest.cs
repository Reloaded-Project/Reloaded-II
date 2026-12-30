namespace Reloaded.Mod.Loader.Tests.IO.Config;

public class ModConfigTest : IDisposable
{
    /* Setup Loader Config */
    public TestEnvironmoent TestEnvironmoent { get; set; } = new TestEnvironmoent();

    public void Dispose() => TestEnvironmoent?.Dispose();

    [Fact]
    public void GetNestedMissingDependencies()
    {
        var dependencies = ModConfig.GetDependencies(TestEnvironmoent.TestModConfigC);

        foreach (var missingDependency in TestEnvironmoent.NonexistingDependencies)
            Assert.Contains(missingDependency, dependencies.MissingConfigurations);
    }

    [Fact]
    public void GetNestedDependencies()
    {
        var dependencies = ModConfig.GetDependencies(TestEnvironmoent.TestModConfigC);

        Assert.Contains(TestEnvironmoent.TestModConfigA, dependencies.Configurations);
        Assert.Contains(TestEnvironmoent.TestModConfigB, dependencies.Configurations);
    }

    [Fact]
    public void SortMods()
    {
        var dependencies  = ModConfig.GetDependencies(TestEnvironmoent.TestModConfigC);
        var allMods       = new List<ModConfig>();

        allMods.Add(TestEnvironmoent.TestModConfigC);
        allMods.AddRange(dependencies.Configurations);
        allMods = ModConfig.SortMods(allMods);

        Assert.Equal(TestEnvironmoent.TestModConfigA, allMods[0]);
        Assert.Equal(TestEnvironmoent.TestModConfigB, allMods[1]);
        Assert.Equal(TestEnvironmoent.TestModConfigC, allMods[2]);
    }

    [Fact]
    public void SortMods_LoadsOptionalDependencyFirst()
    {
        var consumer   = new ModConfig { ModId = "Consumer", OptionalDependencies = new[] { "Dependency", "NotInstalled" } };
        var dependency = new ModConfig { ModId = "Dependency" };

        var sorted = ModConfig.SortMods(new[] { consumer, dependency });
        Assert.Equal(new[] { dependency, consumer }, sorted);
    }

    [Fact]
    public void SortMods_OptionalDependencyDoesNotBreakRequiredOrder()
    {
        var baseMod = new ModConfig { ModId = "Base", OptionalDependencies = new[] { "Addon" } };
        var library = new ModConfig { ModId = "Library", ModDependencies = new[] { "Base" } };
        var addon   = new ModConfig { ModId = "Addon", ModDependencies = new[] { "Library" } };

        var sorted = ModConfig.SortMods(new[] { baseMod, library, addon });
        Assert.Equal(new[] { baseMod, library, addon }, sorted);
    }

    [Fact]
    public void SortMods_OptionalDependencyLoopKeepsRequiredOrder()
    {
        var modC = new ModConfig { ModId = "C", OptionalDependencies = new[] { "A" } };
        var modA = new ModConfig { ModId = "A", OptionalDependencies = new[] { "B" } };
        var modB = new ModConfig { ModId = "B", ModDependencies = new[] { "C" } };

        var sorted = ModConfig.SortMods(new[] { modC, modA, modB });
        Assert.True(sorted.IndexOf(modC) < sorted.IndexOf(modB));
    }
}