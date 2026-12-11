using System.Text.Json.Serialization.Metadata;

namespace Reloaded.Mod.Loader.IO.Config;

/// <summary>
/// Interface used to categorize configuration files.
/// </summary>
public interface IConfig<TType> : IConfig where TType : IConfig<TType>, new()
{
    private static JsonSerializerOptions _options = new JsonSerializerOptions()
    {
        WriteIndented = true
    };
    
    private static Encoding _encoding = new UTF8Encoding(false);

#if NET7_0_OR_GREATER
    /// <summary>
    /// Returns the JSON type info for reflection-less serialization.
    /// </summary>
    public static abstract JsonTypeInfo<TType> GetJsonTypeInfo(out bool supportsSerialize);
#else
    /// <summary>
    /// Returns the JSON type info for reflection-less serialization.
    /// </summary>
    public abstract JsonTypeInfo<TType> GetJsonTypeInfoNet5(out bool supportsSerialize);
#endif

    /// <summary>
    /// Returns the JSON type info for reflection-less serialization.
    /// Wrapper that calls correct underlying method.
    /// </summary>
    public static JsonTypeInfo<TType> GetJsonTypeInfoHelper(out bool supportsSerialize)
    {
#if NET7_0_OR_GREATER
        return TType.GetJsonTypeInfo(out supportsSerialize);
#else
        var instance = Activator.CreateInstance<TType>();
        return instance.GetJsonTypeInfoNet5(out supportsSerialize);
#endif
    }
    
    /// <summary>
    /// Writes a given mod configurations to an absolute file path.
    /// </summary>
    /// <param name="filePath">The absolute path to write the configurations file to.</param>
    public void ToPath(string filePath) => ToPath((TType) this, filePath);

    /// <summary>
    /// Loads a given mod configurations from an absolute file path.
    /// </summary>
    /// <param name="filePath">The absolute file path of the config file.</param>
    public static TType FromPath(string filePath) => FromPath(filePath, default);

    /// <summary>
    /// Loads a given mod configurations from an absolute file path.
    /// Opening the file is retried briefly if another process has it locked; invalid JSON throws immediately.
    /// </summary>
    /// <param name="filePath">The absolute file path of the config file.</param>
    /// <param name="token">Token that can be used to cancel the read.</param>
    public static TType FromPath(string filePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Read the whole file and close it before parsing, so the file isn't held open while deserializing.
        string jsonFile;
        using (ConfigFileAccess.Enter(filePath, token))
        using (var stream = IOEx.OpenFile(filePath, FileMode.Open, FileAccess.Read, token))
        using (var textReader = new StreamReader(stream))
            jsonFile = textReader.ReadToEnd();
        token.ThrowIfCancellationRequested();
        TType result;
        try
        {
            var info = GetJsonTypeInfoHelper(out _);
            result = info != null ? JsonSerializer.Deserialize(jsonFile, info)
                : JsonSerializer.Deserialize<TType>(jsonFile, _options);
            if (result == null) throw new JsonException("Expected a configuration object, received null.");
        }
        catch (JsonException error)
        {
            throw new JsonException($"Failed to read configuration '{filePath}': {error.Message}", error);
        }
        token.ThrowIfCancellationRequested();
        result.SanitizeConfig();
        return result;
    }

