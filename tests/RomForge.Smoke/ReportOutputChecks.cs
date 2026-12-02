using System.Text.Json;
using RomForge.App;
internal static class ReportOutputChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Report output assertion failed.");}
    internal static async Task Run()
    {
        var small=new{message="Привет",count=4};
        using(var report=await ReportOutput.CreateAsync(small,default))
        {
            Check(!report.Truncated);
            using var json=JsonDocument.Parse(report.Preview);
            Check(json.RootElement.GetProperty("message").GetString()=="Привет");
            Check(ReportOutput.PreviewOnly(small)==report.Preview);
        }
        string data=new string('a',ReportOutput.PreviewLimit*3);
        using var full=await ReportOutput.CreateAsync(new{data},default);
        Check(full.Truncated&&full.Bytes>ReportOutput.PreviewLimit&&full.Preview.Length<=ReportOutput.PreviewLimit+80);
        Check(ReportOutput.PreviewOnly(new{data})==full.Preview);
        var dir=Directory.CreateTempSubdirectory("romforge-report-test-");
        try
        {
            string path=Path.Combine(dir.FullName,"report.json");
            await full.SaveAsync(path);
            Check(new FileInfo(path).Length==full.Bytes);
            using var document=JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Check(document.RootElement.GetProperty("data").GetString()==data);
            await full.SaveAsync(path);
            Check(new FileInfo(path).Length==full.Bytes);
            await File.WriteAllTextAsync(path,"previous");
            try{await full.SaveAsync(path,new CancellationToken(true));throw new Exception("Save cancellation ignored.");}
            catch(OperationCanceledException){}
            Check(await File.ReadAllTextAsync(path)=="previous");
            Check(!dir.EnumerateFiles("*.partial").Any());
        }
        finally{dir.Delete(true);}
        try{await ReportOutput.CreateAsync(small,new CancellationToken(true));throw new Exception("Cancellation ignored.");}
        catch(OperationCanceledException){}
        try{ReportOutput.PreviewOnly(small,new CancellationToken(true));throw new Exception("Cancellation ignored.");}
        catch(OperationCanceledException){}
        Console.WriteLine("Report output: bounded preview, full JSON, repeated save and cancellation verified.");
    }
}
