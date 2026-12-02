using System.Security.Cryptography;
using RomForge.Core;

internal static class ToolLimitChecks
{
    static async Task Reject<T>(Func<Task> action)where T:Exception
    {try{await action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static async Task Run()
    {
        string exe=Environment.ProcessPath??throw new InvalidOperationException("Missing process path.");
        using var file=File.OpenRead(exe);
        string digest=Convert.ToHexString(await SHA256.HashDataAsync(file));
        var spec=new ToolSpec(exe,digest);
        var dir=Directory.CreateTempSubdirectory("romforge-tool-check-");
        try
        {
            await Reject<ArgumentException>(()=>ToolRunner.RunAsync(spec,["a\0b"],dir.FullName));
            await Reject<ArgumentException>(()=>ToolRunner.RunAsync(spec,new string[4097],dir.FullName));
            await Reject<ArgumentOutOfRangeException>(()=>ToolRunner.RunAsync(spec,[],dir.FullName,timeout:TimeSpan.Zero));
            string[] arguments=Path.GetFileNameWithoutExtension(exe).Equals("dotnet",StringComparison.OrdinalIgnoreCase)
                ?[typeof(ToolLimitChecks).Assembly.Location,"--tool-test-wait"]:["--tool-test-wait"];
            await Reject<TimeoutException>(()=>ToolRunner.RunAsync(spec,arguments,dir.FullName,timeout:TimeSpan.FromMilliseconds(500)));
        }
        finally
        {
            // Windows can briefly retain directory handles after process exit.
            for(int attempt=0;;attempt++)
            {
                try{dir.Delete(true);break;}
                catch(IOException) when(attempt<20){await Task.Delay(100);}
                catch(UnauthorizedAccessException) when(attempt<20){await Task.Delay(100);}
            }
        }
        Console.WriteLine("External tool argument limits and execution deadline verified.");
    }
}
