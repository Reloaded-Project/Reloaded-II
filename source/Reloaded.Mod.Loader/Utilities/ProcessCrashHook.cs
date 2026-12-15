using Reloaded.Hooks.Definitions.Structs;

namespace Reloaded.Mod.Loader.Utilities;

/// <summary>
/// Hook that handles dump generation on process crashing.
/// </summary>
public unsafe class ProcessCrashHook
{
    private static IHook<UnhandledExceptionFilterFuncPtr> _unhandledExceptionFilterHook;
    private static delegate*<IntPtr, int> _handleCrash;
    private static bool _initialized;

    public ProcessCrashHook(delegate*<IntPtr, int> handler, IReloadedHooks hooks)
    {
        if (_initialized)
            return;

        _initialized = true;
        _handleCrash = handler;
        // Note: Crashes call KernelBase's directly, kernel32's export is only a stub.
        var unhandledAddr = Kernel32.GetProcAddress(Kernel32.GetModuleHandle("kernelbase.dll"), "UnhandledExceptionFilter");
        if (unhandledAddr == IntPtr.Zero)
            unhandledAddr = Kernel32.GetProcAddress(Kernel32.GetModuleHandle("kernel32.dll"), "UnhandledExceptionFilter");

        if (unhandledAddr != IntPtr.Zero)
            _unhandledExceptionFilterHook = hooks.CreateHook<UnhandledExceptionFilterFuncPtr>(typeof(ProcessCrashHook), nameof(CrashHandlerImpl), (long)unhandledAddr).Activate();
    }

    [UnmanagedCallersOnly(CallConvs = new []{ typeof(CallConvStdcall) })]
    private static int CrashHandlerImpl(IntPtr exceptionPointers)
    {
        var result = _unhandledExceptionFilterHook.OriginalFunction.Value.Invoke(exceptionPointers);
        if ((Kernel32.EXCEPTION_FLAG)result != Kernel32.EXCEPTION_FLAG.EXCEPTION_CONTINUE_EXECUTION) // Recovered, not a crash.
            _handleCrash(exceptionPointers);

        return result;
    }

    [Hooks.Definitions.X64.Function(Hooks.Definitions.X64.CallingConventions.Microsoft)]
    [Hooks.Definitions.X86.Function(Hooks.Definitions.X86.CallingConventions.Stdcall)]
    public struct UnhandledExceptionFilterFuncPtr { public FuncPtr<IntPtr, int> Value; }
}