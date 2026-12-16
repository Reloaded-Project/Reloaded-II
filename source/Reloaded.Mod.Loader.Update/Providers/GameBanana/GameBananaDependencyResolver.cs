namespace Reloaded.Mod.Loader.Update.Providers.GameBanana;

/// <summary>
/// Resolves for missing GameBanana dependencies.
/// </summary>
public class GameBananaDependencyResolver : IDependencyResolver
{
    /// <inheritdoc />
    public async Task<ModDependencyResolveResult> ResolveAsync(string packageId, Dictionary<string, object>? pluginData = null, CancellationToken token = default)
    {
        // If no mod config is provided, we cannot resolve.
        if (pluginData == null)
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId }};

        // If no dependency data is available, return none.
        if (!pluginData.TryGetValue(GameBananaDependencyMetadataWriter.PluginId, out DependencyResolverMetadata<GameBananaUpdateResolverFactory.GameBananaConfig> metadata))
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId } };

        // Try to get configuration for update.
        if (!metadata.IdToConfigMap.TryGetValue(packageId, out var gbConfig))
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId } };

        var result   = new ModDependencyResolveResult();
        var resolver = new GameBananaUpdateResolver(new GameBananaResolverConfiguration()
        {
            ItemId = (int)gbConfig.Config.ItemId,
            ModType = gbConfig.Config.ItemType
        }, new CommonPackageResolverSettings() { MetadataFileName = gbConfig.ReleaseMetadataName });

        try
        {
            await resolver.InitializeAsync();

            // InitializeAsync skips missing pages and metadata without throwing so we can end up with no versions
            // Report it as not found so the Index gets used as a fallback
            var versions = await resolver.GetPackageVersionsAsync(token);
            if (versions.Count <= 0)
                return ModDependencyResolveResult.FromError(packageId, new KeyNotFoundException(
                    $"No downloadable releases found on GameBanana item {gbConfig.Config.ItemId}. The site may be down."), nameof(GameBananaDependencyResolver));

            result.FoundDependencies.Add(new UpdateDownloadablePackage(resolver)
            {
                Id = packageId
            });
        }
        catch (Exception ex)
        {
            return ModDependencyResolveResult.FromError(packageId, ex, nameof(GameBananaDependencyResolver));
        }

        return result;
    }
}