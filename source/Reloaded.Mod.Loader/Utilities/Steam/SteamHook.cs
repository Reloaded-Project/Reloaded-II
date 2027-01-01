using Environment = System.Environment;

namespace Reloaded.Mod.Loader.Utilities.Steam;

[ExcludeFromCodeCoverage(Justification = "Requires Steam API. Not Testable.")]
public class SteamHook
{
    /* Constants */
    public const string SteamAPI32 = "steam_api.dll";
    public const string SteamAPI64 = "steam_api64.dll";

    public const string RestartAppIfNecessaryName = "SteamAPI_RestartAppIfNecessary";
    public const string IsSteamRunningName = "SteamAPI_IsSteamRunning";

    /* Hook */
    private IHook<RestartAppIfNecessary> _restartAppIfNecessaryHook;  // Newer games
    private IHook<IsSteamRunning> _isSteamRunningHook;                // Older games
    private string _applicationFolder;

    /* Setup */
    public SteamHook(IReloadedHooks hooks, Logger logger, string applicationFolder)
    {
        _applicationFolder = applicationFolder;
        var steamApiPath = Environment.Is64BitProcess ? Path.GetFullPath(SteamAPI64) : Path.GetFullPath(SteamAPI32);
        if (!File.Exists(steamApiPath) && !TryFindUnrealSteamApi(out steamApiPath))
            return;

        // Hook relevant functions
        var libraryAddress = Native.Kernel32.LoadLibraryW(steamApiPath);
        _restartAppIfNecessaryHook = HookExportedFunction<RestartAppIfNecessary>(libraryAddress, RestartAppIfNecessaryName, RestartAppIfNecessaryImpl);
        _isSteamRunningHook = HookExportedFunction<IsSteamRunning>(libraryAddress, IsSteamRunningName, IsSteamRunningImpl);

        // Drop steam_appid.txt
        DropSteamAppId(logger);

        // Local function.
        IHook<T> HookExportedFunction<T>(IntPtr libraryHandle, string functionName, T handler)
        {
            var functionPtr = Native.Kernel32.GetProcAddress(libraryHandle, functionName);
            if (functionPtr == IntPtr.Zero)
            {
                logger.SteamWriteLineAsync($"{functionName} not found.", logger.ColorWarning);
                return null;
            }

            logger.SteamWriteLineAsync($"{functionName} hooked successfully.", logger.ColorSuccess);
            return hooks.CreateHook<T>(handler, (long)functionPtr).Activate();
        }
    }

    // This is a hack and only applies to UE4 games (leaving as is until R3)
    private bool TryFindUnrealSteamApi(out string steamApiPath)
    {
        steamApiPath = null;

        // Assuming consistent folder structure is used for Unreal Engine games
        var steamWorksPath = Path.Combine(_applicationFolder, @"..\..\..\Engine\Binaries\ThirdParty\SteamWorks");
        if (!Directory.Exists(steamWorksPath))
            return false;

        steamApiPath = Directory.EnumerateFiles(steamWorksPath, "steam_api??.dll", SearchOption.AllDirectories).FirstOrDefault();
        return steamApiPath != null;
    }

    private void DropSteamAppId(Logger logger)
    {
        try
        {
            var app = FindSteamApp();
            if (app != null)
            {
                logger.SteamWriteLineAsync($"Found Steam Library Entry with Id {app.AppID} ({app.InstallDir}). Dropping {SteamAppId.FileName}.", logger.ColorSuccess);
                SteamAppId.WriteToDirectory(_applicationFolder, app.AppID);
                return;
            }

            logger.SteamWriteLineAsync($"Application not found in any Steam library. Recommend dropping a {SteamAppId.FileName} yourself.", logger.ColorError);
        }
        catch (Exception e)
        {
            logger.SteamWriteLineAsync($"Failed to scan through Steam games and locate current game. Error: {e.Message}, {e.StackTrace}", logger.ColorError);
        }
    }

    /// <summary>
    /// Finds the Steam app the current application belongs to.
    /// </summary>
    private SteamApp FindSteamApp()
    {
        // Use backslash to distinguish when a folder name ends.
        //
        // For example, with Danganronpa V3:
        //   Application: "C:\Steam\Danganronpa V3 Demo\bin\"
        //   Full game:   "C:\Steam\Danganronpa V3\"
        //   Demo:        "C:\Steam\Danganronpa V3 Demo\"
        //
        // Without the \ , we would have an issue, because there would be
        // a collision. As `Danganronpa V3` is a substring of `Danganronpa V3 Demo`.
        var applicationFolder = Path.GetFullPath(_applicationFolder + @"\");
        foreach (var app in new SteamAppsManager().SteamApps)
        {
            // Ignore if we got no install location.
            if (string.IsNullOrWhiteSpace(app.InstallDirName))
                continue;

            var installFolder = Path.GetFullPath(app.InstallDir + @"\");
            if (applicationFolder.StartsWith(installFolder, StringComparison.OrdinalIgnoreCase))
                return app; // NTFS case insensitive on Windows; so assume insensitive.
        }

        return null;
    }

    private bool IsSteamRunningImpl()
    {
        _isSteamRunningHook.OriginalFunction();
        return true;
    }

    private bool RestartAppIfNecessaryImpl(uint appid)
    {
        //Check if API passes 0 for appid and obtain the ID from SteamAppsManager.
        if (appid == 0)
            appid = (uint)(FindSteamApp()?.AppID ?? 0);

        // Write the Steam AppID to a local file when correct ID is obtained, and proceed with the original function call.
        if (appid != 0)
        {
            SteamAppId.WriteToDirectory(_applicationFolder, (int)appid);
        }
        _restartAppIfNecessaryHook.OriginalFunction(appid);
        return false;
    }

    /*
        See: https://partner.steamgames.com/doc/api/steam_api#SteamAPI_RestartAppIfNecessary
    */

    [Hooks.Definitions.X64.Function(Hooks.Definitions.X64.CallingConventions.Microsoft)]
    [Hooks.Definitions.X86.Function(Hooks.Definitions.X86.CallingConventions.Cdecl)]
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate bool RestartAppIfNecessary(uint appId);

    [Hooks.Definitions.X64.Function(Hooks.Definitions.X64.CallingConventions.Microsoft)]
    [Hooks.Definitions.X86.Function(Hooks.Definitions.X86.CallingConventions.Cdecl)]
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate bool IsSteamRunning();
}
