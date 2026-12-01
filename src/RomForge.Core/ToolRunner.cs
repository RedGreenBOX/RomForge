using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RomForge.Core;

public sealed record ToolSpec(string Executable, string Sha256);
public sealed record ToolResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs explicitly selected, digest-pinned tools, not commands from ROM files.</summary>
public static class ToolRunner
{
    private const int MaxCapturedChars = 256 * 1024;
    public static async Task<ToolResult> RunAsync(ToolSpec tool, IReadOnlyList<string> arguments,
        string workingDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Path.IsPathFullyQualified(tool.Executable) || !Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("Absolute executable and workspace paths required.");
        if (tool.Sha256 == null || tool.Sha256.Length != 64 || !tool.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("A pinned SHA-256 is required.");
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException(workingDirectory);
        if (OperatingSystem.IsWindows() && !string.Equals(Path.GetExtension(tool.Executable), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only direct executable invocation is supported on Windows.");
        cancellationToken.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(tool.Executable);
        await using var input = new FileStream(tool.Executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
        if (!digest.Equals(tool.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Tool SHA-256 mismatch.");
        var start = new ProcessStartInfo
        {
            FileName = tool.Executable, WorkingDirectory = workingDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("Tool failed to start.");
        using var drainCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new List<Task>();
        try
        {
            process.StandardInput.Close();
            var stdout = DrainAsync(process.StandardOutput, drainCancellation.Token);
            var stderr = DrainAsync(process.StandardError, drainCancellation.Token);
            var exit=process.WaitForExitAsync(drainCancellation.Token);
            pending.Add(stdout);pending.Add(stderr);pending.Add(exit);
            // Observe the first failed stream or process wait instead of blocking on exit first.
            while(pending.Count!=0)
            {
                var finished=await Task.WhenAny(pending).WaitAsync(cancellationToken);
                pending.Remove(finished);
                await finished;
                if(ReferenceEquals(finished,exit)&&pending.Count!=0)
                {
                    // A descendant can inherit the pipes after the direct child exits.
                    await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(15),cancellationToken);
                    pending.Clear();
                }
            }
            return new ToolResult(process.ExitCode, await stdout, await stderr);
        }
        catch
        {
            drainCancellation.Cancel();
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            // Cleanup must not wait indefinitely for inherited output pipes.
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw;
        }
    }
    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        bool truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            int keep = Math.Min(count, MaxCapturedChars - text.Length);
            if (keep > 0) text.Append(buffer, 0, keep);
            if (keep < count) truncated = true;
        }
        if (truncated) text.AppendLine().Append("[output truncated]");
        return text.ToString();
    }
}
