using Microsoft.UI.Xaml;
using SweetFtp.App.Services;

namespace SweetFtp.App;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            e.SetObserved();
        };
    }

    public static MainWindow? MainWindow { get; private set; }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        await AppServices.InitializeAsync();
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception);

        // Keep the app alive for non-fatal UI errors; the error is surfaced in the message log.
        e.Handled = true;
        MainWindow?.ViewModel.ReportError(e.Exception.Message);
    }
}
