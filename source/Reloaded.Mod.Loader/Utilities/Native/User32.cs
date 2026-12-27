namespace Reloaded.Mod.Loader.Utilities.Native;

public static unsafe class User32
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern int MessageBox(int hWnd, String text, String caption, uint type);

    [DllImport("user32.dll")]
    private static extern int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint param);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, uint* processId);

    [DllImport("user32.dll")]
    private static extern int IsWindowVisible(nint window);

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();

    public static nint GetVisibleWindow()
    {
        nint result = 0;
        EnumWindows(&CheckWindow, (nint)(&result));
        return result;
    }

    [UnmanagedCallersOnly]
    private static int CheckWindow(nint window, nint result)
    {
        uint processId;
        GetWindowThreadProcessId(window, &processId);
        if (processId != (uint)System.Environment.ProcessId || IsWindowVisible(window) == 0 || window == GetConsoleWindow())
            return 1; // Keep looking

        *(nint*)result = window;
        return 0;
    }
}