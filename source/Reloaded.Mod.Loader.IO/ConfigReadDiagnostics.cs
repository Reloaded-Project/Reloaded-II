namespace Reloaded.Mod.Loader.IO;

/// <summary>
/// Reports configuration files that could not be read and were skipped during mod/application discovery,
/// so the user can be told which file is broken instead of it silently disappearing.
/// </summary>
public static class ConfigReadDiagnostics
{
    /// <summary>
    /// Raised for each config file that failed to read, with its path and the error.
    /// Raised on the thread doing the read; UI subscribers must dispatch to the UI thread themselves.
    /// </summary>
    public static event Action<string, Exception> ReadFailed;

    internal static void Report(string path, Exception error)
    {
        Trace.TraceWarning($"Could not read configuration '{path}': {error.Message}");
        var handlers = ReadFailed;
        if (handlers == null) return;
        foreach (Action<string, Exception> handler in handlers.GetInvocationList())
        {
            // A failing subscriber shouldn't abort discovery of the remaining configs.
            try { handler(path, error); }
            catch (Exception observerError) { Trace.TraceWarning($"Config diagnostic observer failed: {observerError.Message}"); }
        }
    }
}
