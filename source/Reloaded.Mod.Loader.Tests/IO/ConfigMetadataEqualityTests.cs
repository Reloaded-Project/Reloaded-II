namespace Reloaded.Mod.Loader.Tests.IO;

public class ConfigMetadataEqualityTests
{
    private static object Read(int kind, string data) => kind switch
    {
        0 => JsonSerializer.Deserialize<ModConfig>("{\"ModId\":\"fixture\",\"PluginData\":" + data + "}"),
        1 => JsonSerializer.Deserialize<ApplicationConfig>("{\"AppId\":\"fixture\",\"PluginData\":" + data + "}"),
        _ => JsonSerializer.Deserialize<ModUserConfig>("{\"ModId\":\"fixture\",\"PluginData\":" + data + "}")
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void IndependentlyParsedMetadataHasValueEqualityAndCompatibleHash(int kind)
    {
        const string data = "{\"test\":{\"array\":[1,\"a\",true,null,{\"value\":false}]}}";
        var first = Read(kind, data); var second = Read(kind, data);
        Assert.Equal(first, second); Assert.Equal(second, first);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Single(new HashSet<object> { first, second });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ObjectPropertyOrderAndWhitespaceDoNotChangeMetadata(int kind)
    {
        var a = Read(kind, "{\"first\":{\"x\":1,\"y\":[2,3]},\"second\":\"x\"}");
        var b = Read(kind, "{ \"second\" : \"x\", \"first\" : { \"y\":[2, 3], \"x\":1 } }");
        Assert.Equal(a, b); Assert.Equal(b, a);
    }

    [Theory]
    [InlineData("{\"x\":[1,2]}", "{\"x\":[2,1]}")]
    [InlineData("{\"x\":true}", "{\"x\":false}")]
    [InlineData("{\"x\":null}", "{}")]
    [InlineData("{\"x\":1}", "{\"X\":1}")]
    [InlineData("{\"x\":9007199254740992}", "{\"x\":9007199254740993}")]
    [InlineData("{\"x\":1}", "{\"x\":1.0}")]
    [InlineData("{\"x\":{\"a\":1,\"a\":1}}", "{\"x\":{\"a\":1,\"b\":1}}")]
    public void RealOrAmbiguousMetadataChangesAreNotHidden(string first, string second)
    {
        for (var kind = 0; kind < 3; kind++)
        {
            var a = Read(kind, first); var b = Read(kind, second);
            Assert.NotEqual(a, b); Assert.NotEqual(b, a);
        }
    }

    [Fact]
    public void NonMetadataChangesRemainVisible()
    {
        var a = (ModConfig)Read(0, "{\"x\":1}"); var b = (ModConfig)Read(0, "{\"x\":1}");
        b.ModName = "edited"; Assert.NotEqual(a, b);
        var c = (ApplicationConfig)Read(1, "{}"); var d = (ApplicationConfig)Read(1, "{}");
        d.EnabledMods = new[] { "new.mod" }; Assert.NotEqual(c, d);
    }

    [Fact]
    public void RuntimePluginValuesRetainTheirOwnEqualityRules()
    {
        var a = (ModConfig)Read(0, "{}"); var b = (ModConfig)Read(0, "{}");
        var shared = new object(); a.PluginData["x"] = shared; b.PluginData["x"] = shared;
        Assert.Equal(a, b);
        b.PluginData["x"] = new object(); Assert.NotEqual(a, b);
    }

    [Fact]
    public void DictionaryKeyComparisonIsOrdinalAndSymmetric()
    {
        var a = (ModConfig)Read(0, "{}"); var b = (ModConfig)Read(0, "{}");
        a.PluginData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Key"] = 1 };
        b.PluginData["key"] = 1;
        Assert.NotEqual(a, b); Assert.NotEqual(b, a);
    }

    [Fact]
    public void UnchangedParsedRefreshRetainsInstancesAndRaisesNoCollectionEvents()
    {
        const int count = 500;
        var before = Enumerable.Range(0, count).Select(i => new PathTuple<ModConfig>("mod/" + i, (ModConfig)Read(0, "{\"nested\":[1,2]}"))).ToArray();
        var after = Enumerable.Range(0, count).Select(i => new PathTuple<ModConfig>("mod/" + i, (ModConfig)Read(0, "{\"nested\":[1,2]}"))).ToArray();
        var items = new ObservableCollection<PathTuple<ModConfig>>(before); var events = 0;
        items.CollectionChanged += (_, _) => events++;
        Collections.ModifyObservableCollection(items, after);
        Assert.Equal(0, events); Assert.Equal(count, items.Count);
        for (var i = 0; i < count; i++) Assert.Same(before[i], items[i]);
        after[4].Config.ModName = "edited";
        Collections.ModifyObservableCollection(items, after);
        Assert.Equal(2, events); Assert.Contains(after[4], items); Assert.DoesNotContain(before[4], items);
    }

    [Fact]
    public void SubdirectoryDisplayPathDoesNotAffectEquality()
    {
        // A file reread doesn't know the mod's subfolder until it's published; that alone shouldn't count as a change.
        var nested = (ModConfig)Read(0, "{}"); nested.ModSubDirs = "group";
        var reread = (ModConfig)Read(0, "{}");
        Assert.Equal(nested, reread); Assert.Equal(reread, nested);
    }

    [Fact]
    public void LargeMetadataObjectsCompareByValue()
    {
        var properties = Enumerable.Range(0, 2000).Select(i => $"\"p{i}\":{i}").ToArray();
        var a = Read(0, "{" + string.Join(",", properties) + "}");
        var b = Read(0, "{" + string.Join(",", Enumerable.Reverse(properties)) + "}");
        Assert.Equal(a, b);
        var c = Read(0, "{" + string.Join(",", properties.Take(1999).Append("\"p1999\":0")) + "}");
        Assert.NotEqual(a, c);
    }
}