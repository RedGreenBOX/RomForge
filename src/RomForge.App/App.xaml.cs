using Microsoft.UI.Xaml;

namespace RomForge.App;

public partial class App : Application
{
    private MainWindow? window;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? smokeTimer;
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
            long started=System.Diagnostics.Stopwatch.GetTimestamp();
            window = new MainWindow();
            StartupDiagnostics.Write($"MainWindow constructed: {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
            window.Activate();
            StartupDiagnostics.Write("MainWindow.Activated");
            StartupDiagnostics.Write($"MainWindow activation requested: {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
            if(window.Content is FrameworkElement root)
            {
                if(root.IsLoaded)StartupDiagnostics.Write($"MainWindow loaded: {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
                else
                {
                    void Loaded(object sender,RoutedEventArgs e)
                    {
                        root.Loaded-=Loaded;
                        StartupDiagnostics.Write($"MainWindow loaded: {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
                    }
                    root.Loaded+=Loaded;
                }
            }
            if (Environment.GetEnvironmentVariable("ROMFORGE_SMOKE_TEST") == "1") StartSmokeHeartbeat(window);
        }
        catch (Exception error) { StartupDiagnostics.Fatal("MainWindow", error); }
    }
    private void StartSmokeHeartbeat(MainWindow main)
    {
        nint hwnd=WinRT.Interop.WindowNative.GetWindowHandle(main);
        if(hwnd==0) throw new InvalidOperationException("Main window HWND is missing");
        StartupDiagnostics.Write("SMOKE HWND="+hwnd.ToInt64());
        int ticks=0;
        bool smokeStarted=false,smokePassed=false;
        smokeTimer=main.DispatcherQueue.CreateTimer();
        smokeTimer.Interval=TimeSpan.FromMilliseconds(500);
        smokeTimer.IsRepeating=true;
        smokeTimer.Tick+=async (_,_) =>
        {
            if(main.Content is FrameworkElement root && root.IsLoaded && root.ActualWidth>0 && root.ActualHeight>0)
            {
                ticks++;
                StartupDiagnostics.Write("SMOKE UI heartbeat "+ticks);
                if(ticks>=4&&!smokeStarted)
                {
                    smokeStarted=true;
                    try { await main.RunUiSmokeAsync(); smokePassed=true; }
                    catch(Exception error) { StartupDiagnostics.Fatal("UI smoke navigation",error); }
                }
                if(ticks>=12&&smokePassed&&smokeTimer?.IsRunning==true)
                { smokeTimer.Stop(); StartupDiagnostics.Write("SMOKE UI ready"); }
            }
        };
        main.Closed+=(_,_)=>{smokeTimer?.Stop();StartupDiagnostics.Write("SMOKE window closed");};
        smokeTimer.Start();
    }
}
