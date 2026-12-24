using System.Diagnostics;

namespace Reloaded.Mod.Installer.DependencyInstaller;

public static class DependencyInstaller
{
    private static readonly Version MinimumVCRedistVersion = new Version(14, 52);

    /// <summary>
    /// Gets all URLs to missing runtime files.
    /// </summary>
    /// <param name="reloadedFolderPath">Folder path for an application, library will check every runtimeconfig.json inside this folder.</param>
    public static async Task<HashSet<MissingDependency>> GetMissingDependencies(string reloadedFolderPath)
    {
        // Folders to exclude from dependency scanning
        var excludedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Apps", "Mods", "Plugins", "User", "Theme", "Assets"
        };

        var allFiles = Directory.GetFiles(reloadedFolderPath, "*.*", SearchOption.AllDirectories)
            .Where(file => 
            {
                var normalizedBasePath = reloadedFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var relativePath = file.Substring(normalizedBasePath.Length + 1);
                var topLevelFolder = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                return !excludedFolders.Contains(topLevelFolder);
            })
            .ToArray();
        var filesWithRuntimeConfigs = allFiles.Where(x => x.EndsWith(".runtimeconfig.json")).ToArray();

        // Now that we have the runtime config files, get all missing deps from them.
        var urlSet = new HashSet<MissingDependency>();
        var dotNetCommandLineParams = new string[]
        {
            "/install",
            "/quiet",
            "/norestart"
        };

        // Get highest required version of each runtime
        var required = new Dictionary<(Architecture Arch, FrameworkName Name, int Major, int Minor), NuGetVersion>();
        foreach (var is64Bit in new[] { true, false })
        {
            var architecture = is64Bit ? Architecture.Amd64 : Architecture.x86;
            var finder = new FrameworkFinder(is64Bit);
            var resolver = new DependencyResolver(finder);
            foreach (var runtimeConfig in filesWithRuntimeConfigs)
            {
                var runtimeOptions = RuntimeOptions.FromFile(runtimeConfig);
                var result = resolver.Resolve(runtimeOptions);
                foreach (var missingDep in result.MissingDependencies)
                {
                    var version = missingDep.NuGetVersion;
                    var key = (architecture, missingDep.FrameworkName, version.Major, version.Minor);
                    if (!required.TryGetValue(key, out var existing) || version > existing)
                        required[key] = version;
                }
            }
        }

        // Filter out redundant .NET Runtime when .NET Desktop Runtime exists
        foreach (var appKey in required.Keys.Where(x => x.Name == FrameworkName.App).ToArray())
        {
            var desktopKey = (appKey.Arch, FrameworkName.WindowsDesktop, appKey.Major, appKey.Minor);
            if (!required.TryGetValue(desktopKey, out var desktopVersion))
                continue;

            if (required[appKey] > desktopVersion)
                required[desktopKey] = required[appKey];

            required.Remove(appKey);
        }

        // Fetch once per runtime in parallel
        var latestPatches = new Dictionary<(FrameworkName Name, int Major, int Minor), Task<NuGetVersion>>();
        foreach (var dependency in required)
        {
            var (_, frameworkName, major, minor) = dependency.Key;
            if (!latestPatches.ContainsKey((frameworkName, major, minor)))
                latestPatches[(frameworkName, major, minor)] = new FrameworkDownloader(dependency.Value, frameworkName).GetLatestPatchAsync();
        }

        foreach (var dependency in required)
        {
            var (architecture, frameworkName, major, minor) = dependency.Key;
            var version = await latestPatches[(frameworkName, major, minor)] ?? dependency.Value;
            var frameworkDownloader = new FrameworkDownloader(version, frameworkName);
            urlSet.Add(new MissingDependency()
            {
                FriendlyName = $".NET {version} {frameworkName} ({architecture})",
                Url = await frameworkDownloader.GetDownloadUrlAsync(architecture, Platform.Windows, Format.Executable, false),
                Parameters = dotNetCommandLineParams,
                NetFrameworkName = frameworkName,
                Version = version.ToString(),
                Architecture = architecture
            });
        }

