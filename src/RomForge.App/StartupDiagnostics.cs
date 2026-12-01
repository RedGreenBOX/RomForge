using System.Runtime.InteropServices;

namespace RomForge.App;

internal static class StartupDiagnostics
{
    private static readonly object Gate = new();
    private static string? logPath;
    private static string? LogPath
    {
        get
        {
            if (logPath != null) return logPath;
            foreach (string folder in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RomForge", "Logs"),
                Path.Combine(Path.GetTempPath(), "RomForge", "Logs")
            })
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string candidate = Path.Combine(folder, $"startup-{Environment.ProcessId}.log");
                    using (File.Open(candidate, FileMode.Append, FileAccess.Write, FileShare.Read)) { }
                    return logPath = candidate;
                }
                catch (Exception) { }
            }
            return null;
        }
    }

    internal static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                string? path = LogPath;
                if (path == null) return;
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} [{RuntimeInformation.ProcessArchitecture}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception) { /* Diagnostics must not prevent startup. */ }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint hwnd, string text, string caption, uint type);

    internal static void Fatal(string stage, Exception error)
    {
        Write($"FATAL {stage}: {error}");
        if (Environment.GetEnvironmentVariable("ROMFORGE_SMOKE_TEST") != "1")
        {
            try
            {
                MessageBoxW(0, $"RomForge не может запуститься.\n{stage}: {error.Message}\nHRESULT: 0x{error.HResult:X8}\n\nЖурнал: {LogPath ?? "недоступен"}",
                    "RomForge", 0x10);
            }
            catch (Exception) { }
        }
        Environment.Exit(1);
    }
}
