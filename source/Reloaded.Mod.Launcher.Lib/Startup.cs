using Reloaded.Mod.Loader.Update.Packs;
using Constants = Reloaded.Mod.Launcher.Lib.Misc.Constants;
using Environment = System.Environment;
using FileMode = System.IO.FileMode;

namespace Reloaded.Mod.Launcher.Lib;

/// <summary>
/// Contains all information related to application startup.
/// </summary>
public static class Startup
{
    private static Dictionary<string, string> _commandLineArguments = new();
    private static readonly List<string> _pendingDownloads = new();
    private static bool _queueReady;

    /// <summary>
    /// Populates Command Lin
    /// </summary>
    /// <returns>True if the process should be shut down, else false.</returns>
    public static bool HandleCommandLineArgs()
    {
        var result = false;
        PopulateCommandLineArgs();

        // Check if Kill Process
        bool forceInject = false;
        if (_commandLineArguments.TryGetValue(Constants.ParameterKill, out string? processId))
        {
            KillProcessWithId(processId);
            // for outdated bootstrappers, assume injection is required when kill specified.
            // otherwise follow regular setting
            forceInject = true; 
        }

        // Check if Launch
        if (_commandLineArguments.TryGetValue(Constants.ParameterLaunch, out string? applicationToLaunch))
        {
            LaunchApplicationAndExit(applicationToLaunch, forceInject);
            result = true;
        }

        // Check if Download Mod
        if (_commandLineArguments.TryGetValue(Constants.ParameterDownload, out string? downloadUrl))
        {
            // Forward to running instance if there is one, else queue for this instance.
            downloadUrl = NormalizeDownloadUrl(downloadUrl);
            if (DownloadForwarder.TryForward(downloadUrl))
                result = true;
            else
                _pendingDownloads.Add(downloadUrl);
        }

        // Check if Reloaded 2 Pack Download
        if (_commandLineArguments.TryGetValue(Constants.ParameterR2PackDownload, out string? r2PackDlUrl))
        {
            InitControllerSupport();
            DownloadAndOpenPackAndExit(r2PackDlUrl);
            result = true;
        }

        // Check if Reloaded 2 Pack
        if (_commandLineArguments.TryGetValue(Constants.ParameterR2Pack, out string? r2PackLocation))
        {
            InitControllerSupport();
            OpenPackAndExit(r2PackLocation);
            result = true;
        }

        // Listen early, so one-clicks during startup don't open another launcher.
        if (!result)
            DownloadForwarder.StartServer(OnDownloadForwarded);

        return result;
    }

