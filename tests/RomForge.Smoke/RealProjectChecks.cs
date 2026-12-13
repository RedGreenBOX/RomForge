using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RomForge.Core;

internal static class RealProjectChecks
{
    internal sealed record InputPin(string Role,string Partition,string Sha256);
    internal sealed record Recipe(int SchemaVersion,string ProjectFile,string SourceSuper,string SourceSuperSha256,
        string ProfileSha256,string AdapterSha256,IReadOnlyList<InputPin> Inputs,IReadOnlyList<string> Selected,
        ulong ReserveBytes=0,bool BuildReview=false);
    internal sealed record Stage(string Name,string Status,long Milliseconds,string Detail);
    internal sealed record Result(string Status,int Completed,int Total,IReadOnlyList<Stage> Stages,
        string? SuperSha256,string? ArchiveSha256,bool CompatibilityVerified,bool FlashEnabled);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true,MaxDepth=64};
    private static string Digest(string value)
    {
        if(value==null||value.Length!=64||!value.All(Uri.IsHexDigit))throw new InvalidDataException("Expected SHA-256 pin.");
        return value.ToLowerInvariant();
    }
    private static string Full(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new InvalidDataException("Absolute local path required.");
        return Path.GetFullPath(path);
    }
    private static void Ordinary(string path)
    {
        if((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
            throw new InvalidDataException("Expected ordinary file.");
        for(var d=Directory.GetParent(path);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked parent directory.");
    }
    private static bool Inside(string root,string path)
    {
        string relative=Path.GetRelativePath(root,path);
        return !Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
    private static async Task<string> Hash(string path,long limit,CancellationToken token)
    {
        Ordinary(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length<=0||stream.Length>limit)throw new InvalidDataException("Input exceeds byte limit.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,token));
    }
    internal static async Task<int> RunFile(string path,string reportPath,CancellationToken token)
    {
        path=Full(path);reportPath=Full(reportPath);Ordinary(path);
        if(Path.Exists(reportPath)||!Directory.Exists(Path.GetDirectoryName(reportPath)))
            throw new IOException("Report requires a new file in an existing directory.");
        for(var d=Directory.GetParent(reportPath);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked report directory.");
        using var file=File.OpenRead(path);
        if(file.Length>256*1024)throw new InvalidDataException("Project test recipe too large.");
        var recipe=await JsonSerializer.DeserializeAsync<Recipe>(file,Json,token)??throw new InvalidDataException("Missing project test recipe.");
        var project=PortProject.ReadFile(Full(recipe.ProjectFile));
        if(new[]{project.BaseDirectory,project.DonorDirectory,project.StockDirectory,project.OutputDirectory}.Any(d=>Inside(d,reportPath)))
            throw new InvalidDataException("Report must be outside source and project output directories.");
        var result=await Run(recipe,project,token);
        string temporary=reportPath+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;JsonSerializer.Serialize(output,result,Json);output.Flush(true);}
            File.Move(temporary,reportPath,false);created=false;
        }
        finally{if(created)File.Delete(temporary);}
        Console.WriteLine($"Real project: {result.Status}; {result.Completed}/{result.Total}, remaining {result.Total-result.Completed}. Local report saved.");
        return result.Status=="OFFLINE_REVIEW_COMPLETED"?0:result.Status=="CANCELED"?130:1;
    }
    internal static async Task<Result> Run(Recipe recipe,PortProject project,CancellationToken token)
    {
        project=PortProject.Validate(project);
        var stages=new List<Stage>();string? superHash=null,archiveHash=null;
        int total=recipe.BuildReview?8:6;
        string active="input-pins";
        var watch=Stopwatch.StartNew();
        void Begin(string name)
        {
            active=name;watch.Restart();
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"[REAL PROJECT] {stages.Count}/{total}: {name}");
        }
        void Done(string detail)=>stages.Add(new(active,"completed",watch.ElapsedMilliseconds,detail));
        try
        {
            Begin("input-pins");
            if(recipe.SchemaVersion!=1||project.AutoFirmware||recipe.Inputs is not {Count:>0 and <=512}||
                recipe.Selected is not {Count:>=3 and <=128}||Path.Exists(project.OutputDirectory))
                throw new InvalidDataException("Local project test requires new output, explicit pins/selection and AutoFirmware=false.");
            string source=Full(recipe.SourceSuper);
            string pin=Digest(recipe.SourceSuperSha256);
            if(Inside(project.OutputDirectory,source)||await Hash(source,project.MaxBytes,token)!=pin)
                throw new InvalidDataException("Source Super pin mismatch.");
            string profile=project.ProfileFile.Length==0?"":await Hash(project.ProfileFile,1024*1024,token);
            string adapter=project.AdapterFile.Length==0?"":await Hash(project.AdapterFile,1024*1024,token);
            if(profile!=recipe.ProfileSha256||adapter!=recipe.AdapterSha256)
                throw new InvalidDataException("Profile or adapter pin mismatch.");
            var pins=recipe.Inputs.ToDictionary(i=>(i.Role,i.Partition),i=>Digest(i.Sha256));
            Done("Explicit Super, profile and adapter pins matched.");
            Begin("source-analysis");
            var snapshot=await ProjectPlanner.AnalyzeAsync(project,token);
            if(snapshot.ProfileSha256!=profile||snapshot.AdapterSha256!=adapter)
                throw new InvalidDataException("Profile or adapter changed during analysis.");
            var inventory=snapshot.Analysis.Sources.SelectMany(s=>s.Images.Select(i=>(s.Role,i.Name,i.Sha256))).ToArray();
            if(inventory.Length!=pins.Count||inventory.Any(i=>!pins.TryGetValue((i.Role,i.Name),out var hash)||hash!=i.Sha256))
                throw new InvalidDataException("Source inventory differs from explicit image pins.");
            if(!ProjectPlanner.CanPrepare(snapshot))
                throw new InvalidDataException("Identity blockers: "+string.Join(", ",snapshot.Analysis.Issues.Select(i=>i.Code).Distinct()));
            _=ProjectPlanner.CreateRecipe(snapshot,recipe.Selected);
            Done($"Pinned images: {inventory.Length}; selected: {recipe.Selected.Count}; identity checks completed.");
            Begin("stage-images");
            var review=await ProjectPlanner.ExecuteAsync(snapshot,recipe.Selected,token);
            if(review.FlashEnabled||review.Status!="REVIEW_WORKSPACE")throw new InvalidDataException("Unexpected review status.");
            Done($"Staged images: {review.Partitions.Count}; bytes: {review.Bytes}.");
            Begin("export-workspaces");
            var set=ProjectWorkspacePreparer.Prepare(review,project.MaxBytes,token);
            if(set.FlashEnabled||set.Partitions.Any(p=>p.Status is not ("workspace-complete" or "image-only")))
                throw new InvalidDataException("Incomplete workspace evidence: "+string.Join(", ",set.Partitions.Where(p=>p.Status is not ("workspace-complete" or "image-only")).Select(p=>p.Partition+":"+p.Status)));
            Done($"Workspace content bytes: {set.ContentBytes}; rows: {set.Partitions.Count}.");
            Begin("plan-super");
            var plan=await ProjectSuperRecipePlanner.GenerateAsync(set,source,project.MaxBytes,recipe.ReserveBytes,token);
            if(plan.FlashEnabled||plan.Preview.Recipe.SourceSha256!=pin)throw new InvalidDataException("Super plan pin mismatch.");
            PipelineRecipeGenerator.SaveRecipe(Path.Combine(review.Directory,"real-project-pipeline.json"),plan.Preview);
            Done($"Mapped logical partitions: {plan.Preview.Recipe.Partitions.Count}.");
            Begin("static-compatibility");
            long elf=Math.Min(project.MaxBytes,512L*1024*1024),evidence=Math.Min(project.MaxBytes,256L*1024*1024);
            var compatibility=ProjectCompatibility.Analyze(set,plan,elf,evidence,token);
            ProjectCompatibility.SaveReport(Path.Combine(review.Directory,"real-project-compatibility.json"),compatibility);
            Done($"Static findings: {compatibility.Report.Findings.Count}; no runtime compatibility verdict.");
            if(recipe.BuildReview)
            {
                Begin("experimental-super");
                var built=await PortPipelineExecutor.RunAsync(source,Path.Combine(review.Directory,"real-project-super"),plan.Preview.Recipe,token);
                if(built.FlashEnabled||built.Status!="EXPERIMENTAL_SUPER")throw new InvalidDataException("Unexpected build verdict.");
                superHash=built.SuperSha256;
                Done($"Experimental Super SHA-256: {superHash}.");
                Begin("verify-export");
                var archive=await ProjectReviewExport.ExportAsync(review,plan,built,Path.Combine(review.Directory,"real-project-review.zip"),token,includeFinalDiagnostics:true);
                if(!archive.Manifest.IntegrityVerified||archive.Manifest.FlashEnabled||archive.Manifest.CompatibilityVerified)
                    throw new InvalidDataException("Unexpected archive verdict.");
                archiveHash=archive.Sha256;
                Done($"Archive SHA-256: {archiveHash}; integrity verified only.");
            }
            return new("OFFLINE_REVIEW_COMPLETED",stages.Count,total,stages.AsReadOnly(),superHash,archiveHash,false,false);
        }
        catch(OperationCanceledException)
        {
            int completed=stages.Count;stages.Add(new(active,"canceled",watch.ElapsedMilliseconds,"Canceled."));
            return new("CANCELED",completed,total,stages.AsReadOnly(),superHash,archiveHash,false,false);
        }
        catch(Exception error)
        {
            int completed=stages.Count;stages.Add(new(active,"failed",watch.ElapsedMilliseconds,error.GetType().Name+": "+error.Message));
            return new("FAILED",completed,total,stages.AsReadOnly(),superHash,archiveHash,false,false);
        }
    }
}
