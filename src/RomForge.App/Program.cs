using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace RomForge.App;

internal static class Program
{
    [DllImport("Microsoft.ui.xaml.dll")]
    private static extern void XamlCheckProcessRequirements();

    [STAThread]
    private static int Main(string[] args)
    {
        StartupDiagnostics.Write("Process start");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            StartupDiagnostics.Write("Unhandled CLR exception: " + e.ExceptionObject);
        try
        {
            XamlCheckProcessRequirements();
            WinRT.ComWrappersSupport.InitializeComWrappers();
            StartupDiagnostics.Write("Starting WinUI");
            Application.Start(callback =>
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(
                        new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                    _ = new App();
                }
                catch (Exception error) { StartupDiagnostics.Fatal("Application initialization", error); }
            });
            StartupDiagnostics.Write("Process exit");
            return 0;
        }
        catch (Exception error)
        {
            StartupDiagnostics.Fatal("WinUI startup", error);
            return 1;
        }
    }
}
