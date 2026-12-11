namespace Reloaded.Mod.Loader.IO.Utility;

public static class IOEx
{
    private static readonly char[] InvalidFilePathChars = Path.GetInvalidPathChars().Union(Path.GetInvalidFileNameChars()).ToArray();

    /// <summary>
    /// Hard ceiling on recursion depth to prevent infinite loops via reparse point
    /// (junction/symlink) cycles, since the runtime follows reparse points without
    /// cycle detection. 256 is well above any legitimate mod directory depth.
    /// </summary>
    private const int MaxRecursionDepthCap = 256;

    /// <summary>
    /// Moves a directory from a given source path to a target path, overwriting all files.
    /// </summary>
    /// <param name="source">The source path.</param>
    /// <param name="target">The target path.</param>
    public static void MoveDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        // Get all files in source directory.
        var sourceFilePaths = Directory.EnumerateFiles(source);

        // Move them.
        foreach (var sourceFilePath in sourceFilePaths)
        {
            // Get destination file path
            var destFileName = Path.GetFileName(sourceFilePath);
            var destFilePath = Path.Combine(target, destFileName);
            MoveFile(sourceFilePath, destFilePath);
        }

        // Get all subdirectories in source directory.
        var sourceSubDirPaths = Directory.EnumerateDirectories(source);

