namespace Reloaded.Mod.Launcher.Pages.BaseSubpages.ApplicationSubPages;

/// <summary>
/// Interaction logic for NonReloadedProcessPage.xaml
/// </summary>
public partial class NonReloadedProcessPage : ApplicationSubPage
{
    public NonReloadedPageViewModel ViewModel { get; set; }

    public NonReloadedProcessPage(ApplicationViewModel appViewModel)
    {
        InitializeComponent();
        ViewModel = new NonReloadedPageViewModel(appViewModel);
    }

    private void Button_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            var process = ViewModel.ApplicationViewModel.SelectedProcess;
            if (process == null || process.HasExited) return;
            // The injector lives inside the operation: if the user stops waiting, it is disposed only after the
            // native injection call returns.
            bool Inject(CancellationToken token, IProgress<LoaderInitializationProgress> progress)
            {
                using var injector = new ApplicationInjector(process);
                injector.Inject(token, progress);
                return true;
            }

            if (LoaderInitializationDialog.Run((token, progress) => Inject(token, progress), stopsApplication: false))
                ViewModel.ApplicationViewModel.ChangeApplicationPage(Lib.Models.Model.Pages.ApplicationSubPage.ReloadedProcess);
        }
        catch (Exception error) { Errors.HandleException(error); }
    }
}