    // Excluding most likely unused code from JIT
    private static void KillProcessWithId(string processId)
    {
        var process = Process.GetProcessById(Convert.ToInt32(processId));
        process.Kill();

        ActionWrappers.SleepOnConditionWithTimeout(() => process.HasExited, 1000, 32);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LaunchApplicationAndExit(string applicationToLaunch, bool forceInject)
    {
        // Acquire arguments
        var loaderConfig = IoC.Get<LoaderConfig>();
        loaderConfig.UpdatePaths(Paths.CurrentProgramFolder, Resources.ErrorLoaderNotFound.Get());
        IConfig<LoaderConfig>.ToPath(loaderConfig, Paths.LoaderConfigPath);

        _commandLineArguments.TryGetValue(Constants.ParameterArguments, out var arguments);
        arguments ??= "";
        applicationToLaunch = Path.GetFullPath(applicationToLaunch);
        
        var application = ApplicationConfig.GetAllApplications(loaderConfig.GetApplicationConfigDirectory()).FirstOrDefault(x => ApplicationConfig.GetAbsoluteAppLocation(x) == applicationToLaunch);
        if (application != null)
            arguments = $"{arguments} {application.Config.AppArguments}";

        _commandLineArguments.TryGetValue(Constants.ParameterWorkingDirectory, out var workingDirectory);
        var inject = !application!.Config.DontInject | forceInject;
        
        // Show warning for Wine users.
        if (Shared.Environment.IsWine)
        {
            // Set up UI Resources, since they're needed for the dialog.
            if (CompatibilityDialogs.WineShowLaunchDialog())
                StartGame(applicationToLaunch, arguments, workingDirectory, inject);
        }
        else
        {
            StartGame(applicationToLaunch, arguments, workingDirectory, inject);
        }
    }

    private static string NormalizeDownloadUrl(string downloadUrl)
    {
        if (downloadUrl.StartsWith($"{Constants.ReloadedProtocol}:", StringComparison.InvariantCultureIgnoreCase))
            downloadUrl = downloadUrl.Substring(Constants.ReloadedProtocol.Length + 1);

        return downloadUrl;
    }

    /// <summary>
    /// Queues downloads passed via command line (one-click) or forwarded from other instances
    /// during startup. Call once services are set up.
    /// </summary>
    public static void ProcessPendingDownloads()
    {
        string[] urls;
        lock (_pendingDownloads)
        {
            _queueReady = true;
            urls = _pendingDownloads.ToArray();
            _pendingDownloads.Clear();
        }

        foreach (var url in urls)
            QueueDownload(url);
    }

    private static void OnDownloadForwarded(string url)
    {
        url = NormalizeDownloadUrl(url);
        lock (_pendingDownloads)
        {
            // Queue isn't set up yet. Picked up by ProcessPendingDownloads.
            if (!_queueReady)
            {
                _pendingDownloads.Add(url);
                return;
            }
        }

        QueueDownload(url);
        ActionWrappers.ExecuteWithApplicationDispatcherAsync(BringMainWindowToFront);
    }

    private static void QueueDownload(string downloadUrl)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
            return;

        var package = new WebDownloadablePackage(uri, true);
        // One-click packages have no ID. Use the URL, so clicking twice doesn't download twice.
        IoC.GetConstant<DownloadQueueViewModel>().Enqueue(package, key: uri.AbsoluteUri);
    }

    private static void BringMainWindowToFront()
    {
        var window = System.Windows.Application.Current?.MainWindow;
        if (window == null)
            return;

        if (window.WindowState == System.Windows.WindowState.Minimized)
            window.WindowState = System.Windows.WindowState.Normal;

        window.Activate();
        window.Topmost = true; // Hack: Activate alone doesn't bring window over browser.
        window.Topmost = false;
        window.Focus();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DownloadAndOpenPackAndExit(string downloadUrl)
    {
        if (downloadUrl.StartsWith($"{Constants.ReloadedPackProtocol}:", StringComparison.InvariantCultureIgnoreCase))
            downloadUrl = downloadUrl.Substring(Constants.ReloadedPackProtocol.Length + 1);

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(HttpEx.ApplicationUserAgent);
        var file = new MemoryStream(Task.Run(() => httpClient.GetByteArrayAsync(downloadUrl)).Result);
        var config = IoC.Get<LoaderConfig>();
        Actions.ShowInstallModPackDialog(new InstallModPackDialogViewModel(new ReloadedPackReader(file), config, new AggregateNugetRepository(config.NuGetFeeds)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenPackAndExit(string r2PackLocation)
    {
        var reader = new ReloadedPackReader(new FileStream(r2PackLocation, FileMode.Open));
        var config = IoC.Get<LoaderConfig>();
        Actions.ShowInstallModPackDialog(new InstallModPackDialogViewModel(reader, config, new AggregateNugetRepository(config.NuGetFeeds)));
    }

    private static void InitControllerSupport() => Actions.InitControllerSupport();

    private static void StartGame(string applicationToLaunch, string arguments, string? workingDirectory, bool inject)
    {
        // Launch the application.
        var launcher = ApplicationLauncher.FromLocationAndArguments(applicationToLaunch, arguments, workingDirectory);
        launcher.Start(inject);
    }
    
    private static void PopulateCommandLineArgs()
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 1; index < args.Length; index += 2)
            _commandLineArguments.Add(args[index], args[index + 1].Trim('"'));

        // Reason for trimming, see:
        // https://developercommunity.visualstudio.com/t/environmentgetcommandlineargs-and-myapplicationcom/473717#T-N503552
        // https://bytes.com/topic/c-sharp/answers/238413-problem-environment-getcommandlineargs
        // TLDR;
        // Ending backslashes - as commonly used to differantiate files and folders - cause Environment.GetCommandLineArgs() to escape the ending qutoation mark.
        // Just trim it off.
    }
}