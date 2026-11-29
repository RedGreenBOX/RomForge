using System.Text.Json;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record RebuiltPartitionSelection(string Partition,string RebuildDirectory,string Sha256);
public sealed record SuperPreparationRecipe(int SchemaVersion,uint Slot,long MaxBytes,ulong ReserveBytes,string SourceSha256,
    IReadOnlyList<RebuiltPartitionSelection> Partitions)
{
    public static SuperPreparationRecipe ReadFile(string file)=>RecipeJson.Read<SuperPreparationRecipe>(file);
}
public sealed record SuperPreparationResult(string Directory,string RecipeFile,int Partitions,ulong ReplacementBytes,
    string Status,bool FlashEnabled,SuperBudgetReport Budget);

/// <summary>Prepare an explicit resize recipe; does not modify or flash Super.</summary>
public static class SuperRecipePreparer
{
    public static async Task<SuperPreparationResult> PrepareAsync(string source,string output,SuperPreparationRecipe recipe,
        CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxBytes<=0||recipe.Partitions==null||recipe.Partitions.Count is <1 or >128)
            throw new InvalidDataException("Invalid Super preparation recipe.");
        ImageWorkspace.Ordinary(source);
        await using var input=File.OpenRead(source);
        if(input.Length<=0||input.Length>recipe.MaxBytes)throw new InvalidDataException("Super exceeds budget.");
        string digest=Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(input,token));
        if(digest!=SuperBuildRecipe.Digest(recipe.SourceSha256))throw new InvalidDataException("Source Super SHA-256 mismatch.");
        var metadata=SuperMetadataReader.Read(input,recipe.Slot);
        var jobs=new List<(string Name,string Source,long Bytes,string Digest)>();
        var sizes=new Dictionary<string,ulong>(StringComparer.Ordinal);
        var directories=new List<string>();ulong bytes=0;
        foreach(var selection in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            if(!Regex.IsMatch(selection.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",
                RegexOptions.CultureInvariant)||!metadata.Partitions.Any(p=>p.Name==selection.Partition))
                throw new InvalidDataException("Explicit existing OS partition required.");
            string dir=Path.GetFullPath(selection.RebuildDirectory);directories.Add(dir);
            string reportFile=Path.Combine(dir,"rebuild-report.json");
            ImageWorkspace.Ordinary(reportFile);
            using var report=File.OpenRead(reportFile);
            if(report.Length>128L*1024*1024)throw new InvalidDataException("Rebuild report too large.");
            var result=JsonSerializer.Deserialize<PartitionRebuildResult>(report,RecipeJson.Options)??throw new InvalidDataException("Missing report.");
            // Matching observed data is a necessary condition, not cryptographic
            // proof of provenance. Use only trusted locally generated reports.
            string requestedDigest=SuperBuildRecipe.Digest(selection.Sha256);
            if(!result.ObservedMatch||!result.Comparison.ObservedMatch||result.Comparison.UnknownCount!=0||
                result.Comparison.DifferenceCount!=0||result.FlashEnabled||result.ImageFile!="partition.img"||
                result.Status!="EXPERIMENTAL_OBSERVED_MATCH"||result.Partition!=selection.Partition||
                SuperBuildRecipe.Digest(result.Sha256)!=requestedDigest||result.Bytes<=0||
                !sizes.TryAdd(selection.Partition,(ulong)result.Bytes))
                throw new InvalidDataException("Rebuild report does not qualify for preparation.");
            string path=Path.Combine(dir,result.ImageFile);
            ImageWorkspace.Ordinary(path);
            if(new FileInfo(path).Length!=result.Bytes)throw new InvalidDataException("Rebuilt image length mismatch.");
            bytes=checked(bytes+(ulong)result.Bytes);
            if(bytes>(ulong)recipe.MaxBytes)throw new InvalidDataException("Replacement budget exceeded.");
            jobs.Add((selection.Partition,path,result.Bytes,requestedDigest));
        }
        var budget=SuperBudgetPlanner.Analyze(metadata,sizes,recipe.ReserveBytes);
        if(!budget.AggregateFits)throw new InvalidDataException("Replacement sizes exceed Super capacity.");
        _=SuperExtentAllocator.Allocate(metadata,sizes,recipe.ReserveBytes);
        output=PipelinePaths.NewDirectory(output,directories.ToArray());
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            var rows=new List<object>();
            foreach(var job in jobs)
            {
                string name=job.Name+".img";
                PipelinePaths.Copy(job.Source,Path.Combine(stage,name),job.Bytes,job.Digest,token);
                rows.Add(new{partition=job.Name,file=name,sha256=job.Digest});
            }
            using(var file=File.Create(Path.Combine(stage,"super-recipe.json")))
                JsonSerializer.Serialize(file,new{schemaVersion=1,slot=recipe.Slot,maxBytes=recipe.MaxBytes,
                    reserveBytes=recipe.ReserveBytes,sourceSha256=digest,replacements=rows},RecipeJson.Options);
            var result=new SuperPreparationResult(output,"super-recipe.json",jobs.Count,bytes,"EXPERIMENTAL_RECIPE",false,budget);
            using(var file=File.Create(Path.Combine(stage,"preparation-report.json")))JsonSerializer.Serialize(file,result,RecipeJson.Options);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
