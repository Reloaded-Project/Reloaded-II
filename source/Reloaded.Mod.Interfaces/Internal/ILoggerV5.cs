using System.Text;

namespace Reloaded.Mod.Interfaces.Internal;

public interface ILoggerV5 : ILoggerV4
{
    /// <summary>
    /// The encoding used for the console output. Defaults to UTF-8.
    /// </summary>
    /// <remarks>
    ///     This can be set before the console is created or if it is disabled.
    ///     The console is shared with the game and other mods, so this affects their output too.
    /// </remarks>
    Encoding OutputEncoding
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }
}
