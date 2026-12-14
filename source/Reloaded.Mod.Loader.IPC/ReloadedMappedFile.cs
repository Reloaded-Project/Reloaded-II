using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace Reloaded.Mod.Loader.IPC;

/// <summary>
/// [INTERNAL USE ONLY] Used for passing information without a server between loader, launcher and bootstrapper.
/// </summary>
[SupportedOSPlatform("windows")]
public class ReloadedMappedFile : IDisposable
{
    // DO NOT CHANGE. C++ BOOTSTRAPPER RELIES ON THIS NAME TOO!
    public static string GetMappedFileNameForPid(int pid) => $"Reloaded-Mod-Loader-Server-PID-{pid}";

    /// <summary>
    /// Modeled after the typical page size on windows.
    /// Any allocation smaller would allocate at least this size anyway.
    /// </summary>
    public const int AllocationSize = 4096;

    private MemoryMappedFile _memoryMappedFile;
    private MemoryMappedViewAccessor _view;
    
    /// <summary>
    /// Creates or opens a memory mapped file that stores the Reloaded Mod Loader state for a given process ID.
    /// </summary>
    /// <param name="processId">The process ID to open mapped file for.</param>
    public ReloadedMappedFile(int processId)
    {
        _memoryMappedFile = MemoryMappedFile.CreateOrOpen(GetMappedFileNameForPid(processId), AllocationSize);
        try { _view = _memoryMappedFile.CreateViewAccessor(0, AllocationSize); }
        catch { _memoryMappedFile.Dispose(); throw; }
    }

    private ReloadedMappedFile(MemoryMappedFile file)
    {
        _memoryMappedFile = file;
        try { _view = file.CreateViewAccessor(0, AllocationSize, MemoryMappedFileAccess.Read); }
        catch { file.Dispose(); throw; }
    }

    /// <summary>
    /// Returns true if a mapped file containing Reloaded state exists within the process.
    /// </summary>
    /// <param name="processId">The process to check.</param>
    /// <returns>True if exists, else false.</returns>
    public static bool Exists(int processId)
    {
        using var handle = OpenFileMappingW(4 /* FILE_MAP_READ */, false, GetMappedFileNameForPid(processId));
        return !handle.IsInvalid;
    }

    /// <summary>Opens an existing reader without creating a mapping or throwing while it is absent.</summary>
    public static bool TryOpenExisting(int processId, out ReloadedMappedFile file)
    {
        file = null;
        // Keep this reference alive until the managed handle is open, including if the owner exits.
        using var handle = OpenFileMappingW(4 /* FILE_MAP_READ */, false, GetMappedFileNameForPid(processId));
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 2 /* ERROR_FILE_NOT_FOUND */) return false;
            throw new Win32Exception(error);
        }
        file = new ReloadedMappedFile(MemoryMappedFile.OpenExisting(GetMappedFileNameForPid(processId), MemoryMappedFileRights.Read));
        return true;
    }

    /// <summary>
    /// Gets the current state of the mod loader.
    /// </summary>
    public ReloadedLoaderState GetState()
    {
        _view.Read(0, out ReloadedLoaderState state);
        return state;
    }

    /// <summary>
    /// Sets the port for the LiteNetLib server.
    /// </summary>
    /// <param name="port">The port to embed into the state.</param>
    public void SetPort(int port)
    {
        _view.Write(ReloadedLoaderState.PortOffset, port);
    }

    /// <summary>
    /// Sets the flag for the mod loader being initialized.
    /// </summary>
    /// <param name="isInitialized">If Reloaded has successfully finished loading.</param>
    public void SetInitialized(bool isInitialized)
    {
        _view.Write(ReloadedLoaderState.IsInitializedOffset, isInitialized);
    }

    /// <summary>Publishes the extended protocol without changing the legacy port/ready offsets.</summary>
    public void BeginInitialization()
    {
        SetInitialized(false);
        _view.Write(ReloadedLoaderState.StatusOffset, (int)LoaderInitializationStatus.Loading);
        _view.Write(ReloadedLoaderState.FailureLengthOffset, 0);
        _view.Write(ReloadedLoaderState.ProtocolVersionOffset, ReloadedLoaderState.CurrentProtocolVersion);
    }

    /// <summary>Publishes an initialization outcome; deferred loading explicitly allows the game to run.</summary>
    public void SetInitializationStatus(LoaderInitializationStatus status, string failureMessage = null)
    {
        if (status == LoaderInitializationStatus.Failed)
        {
            SetInitialized(false);
            var text = failureMessage ?? "Loader initialization failed.";
            var length = Math.Min(text.Length, ReloadedLoaderState.MaximumFailureCharacters);
            var bytes = System.Text.Encoding.Unicode.GetBytes(text.Substring(0, length));
            _view.WriteArray(ReloadedLoaderState.FailureTextOffset, bytes, 0, bytes.Length);
            _view.Write(ReloadedLoaderState.FailureLengthOffset, length);
        }
        System.Threading.Thread.MemoryBarrier();
        _view.Write(ReloadedLoaderState.StatusOffset, (int)status);
        SetInitialized(status == LoaderInitializationStatus.Ready || status == LoaderInitializationStatus.Deferred);
    }

    /// <summary>Reads a bounded error message after a failed status.</summary>
    public string GetFailureMessage()
    {
        System.Threading.Thread.MemoryBarrier();
        var length = _view.ReadInt32(ReloadedLoaderState.FailureLengthOffset);
        if (length <= 0 || length > ReloadedLoaderState.MaximumFailureCharacters)
            return "Loader initialization failed. See the loader log for details.";
        var bytes = new byte[length * sizeof(char)];
        _view.ReadArray(ReloadedLoaderState.FailureTextOffset, bytes, 0, bytes.Length);
        return System.Text.Encoding.Unicode.GetString(bytes);
    }

    /// <summary>
    /// Disposes this class instance.
    /// </summary>
    public void Dispose()
    {
        _view.Dispose();
        _memoryMappedFile.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode,
        CallingConvention = CallingConvention.Winapi)]
    private static extern SafeMemoryMappedFileHandle OpenFileMappingW(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);
}

/// <summary>Versioned initialization outcomes. Loading is the zero-initialized state.</summary>
public enum LoaderInitializationStatus
{
    Loading = 0,
    Ready = 1,
    Deferred = 2,
    Failed = 3
}

[StructLayout(LayoutKind.Explicit, Size = ReloadedMappedFile.AllocationSize)]
public struct ReloadedLoaderState
{
    public const int PortOffset = 0;
    public const int IsInitializedOffset = PortOffset + sizeof(int);
    public const int ProtocolVersionOffset = 8;
    public const int StatusOffset = 12;
    public const int FailureLengthOffset = 16;
    public const int FailureTextOffset = 32;
    public const int MaximumFailureCharacters = 512;
    public const int CurrentProtocolVersion = 1;

    /// <summary>
    /// Stores the port used to connect to the (LiteNetLib) Reloaded Mod Loader Server.
    /// </summary>
    [FieldOffset(PortOffset)]
    public int Port;

    /// <summary>
    /// True if the loader has finished initializing, else false.
    /// </summary>
    [FieldOffset(IsInitializedOffset)]
    public bool IsInitialized;

    /// <summary>Zero denotes a legacy loader. Unknown newer versions must not be treated as ready.</summary>
    [FieldOffset(ProtocolVersionOffset)]
    public int ProtocolVersion;

    /// <summary>Extended status, valid only when the protocol version is recognized.</summary>
    [FieldOffset(StatusOffset)]
    public LoaderInitializationStatus Status;
}