    /// <summary>
    /// Loads a given mod configurations from an absolute file path or default if file does not exist.
    /// Other errors (e.g. access denied, invalid JSON) are thrown rather than silently replaced with defaults.
    /// </summary>
    /// <param name="filePath">The absolute file path of the config file.</param>
    public static TType FromPathOrDefault(string filePath)
    {
        try { return FromPath(filePath); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        var result = new TType();
        result.SanitizeConfig();
        return result;
    }

    /// <summary>
    /// Loads a given mod configurations from an absolute file path.
    /// Opening the file is retried briefly if another process has it locked; invalid JSON throws immediately.
    /// </summary>
    /// <param name="filePath">The absolute file path of the config file.</param>
    /// <param name="token">Token that can be used to cancel deserialization</param>
    public static async Task<TType> FromPathAsync(string filePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // Read the whole file and close it before parsing, so the file isn't held open while deserializing.
        using var data = new MemoryStream();
        using (await ConfigFileAccess.EnterAsync(filePath, token).ConfigureAwait(false))
        {
            await using var stream = await IOEx.OpenFileAsync(filePath, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
            await stream.CopyToAsync(data, 81920, token).ConfigureAwait(false);
        }
        data.Position = 0;
        TType result;
        try
        {
            var info = GetJsonTypeInfoHelper(out _);
            result = info != null ? await JsonSerializer.DeserializeAsync(data, info, token).ConfigureAwait(false)
                : await JsonSerializer.DeserializeAsync<TType>(data, _options, token).ConfigureAwait(false);
            if (result == null) throw new JsonException("Expected a configuration object, received null.");
        }
        catch (JsonException error)
        {
            throw new JsonException($"Failed to read configuration '{filePath}': {error.Message}", error);
        }
        token.ThrowIfCancellationRequested();
        result.SanitizeConfig();
        return result;
    }

    /// <summary>
    /// Loads a given mod configurations from an absolute file path or default if file does not exist.
    /// Other errors (e.g. access denied, invalid JSON) are thrown rather than silently replaced with defaults.
    /// </summary>
    /// <param name="filePath">The absolute file path of the config file.</param>
    /// <param name="token">Token that can be used to cancel deserialization</param>
    public static async Task<TType> FromPathAsyncOrDefault(string filePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try { return await FromPathAsync(filePath, token).ConfigureAwait(false); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        token.ThrowIfCancellationRequested();
        var result = new TType();
        result.SanitizeConfig();
        return result;
    }

    /// <summary>
    /// Writes a given mod configurations to an absolute file path.
    /// </summary>
    /// <param name="filePath">The absolute path to write the configurations file to.</param>
    /// <param name="config">The mod configurations to commit to file.</param>
    public static void ToPath(TType config, string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        CreateDirectoryIfNotExist(Path.GetDirectoryName(fullPath));

        var info = GetJsonTypeInfoHelper(out var serialize);
        string jsonFile  = info != null && serialize 
            ? JsonSerializer.Serialize(config, info) 
            : JsonSerializer.Serialize(config, _options);

        var tempPath     = $"{fullPath}.{Path.GetRandomFileName()}";
        var tempCreated = false;
        try
        {
            using (var stream = IOEx.OpenFile(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                tempCreated = true;
                using var textWriter = new StreamWriter(stream, _encoding);
                textWriter.WriteLine(jsonFile);
            }

            using (ConfigFileAccess.Enter(fullPath))
                IOEx.MoveFile(tempPath, fullPath);
        }
        // Don't leave a partial temp file behind if writing or replacing failed. After a successful move it no longer exists.
        finally { if (tempCreated) IOEx.TryDeleteFile(tempPath); }
    }

    /// <summary>
    /// Writes a given mod configurations to an absolute file path.
    /// </summary>
    /// <param name="filePath">The absolute path to write the configurations file to.</param>
    /// <param name="config">The mod configurations to commit to file.</param>
    /// <param name="token">Token that can be used to cancel deserialization</param>
    public static async Task ToPathAsync(TType config, string filePath, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(filePath);
        CreateDirectoryIfNotExist(Path.GetDirectoryName(fullPath));
        var info = GetJsonTypeInfoHelper(out bool serialize);

        var tempPath = $"{fullPath}.{Path.GetRandomFileName()}";
        var tempCreated = false;
        try
        {
            await using (var stream = await IOEx.OpenFileAsync(tempPath, FileMode.CreateNew, FileAccess.Write, token).ConfigureAwait(false))
            {
                tempCreated = true;
                if (info != null && serialize)
                    await JsonSerializer.SerializeAsync(stream, config, info, token).ConfigureAwait(false);
                else
                    await JsonSerializer.SerializeAsync(stream, config, _options, token).ConfigureAwait(false);
            }

            using (await ConfigFileAccess.EnterAsync(fullPath, token).ConfigureAwait(false))
                await IOEx.MoveFileAsync(tempPath, fullPath, token).ConfigureAwait(false);
        }
        // Don't leave a partial temp file behind if writing or replacing failed. After a successful move it no longer exists.
        finally { if (tempCreated) IOEx.TryDeleteFile(tempPath); }
    }

    private static void CreateDirectoryIfNotExist(string directory)
    {
        if (!Directory.Exists(directory))
            Directory.CreateDirectory(directory);
    }
}

/// <summary>
/// Base interface for configurations.
/// </summary>
public interface IConfig
{
    /// <summary>
    /// Makes fixes to deserialized config where appropriate.
    /// </summary>
    void SanitizeConfig() { }
}