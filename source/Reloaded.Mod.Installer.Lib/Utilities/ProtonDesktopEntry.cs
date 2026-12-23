namespace Reloaded.Mod.Installer.Lib.Utilities;

internal static class ProtonDesktopEntry
{
    // Note: `bash -ic` is needed for `protontricks-launch` alias on Flatpak installs.
    // Icon is using reloaded.sharedlib.hooks which is present in all Reloaded installs after boot, so we can use that... for now.
    private const string Template =
"""
#!/usr/bin/env -S gio launch
[Desktop Entry]
Name=Reloaded-II ({SUFFIX})
Exec=bash -ic "protontricks-launch --appid {APPID} \\"\\$0\\"" "{EXECPATH}"
Type=Application
StartupNotify=true
Comment=Reloaded II installation for {SUFFIX}
Categories=Game;
Path={RELOADEDFOLDER}
Icon={RELOADEDFOLDER}/Mods/reloaded.sharedlib.hooks/Preview.png
StartupWMClass=reloaded-ii.exe

""";

    internal static string Create(string? appId, string gameName, string nativeExecutablePath)
    {
        var folder = nativeExecutablePath.Substring(0, Math.Max(0, nativeExecutablePath.LastIndexOf('/')));
        return Template
            .Replace("\r\n", "\n")
            .Replace("{APPID}", appId)
            .Replace("{SUFFIX}", gameName)
            .Replace("{RELOADEDFOLDER}", folder)
            .Replace("{EXECPATH}", EscapeQuotedExecArgument(nativeExecutablePath));
    }

    private static string EscapeQuotedExecArgument(string text) => text
        .Replace(@"\", @"\\\\")
        .Replace("\"", @"\\""")
        .Replace("`", @"\\`")
        .Replace("$", @"\\$")
        .Replace("%", "%%");
}
