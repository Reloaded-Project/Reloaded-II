using IPackageResolver = Sewer56.Update.Interfaces.IPackageResolver;

namespace Reloaded.Mod.Loader.Update.Providers.GitHub;

/// <summary>
/// Resolves for missing GitHub dependencies.
/// </summary>
public class GitHubDependencyResolver : IDependencyResolver
{
    /// <inheritdoc />
    public async Task<ModDependencyResolveResult> ResolveAsync(string packageId, Dictionary<string, object>? pluginData = null, CancellationToken token = default)
    {        
        // If no mod config is provided, we cannot resolve.
        if (pluginData == null)
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId } };

        // If no dependency data is available, return none.
        if (!pluginData.TryGetValue(GitHubReleasesDependencyMetadataWriter.PluginId, out DependencyResolverMetadata<GitHubReleasesUpdateResolverFactory.GitHubConfig> metadata))
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId } };

        // Try to get configuration for update.
        if (!metadata.IdToConfigMap.TryGetValue(packageId, out var gitConfig))
            return new ModDependencyResolveResult() { NotFoundDependencies = { packageId } };

        var result = new ModDependencyResolveResult();
        var resolver = new GitHubReleaseResolver(new GitHubResolverConfiguration()
        {
            UserName = gitConfig.Config.UserName,
            RepositoryName = gitConfig.Config.RepositoryName,
            LegacyFallbackPattern = gitConfig.Config.AssetFileName,
            InheritVersionFromTag = gitConfig.Config.UseReleaseTag
        }, new CommonPackageResolverSettings() { MetadataFileName = gitConfig.ReleaseMetadataName });

        try
        {
            IPackageResolver packageResolver = resolver;
            await packageResolver.InitializeAsync();

            // InitializeAsync swallows API errors like rate limits so we can end up with no versions
            // Report it as not found so the Index gets used as a fallback
            var versions = await packageResolver.GetPackageVersionsAsync(token);
            if (versions.Count <= 0)
                return ModDependencyResolveResult.FromError(packageId, new GitHubResolverException(
                    $"No downloadable releases found at {gitConfig.Config.UserName}/{gitConfig.Config.RepositoryName}. GitHub may be rate limiting requests."), nameof(GitHubDependencyResolver));

            result.FoundDependencies.Add(new UpdateDownloadablePackage(resolver)
            {
                Id = packageId
            });
        }
        catch (Exception ex)
        {
            return ModDependencyResolveResult.FromError(packageId, ex, nameof(GitHubDependencyResolver));
        }

        return result;
    }
}