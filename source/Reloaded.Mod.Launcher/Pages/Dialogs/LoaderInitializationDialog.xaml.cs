using System.Runtime.ExceptionServices;
using ThemeWindowViewModel = Reloaded.WPF.Theme.Default.WindowViewModel;

namespace Reloaded.Mod.Launcher.Pages.Dialogs;

/// <summary>Runs initialization off the UI thread with explicit cancellation.</summary>
public partial class LoaderInitializationDialog : ReloadedWindow
{
    private readonly Action<CancellationToken, IProgress<LoaderInitializationProgress>> _operation;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly bool _stopsApplication;
    private bool _started;
    private bool _abandoned;
    private bool _finished;
    private bool _succeeded;
    private Exception? _error;

    private LoaderInitializationDialog(Action<CancellationToken, IProgress<LoaderInitializationProgress>> operation, bool stopsApplication)
    {
        InitializeComponent();
        _operation = operation;
        _stopsApplication = stopsApplication;
        var model = (ThemeWindowViewModel)DataContext;
        model.MinimizeButtonVisibility = Visibility.Collapsed;
        model.MaximizeButtonVisibility = Visibility.Collapsed;
        Message.SetResourceReference(TextBlock.TextProperty, stopsApplication ? "LoaderWaitingMessage" : "LoaderWaitingInjectionMessage");
        StopButton.SetResourceReference(ContentControl.ContentProperty, stopsApplication ? "LoaderCancelLaunch" : "LoaderCancelWait");
        ContentRendered += OnContentRendered;
        Closing += OnClosing;
    }

    /// <summary>Returns false after user cancellation; errors propagate on the UI thread.</summary>
    public static bool Run(Action<CancellationToken, IProgress<LoaderInitializationProgress>> operation, bool stopsApplication)
    {
        var dialog = new LoaderInitializationDialog(operation, stopsApplication);
        if (Application.Current.MainWindow is { IsVisible: true } owner) dialog.Owner = owner;
        dialog.ShowDialog();
        if (dialog._error != null) ExceptionDispatchInfo.Capture(dialog._error).Throw();
        return dialog._succeeded;
    }

    /// <summary>Starts a new application, stopping that application if initialization is cancelled.</summary>
    public static void StartApplication(ApplicationLauncher launcher, bool inject)
    {
        if (!inject) { launcher.Start(false); return; }
        Run((token, progress) => launcher.Start(true, token, progress), stopsApplication: true);
    }

    private async void OnContentRendered(object? sender, EventArgs args)
    {
        if (_started) return;
        _started = true;
        var progress = new Progress<LoaderInitializationProgress>(value =>
        {
            if (_finished || _abandoned) return;
            Elapsed.Text = string.Format(CultureInfo.CurrentCulture, (string)FindResource("LoaderElapsedFormat"), value.Elapsed.TotalSeconds);
            if (value.IsTakingLonger)
            {
                SetResourceReference(TitleProperty, "LoaderStillLoadingTitle");
                Notice.Visibility = Visibility.Visible;
            }
        });
        try
        {
            await Task.Run(() => _operation(_cancellation.Token, progress));
            _succeeded = true;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (Exception error) { if (!_abandoned) _error = error; }
        finally
        {
            _finished = true;
            if (!_abandoned) Close();
            _cancellation.Dispose();
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_finished || _abandoned) return;
        _cancellation.Cancel();
        if (!_stopsApplication)
        {
            // Attaching to a running process: stop waiting right away. The injection call can stay blocked
            // (for example behind the bootstrapper's own error box), so let it finish in the background.
            _abandoned = true;
            return;
        }

        // Launching: cancellation terminates the new process, which also unblocks injection; close once that is done.
        args.Cancel = true;
        StopButton.IsEnabled = false;
    }

    private void Stop_Click(object sender, RoutedEventArgs args) => Close();
}