        // Also check for C++ Runtime.
        if (!IsVCRedistInstalled("x64"))
        {
            urlSet.Add(new MissingDependency()
            {
                FriendlyName = "Visual C++ Redist x64",
                Url = "https://aka.ms/vc14/vc_redist.x64.exe",
                Parameters = dotNetCommandLineParams,
                Architecture = Architecture.Amd64
            });
        }

        if (!IsVCRedistInstalled("x86"))
        {
            urlSet.Add(new MissingDependency()
            {
                FriendlyName = "Visual C++ Redist x86",
                Url = "https://aka.ms/vc14/vc_redist.x86.exe",
                Parameters = dotNetCommandLineParams,
                Architecture = Architecture.x86
            });
        }

        return urlSet;
    }

    /// <summary>
    /// Checks if a recent enough Visual C++ Runtime is installed.
    /// </summary>
    /// <param name="architecture">x86 or x64</param>
    private static bool IsVCRedistInstalled(string architecture)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\{architecture}");
        if (key?.GetValue("Installed") is not 1)
            return false;

        return key.GetValue("Major") is int major
            && key.GetValue("Minor") is int minor
            && new Version(major, minor) >= MinimumVCRedistVersion;
    }

    /// <summary>
    /// [Requires Admin Permission]
    /// Finds all missing runtimes and silently installs them.
    /// </summary>
    /// <param name="folderPath">Path to the folder to check all .NET Runtime configurations.</param>
    /// <param name="downloadDirPath">Path to where the temporary runtimes should be downloaded to.</param>
    /// <param name="progress">Progress for the installation operation.</param>
    /// <param name="setCurrentStepDescription">Shows a description of the current runtime installation step.</param>
    /// <param name="token">Token allowing you to cancel the install task.</param>
    public static async Task CheckAndInstallMissingRuntimesAsync(string folderPath, string downloadDirPath, IProgress<double> progress, Action<string> setCurrentStepDescription = null, CancellationToken token = default)
    {
        // Get files with runtime configurations.
        setCurrentStepDescription?.Invoke("Searching for Missing Runtimes");
        var urlSet = await GetMissingDependencies(folderPath);

        await DownloadAndInstallRuntimesAsync(urlSet, downloadDirPath, progress, setCurrentStepDescription, token);
    }


    /// <summary>
    /// [Requires Admin Permission]
    /// Finds all missing runtimes and silently installs them.
    /// </summary>
    /// <param name="urlSet">Set of all URLs and commandline arguments for the downloaded files. Obtained form running <see cref="GetMissingDependencies"/>.</param>
    /// <param name="downloadDirPath">Path to where the temporary runtimes should be downloaded to.</param>
    /// <param name="progress">Progress for the installation operation.</param>
    /// <param name="setCurrentStepDescription">Shows a description of the current runtime installation step.</param>
    /// <param name="token">Token allowing you to cancel the install task.</param>
    public static async Task DownloadAndInstallRuntimesAsync(IEnumerable<MissingDependency> urlSet, string downloadDirPath, IProgress<double> progress, Action<string> setCurrentStepDescription, CancellationToken token = default)
    {
        // Download Runtimes 
        setCurrentStepDescription?.Invoke("Downloading Runtimes...");
        var progressSlicer = new ProgressSlicer(progress);
        var downloadSlice = progressSlicer.Slice(0.8f);
        var installSlice = progressSlicer.Slice(0.2f);

        var downloadQueue = new ConcurrentQueue<MissingDependency>(urlSet);
        var numItems = downloadQueue.Count;
        var installQueue = new ConcurrentQueue<MissingDependency>();

        // Start background download and install.
        var downloadTask = DownloadAllRuntimesAsync();

        async Task DownloadAllRuntimesAsync()
        {
            var queueElements = downloadQueue.Count;
            var downloadSlicer = new ProgressSlicer(downloadSlice);
            int x = 0;

            while (downloadQueue.TryDequeue(out MissingDependency downloadLink))
            {
                var client = new WebClient();
                var downloadProgress = downloadSlicer.Slice(1.0 / queueElements);
                client.DownloadProgressChanged += (sender, args) =>
                {
                    downloadProgress.Report((float)args.BytesReceived / args.TotalBytesToReceive);
                };

                var filePath = Path.Combine(downloadDirPath, $"Framework.{x++}.exe");
                await client.DownloadFileTaskAsync(downloadLink.Url, filePath);
                if (token.IsCancellationRequested)
                    throw new TaskCanceledException();

                installQueue.Enqueue(new MissingDependency()
                {
                    FriendlyName = downloadLink.FriendlyName,
                    Parameters = downloadLink.Parameters,
                    Url = filePath
                });
            }
        }

        await Task.Run(InstallAllRuntimesAsync, token);
        async Task InstallAllRuntimesAsync()
        {
            var installSlicer = new ProgressSlicer(installSlice);
            var queueElements = numItems;

            loopstart:
            while (installQueue.TryDequeue(out MissingDependency runtimeInstallPath))
            {
                var installProgress = installSlicer.Slice(1.0 / queueElements);
                setCurrentStepDescription?.Invoke("Installing Runtime: " + runtimeInstallPath.FriendlyName);
                ExecuteAsAdmin(runtimeInstallPath.Url, runtimeInstallPath.Parameters);
                installProgress.Report(1);
            }

            if (!downloadTask.IsCompleted)
            {
                await Task.Delay(100);
                goto loopstart;
            }
        }

        progress?.Report(1);
    }

    private static void ExecuteAsAdmin(string filePath, IEnumerable<string> arguments)
    {
        Process proc = new Process();
        filePath = Path.GetFullPath(filePath);
        proc.StartInfo.FileName = filePath;
        proc.StartInfo.SetArguments(arguments);
        proc.StartInfo.UseShellExecute = true;
        proc.StartInfo.Verb = "runas";
        proc.StartInfo.WorkingDirectory = Path.GetDirectoryName(filePath)!;
        proc.Start();
        proc.WaitForExit();
    }

    private static void SetArguments(this ProcessStartInfo processStartInfo, IEnumerable<string> args)
    {
        processStartInfo.Arguments = String.Join(" ", args.Select(arg => 
        {
            if (arg.Contains('"')) 
                arg = arg.Replace("\"", "\"\"");

            if (arg.Contains(' ')) 
                arg = '"' + arg + '"';

            return arg;
        }));
    }
}

