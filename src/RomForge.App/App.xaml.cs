using Microsoft.UI.Xaml;

namespace RomForge.App;

public partial class App : Application
{
    private MainWindow? window;
    public App()
    {
        UnhandledException += (_, e) =>
        {
            StartupDiagnostics.Write("Unhandled WinUI exception: " + e.Exception);
            // Do not continue in an undefined UI state.
            StartupDiagnostics.Fatal("WinUI", e.Exception);
        };
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            StartupDiagnostics.Write("OnLaunched");
            window = new MainWindow();
            if (Environment.GetEnvironmentVariable("ROMFORGE_SMOKE_TEST") == "1") window.RunUiSmoke();
            window.Activate();
            StartupDiagnostics.Write("MainWindow.Activated");
        }
        catch (Exception error) { StartupDiagnostics.Fatal("MainWindow", error); }
    }
}