        // Recursively move them.
        foreach (var sourceSubDirPath in sourceSubDirPaths)
        {
            var destSubDirName = Path.GetFileName(sourceSubDirPath);
            var destSubDirPath = Path.Combine(target, destSubDirName);
            MoveDirectory(sourceSubDirPath, destSubDirPath);
        }
    }

    /// <summary>
    /// How long to keep retrying when a file is locked by another process.
    /// This bounds the total wait between retries, not the duration of a single OS call.
    /// </summary>
    private const int SharingRetryBudgetMs = 1000;

    // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION on Windows, EAGAIN/EWOULDBLOCK (file lock) on Linux/macOS.
    internal static bool IsSharingViolation(IOException error) =>
        error.HResult == unchecked((int)0x80070020) || error.HResult == unchecked((int)0x80070021) ||
        (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && error.HResult == 11) ||
        (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && error.HResult == 35);

    // Backs off 16, 32, 64, then 128ms, capped by the remaining budget. Returns 0 once the budget is spent.
    private static int RetryDelay(Stopwatch elapsed, int attempt) =>
        Math.Min(Math.Max(0, SharingRetryBudgetMs - (int)elapsed.ElapsedMilliseconds), 16 << Math.Min(attempt, 3));

    /// <summary>
    /// Opens a file, retrying for up to one second while another process has it locked.
    /// Other errors (missing file, access denied) are thrown immediately.
    /// </summary>
    /// <param name="filePath">The path to the file.</param>
    /// <param name="mode">A mode that determines whether the file should be opened, created etc.</param>
    /// <param name="access">Required access types for the file.</param>
    /// <param name="token">The token.</param>
    public static FileStream OpenFile(string filePath, FileMode mode = FileMode.OpenOrCreate, FileAccess access = FileAccess.ReadWrite, CancellationToken token = default)
    {
        var elapsed = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(filePath, mode, access); }
            catch (IOException error) when (IsSharingViolation(error))
            {
                var delay = RetryDelay(elapsed, attempt++);
                if (delay == 0) throw;
                if (token.CanBeCanceled)
                {
                    if (token.WaitHandle.WaitOne(delay)) token.ThrowIfCancellationRequested();
                }
                else Thread.Sleep(delay);
            }
        }
    }

    /// <summary>
    /// Opens a file, retrying for up to one second while another process has it locked.
    /// Other errors (missing file, access denied) are thrown immediately. Cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="filePath">The path to the file.</param>
    /// <param name="mode">A mode that determines whether the file should be opened, created etc.</param>
    /// <param name="access">Required access types for the file.</param>
    /// <param name="token">The token.</param>
    public static async Task<FileStream> OpenFileAsync(string filePath, FileMode mode = FileMode.OpenOrCreate, FileAccess access = FileAccess.ReadWrite, CancellationToken token = default)
    {
        var elapsed = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(filePath, mode, access); }
            catch (IOException error) when (IsSharingViolation(error))
            {
                var delay = RetryDelay(elapsed, attempt++);
                if (delay == 0) throw;
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Tries to open a stream for a specified file.
    /// Returns null if it fails due to file lock; other errors are thrown.
    /// </summary>
    public static FileStream TryOpenOrCreateFileStream(string filePath, FileMode mode = FileMode.OpenOrCreate, FileAccess access = FileAccess.ReadWrite)
    {
        try { return File.Open(filePath, mode, access); }
        catch (IOException error) when (IsSharingViolation(error)) { return null; }
    }

    /// <summary>
    /// Moves a file, overwriting the destination, retrying for up to one second while either file is locked.
    /// </summary>
    /// <param name="source">The path to the file.</param>
    /// <param name="destination">Where the file should be moved to.</param>
    /// <param name="token">The token.</param>
    public static void MoveFile(string source, string destination, CancellationToken token = default)
    {
        var elapsed = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { File.Move(source, destination, true); return; }
            catch (IOException error) when (IsSharingViolation(error))
            {
                var delay = RetryDelay(elapsed, attempt++);
                if (delay == 0) throw;
                if (token.CanBeCanceled)
                {
                    if (token.WaitHandle.WaitOne(delay)) token.ThrowIfCancellationRequested();
                }
                else Thread.Sleep(delay);
            }
        }
    }

    /// <summary>
    /// Moves a file, overwriting the destination, retrying for up to one second while either file is locked.
    /// </summary>
    /// <param name="source">The path to the file.</param>
    /// <param name="destination">Where the file should be moved to.</param>
    /// <param name="token">The token.</param>
    public static async Task MoveFileAsync(string source, string destination, CancellationToken token = default)
    {
        var elapsed = Stopwatch.StartNew();
        var attempt = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { File.Move(source, destination, true); return; }
            catch (IOException error) when (IsSharingViolation(error))
            {
                var delay = RetryDelay(elapsed, attempt++);
                if (delay == 0) throw;
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Tries to move a file, returns true if success, false if a file is locked.
    /// Other errors and cancellation are thrown.
    /// </summary>
    /// <param name="source">The path to the file.</param>
    /// <param name="destination">Where the file should be moved to.</param>
    /// <param name="token">The token.</param>
    public static bool TryMoveFile(string source, string destination, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try { File.Move(source, destination, true); return true; }
        catch (IOException error) when (IsSharingViolation(error)) { return false; }
    }

    /// <summary>
    /// Checks whether a file with a specific path can be opened.
    /// </summary>
    public static bool CheckFileAccess(string filePath, FileMode mode = FileMode.Open, FileAccess access = FileAccess.ReadWrite)
    {
        try { using var stream = TryOpenOrCreateFileStream(filePath, mode, access); return stream != null; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Gets a list of all the files contained within a specific directory.
    /// </summary>
    /// <param name="directory">The absolute path of the directory from which to load all configurations from.</param>
    /// <param name="fileName">The name of the file to load. The filename can contain wildcards * but not regex.</param>
    /// <param name="maxDepth">Maximum depth (inclusive) to search in with 1 indicating only current directory.</param>
    /// <param name="minDepth">Minimum depth (inclusive) to search in with 1 indicating current directory.</param>
    /// <param name="recurseOnFound">Continues to search in subdirectories even if <see cref="fileName"/> is found.</param>
    public static List<string> GetFilesEx(string directory, string fileName, int maxDepth = 1, int minDepth = 1, bool recurseOnFound = true)
        => GetFilesEx(directory, fileName, maxDepth, minDepth, recurseOnFound, default);

    /// <summary>
    /// Same as <see cref="GetFilesEx(string,string,int,int,bool)"/>, but can be cancelled during the search.
    /// </summary>
    public static List<string> GetFilesEx(string directory, string fileName, int maxDepth, int minDepth, bool recurseOnFound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        maxDepth = Math.Min(maxDepth, MaxRecursionDepthCap);
        var files = new List<string>();

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            GetFilesExDirectories_Generic(directory, fileName, maxDepth, minDepth, 0, files, recurseOnFound, token);
        else
            GetFilesExDirectories_Windows(directory, fileName, maxDepth, minDepth, 0, files, recurseOnFound, token);

        token.ThrowIfCancellationRequested();
        return files;
    }

    /// <summary>
    /// Gets all files in a given directory, accelerated for Windows platform.
    /// </summary>
    /// <param name="path">The path to get files from.</param>
    /// <param name="fileName">Pattern to search.</param>
    public static string[] GetFilesInDirectory(string path, string fileName)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Directory.GetFiles(path, fileName, SearchOption.TopDirectoryOnly);

#pragma warning disable CA1416 // Validate platform compatibility
        var files = new List<NtQueryDirectoryFileSearcher.FileInformation>();
        var directories = new List<NtQueryDirectoryFileSearcher.DirectoryInformation>();

        if (!NtQueryDirectoryFileSearcher.TryGetDirectoryContents(path, files, directories))
            return Directory.GetFiles(path, fileName, SearchOption.TopDirectoryOnly);

        var filePaths = new List<string>(files.Count);
        foreach (var file in files)
        {
            if (file.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                filePaths.Add(Path.Combine(file.DirectoryPath, file.FileName));
        }
#pragma warning restore CA1416
        return filePaths.ToArray();
    }

    /// <summary>
    /// Removes invalid characters from a specified file path.
    /// </summary>
    public static string ForceValidFilePath(string text)
    {
        foreach (char c in InvalidFilePathChars)
        {
            if (c != '\\' || c != '/')
                text = text.Replace(c.ToString(), "");
        }

        return text;
    }

    /// <summary>
    /// Tries to delete a directory, if possible.
    /// </summary>
    public static void TryDeleteDirectory(string path, bool recursive = true)
    {
        try { Directory.Delete(path, recursive); }
        catch (Exception) { /* Ignored */ }
    }

    /// <summary>
    /// Tries to delete a file, if possible.
    /// </summary>
    public static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception) { /* Ignored */ }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetFilesExDirectories_Windows(string directory, string fileName, int maxDepth, int minDepth, int currentDepth, List<string> files, bool recurseOnFound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
#pragma warning disable CA1416 // Validate platform compatibility
        var listFileInfo = new List<NtQueryDirectoryFileSearcher.FileInformation>();
        var listDirInfo = new List<NtQueryDirectoryFileSearcher.DirectoryInformation>();
        GetFilesExDirectories_Windows_Internal(directory, fileName, maxDepth, minDepth, currentDepth, files, listFileInfo, listDirInfo, recurseOnFound, token);
#pragma warning restore CA1416 // Validate platform compatibility
    }

    [SupportedOSPlatform("windows5.1.2600")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetFilesExDirectories_Windows_Internal(string directory, string fileName, int maxDepth,
        int minDepth, int currentDepth, List<string> files,
        List<NtQueryDirectoryFileSearcher.FileInformation> fileInfoBuffer,
        List<NtQueryDirectoryFileSearcher.DirectoryInformation> dirInfoBuffer, bool recurseOnFound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stopSearch = false;
        fileInfoBuffer.Clear();
        dirInfoBuffer.Clear();
        
        // We always need to query because we need directories.
        NtQueryDirectoryFileSearcher.TryGetDirectoryContents(directory, fileInfoBuffer, dirInfoBuffer);
        if (currentDepth >= minDepth - 1 && currentDepth < maxDepth)
        {
            foreach (var fileInfo in fileInfoBuffer)
            {
                token.ThrowIfCancellationRequested();
                if (fileInfo.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    stopSearch = !recurseOnFound;
                    files.Add(Path.Combine(fileInfo.DirectoryPath, fileInfo.FileName));
                }
            }
        }

        if (currentDepth + 1 >= maxDepth || stopSearch)
            return;

        foreach (var subdir in dirInfoBuffer.ToArray())
            GetFilesExDirectories_Windows_Internal(subdir.FullPath, fileName, maxDepth, minDepth, currentDepth + 1, files, fileInfoBuffer, dirInfoBuffer, recurseOnFound, token);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void GetFilesExDirectories_Generic(string directory, string fileName, int maxDepth, int minDepth, int currentDepth, List<string> files, bool recurseOnFound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stopSearch = false;
        if (currentDepth >= minDepth - 1 && currentDepth < maxDepth)
        {
            var foundFiles = GetFilesInDirectory(directory, fileName);
            stopSearch = foundFiles.Length > 0 && !recurseOnFound;
            files.AddRange(foundFiles);
        }

        if (currentDepth + 1 >= maxDepth || stopSearch) 
            return;

        foreach (var subdir in Directory.GetDirectories(directory))
            GetFilesExDirectories_Generic(subdir, fileName, maxDepth, minDepth, currentDepth + 1, files, recurseOnFound, token);
    }
}