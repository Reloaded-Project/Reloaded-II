using Reloaded.Mod.Loader.Logging;

namespace Reloaded.Mod.Loader.Tests.Loader;

/// <summary>
/// Tests for the loader's buffered <see cref="Logger"/>.
/// </summary>
public class LoggerTests
{
    [Fact]
    public void Shutdown_Writes_All_Queued_Messages()
    {
        // Arrange
        const int count = 20;
        var logger = new Logger();
        var received = new List<string>();
        logger.OnWriteLine += (_, e) =>
        {
            Thread.Sleep(1); // Slow, so messages are still queued at shutdown.
            received.Add(e.text);
        };

        // Act
        for (int x = 0; x < count; x++)
            logger.WriteLineAsync($"line {x}");

        logger.Shutdown();

        // Assert
        Assert.Equal(count, received.Count);
        for (int x = 0; x < count; x++)
            Assert.Equal($"line {x}", received[x]);
    }

    [Fact]
    public void Shutdown_Waits_For_Stalled_Handler()
    {
        // Arrange
        const int count = 5;
        var logger = new Logger();
        var file = new List<string>();
        logger.OnWriteLine += (_, e) =>
        {
            if (e.text == "line 0")
                Thread.Sleep(1200); // Console stalled
        };
        logger.OnWriteLine += (_, e) => file.Add(e.text);

        // Act
        for (int x = 0; x < count; x++)
            logger.WriteLineAsync($"line {x}");

        logger.Shutdown();

        // Assert
        Assert.Equal(count, file.Count);
    }

    [Fact]
    public void OutputEncoding_Defaults_To_Utf8()
    {
        var logger = new Logger();
        Assert.Same(Encoding.UTF8, logger.OutputEncoding);
    }

    [Fact]
    public void OutputEncoding_Set_Raises_Changed()
    {
        // Arrange
        var logger = new Logger();
        Encoding received = null;
        logger.OnOutputEncodingChanged += () => received = logger.OutputEncoding;

        // Act
        logger.OutputEncoding = Encoding.Unicode;

        // Assert
        Assert.Same(Encoding.Unicode, received);
    }

    [Fact]
    public void OutputEncoding_Set_Null_Throws()
    {
        var logger = new Logger();
        Assert.Throws<ArgumentNullException>(() => logger.OutputEncoding = null);
    }
}