public class MissingDependency : IEquatable<MissingDependency>
{
    /// <summary>
    /// [Optional]
    /// Friendly name for the installation.
    /// </summary>
    public string FriendlyName { get; set; }

    /// <summary>
    /// URL for the runtime to be downloaded, or for the extracted runtime.
    /// </summary>
    public string Url { get; set; }

    /// <summary>
    /// Architecture of the runtime to be downloaded.
    /// </summary>
    public Architecture Architecture { get; set; }

    /// <summary>
    /// Commandline parameters to install the runtime components.
    /// </summary>
    public IEnumerable<string> Parameters { get; set; }

    /// <summary>
    /// Name of the .NET Framework, e.g. "Microsoft.WindowsDesktop.App".
    /// </summary>
    public FrameworkName? NetFrameworkName { get; set; }
    
    /// <summary>
    /// Optional version (if known).
    /// </summary>
    public string Version { get; set; }

    // Autogenerated by R#
    public bool Equals(MissingDependency other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return FriendlyName == other.FriendlyName && Url == other.Url && Architecture == other.Architecture && Equals(Parameters, other.Parameters) && NetFrameworkName == other.NetFrameworkName && Version == other.Version;
    }

    public override bool Equals(object obj)
    {
        if (obj is null) return false;
        if (ReferenceEquals(this, obj)) return true;
        if (obj.GetType() != GetType()) return false;
        return Equals((MissingDependency)obj);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hashCode = (FriendlyName != null ? FriendlyName.GetHashCode() : 0);
            hashCode = (hashCode * 397) ^ (Url != null ? Url.GetHashCode() : 0);
            hashCode = (hashCode * 397) ^ (int)Architecture;
            hashCode = (hashCode * 397) ^ (Parameters != null ? Parameters.GetHashCode() : 0);
            hashCode = (hashCode * 397) ^ NetFrameworkName.GetHashCode();
            hashCode = (hashCode * 397) ^ (Version != null ? Version.GetHashCode() : 0);
            return hashCode;
        }
    }
}