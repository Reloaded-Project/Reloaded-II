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
        // Arrange: console first (stalls, e.g. text selection), then file. Same order as Loader.
        const int count = 5;
        var logger = new Logger();
        var file = new List<string>();
        logger.OnWriteLine += (_, e) =>
        {
            if (e.text == "line 0")
                Thread.Sleep(1200);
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
    public void Shutdown_From_Logging_Thread_Writes_Queued_Messages()
    {
        // Arrange: file first, then a crashing handler (e.g. a mod). Crash handler shuts down on the logging thread.
        const int count = 5;
        var logger = new Logger();
        var file = new List<string>();
        using var queued = new ManualResetEventSlim();
        using var shutdownReturned = new ManualResetEventSlim();
        var inShutdown = false;
        logger.OnWriteLine += (_, e) => file.Add(e.text);
        logger.OnWriteLine += (_, e) =>
        {
            if (inShutdown)
                throw new InvalidOperationException();

            queued.Wait();
            inShutdown = true;
            logger.Shutdown();
            inShutdown = false;
            shutdownReturned.Set();
        };

        // Act
        for (int x = 0; x < count; x++)
            logger.WriteLineAsync($"line {x}");

        queued.Set();

        // Assert
        Assert.True(shutdownReturned.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(count, file.Count);
    }
}
