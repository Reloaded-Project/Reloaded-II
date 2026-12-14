using dll_syringe.Net.Sys;

namespace Reloaded.Mod.Launcher.Lib.Utility;

/// <summary>
/// Class that can be used to inject Reloaded into an active process.
/// </summary>
public unsafe class ApplicationInjector : IDisposable
{
    private readonly int _modLoaderSetupTimeout;
    private readonly int _modLoaderSetupSleepTime;

    private Process _process;
    private CSyringe* _syringe;

    /// <summary/>
    public ApplicationInjector(Process process)
    {
        _process  = process;
        _syringe = NativeMethods.syringe_for_suspended_process((uint)_process.Id);

        var loaderConfig = IoC.Get<LoaderConfig>();
        _modLoaderSetupTimeout   = loaderConfig.LoaderSetupTimeout;
        _modLoaderSetupSleepTime = loaderConfig.LoaderSetupSleeptime;
    }
    
    ~ApplicationInjector() => Dispose();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_syringe != null)
        {
            NativeMethods.syringe_free(_syringe);
            _syringe = null;
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Injects the Reloaded bootstrapper into an active process.
    /// </summary>
    /// <exception cref="ArgumentException">DLL Injection failed, likely due to bad DLL or application.</exception>
    public void Inject() => Inject(CancellationToken.None);

    /// <summary>Injects and waits for readiness or explicit deferred initialization. Cancelling stops waiting only.</summary>
    public void Inject(CancellationToken cancellationToken, IProgress<LoaderInitializationProgress>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // TODO: This is slow and wasteful, change this when we change encoding in injector.
        var bootstrapperPath = GetBootstrapperPath(_process);
        var bootstrapperPathBytes = Encoding.UTF8.GetBytes(bootstrapperPath);
        var bootstrapperPathWithNull = new byte[bootstrapperPathBytes.Length + 1];
        Array.Copy(bootstrapperPathBytes, bootstrapperPathWithNull, bootstrapperPathBytes.Length);
        bootstrapperPathWithNull[bootstrapperPathBytes.Length] = 0;

        bool success;
        fixed(byte* bootstrapperPathPtr = bootstrapperPathWithNull)
        {
            success = NativeMethods.syringe_inject(_syringe, bootstrapperPathPtr);
        }
        
        if (!success)
            throw new ArgumentException(Resources.ErrorDllInjectionFailed.Get());

        ReloadedMappedFile? file = null;
        try
        {
            LoaderInitializationWaiter.Wait(() =>
            {
                if (file == null && !ReloadedMappedFile.TryOpenExisting(_process.Id, out file)) return null;
                return file.GetState();
            }, () => _process.HasExited, () => file!.GetFailureMessage(),
                _modLoaderSetupTimeout, _modLoaderSetupSleepTime, cancellationToken, progress);
        }
        finally
        {
            file?.Dispose();
        }
    }

    private string GetBootstrapperPath(Process process)
    {
        var config = IoC.Get<LoaderConfig>();
        return process.Is64Bit() ? config.Bootstrapper64Path : config.Bootstrapper32Path;
    }

}