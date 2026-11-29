using System.Text.Json;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record PipelinePartition(string Partition,string Workspace,WorkspacePatchRecipe? Patch,PartitionRebuildRecipe Rebuild);
public sealed record PortPipelineRecipe(int SchemaVersion,string SourceSha256,uint Slot,long MaxSuperBytes,ulong ReserveBytes,
    long MaxTotalContentBytes,IReadOnlyList<PipelinePartition> Partitions)
{
    public static PortPipelineRecipe ReadFile(string file)=>RecipeJson.Read<PortPipelineRecipe>(file);
}
public sealed record PipelinePartitionResult(string Partition,string WorkspaceManifestSha256,string ImageSha256,long ImageBytes,string RebuildReport);
public sealed record PortPipelineResult(string Directory,string Status,string SuperFile,string SuperSha256,long SuperBytes,
    IReadOnlyList<PipelinePartitionResult> Partitions,bool FlashEnabled,bool MetadataRoundtripVerified);

/// <summary>Experimental offline pipeline for already exported, explicitly selected partition workspaces.</summary>
public static class PortPipelineExecutor
{
    public static async Task<PortPipelineResult> RunAsync(string sourceSuper,string output,PortPipelineRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxSuperBytes<=0||recipe.MaxTotalContentBytes<0||
            recipe.Partitions==null||recipe.Partitions.Count is <1 or >32)
            throw new InvalidDataException("Invalid pipeline recipe.");
        sourceSuper=Path.GetFullPath(sourceSuper);ImageWorkspace.Ordinary(sourceSuper);
        string sourceDigest=SuperBuildRecipe.Digest(recipe.SourceSha256);
        if(new FileInfo(sourceSuper).Length>recipe.MaxSuperBytes||PipelinePaths.Hash(sourceSuper,token)!=sourceDigest)
            throw new InvalidDataException("Super source size or hash mismatch.");
        SuperMetadata super;
        using(var stream=File.OpenRead(sourceSuper))super=SuperMetadataReader.Read(stream,recipe.Slot);
        var names=new HashSet<string>(StringComparer.Ordinal);
        var inputs=new List<string>();
        long reservedContent=0;
        foreach(var job in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            if(!Regex.IsMatch(job.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",RegexOptions.CultureInvariant)||
                !names.Add(job.Partition)||!super.Partitions.Any(x=>x.Name==job.Partition)||job.Rebuild.Partition!=job.Partition)
                throw new InvalidDataException("Explicit unique existing OS partition required.");
            if(!Path.IsPathFullyQualified(job.Workspace))throw new InvalidDataException("Absolute workspace path required.");
            string workspace=Path.GetFullPath(job.Workspace);inputs.Add(workspace);
            long limit=job.Rebuild.MaxContentBytes;
            if(limit<0||limit>recipe.MaxTotalContentBytes-reservedContent||
                (job.Patch!=null&&(job.Patch.MaxBytes<0||job.Patch.MaxBytes>limit)))
                throw new InvalidDataException("Aggregate workspace budget exceeded.");
            reservedContent+=limit;
            if(job.Rebuild.MaxImageBytes<4096||job.Rebuild.MaxImageBytes>recipe.MaxSuperBytes)
                throw new InvalidDataException("Partition image budget invalid.");
            string expected=SuperBuildRecipe.Digest(job.Rebuild.ManifestSha256);
            if(job.Patch!=null&&SuperBuildRecipe.Digest(job.Patch.ManifestSha256)!=expected)
                throw new InvalidDataException("Pipeline rebuild and patch must pin the same original manifest.");
            if(PipelinePaths.Hash(Path.Combine(workspace,"workspace.json"),token)!=expected)
                throw new InvalidDataException("Workspace manifest hash mismatch.");
        }
        output=PipelinePaths.NewDirectory(output,inputs.ToArray());
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        string phase="initialization";
        try
        {
            string jobsDirectory=Directory.CreateDirectory(Path.Combine(stage,"jobs")).FullName;
            var completed=new List<PipelinePartitionResult>();
            var selected=new List<RebuiltPartitionSelection>();
            foreach(var job in recipe.Partitions)
            {
                token.ThrowIfCancellationRequested();
                string jobRoot=Directory.CreateDirectory(Path.Combine(jobsDirectory,job.Partition)).FullName;
                string workspace=Path.GetFullPath(job.Workspace);
                var rebuild=job.Rebuild;
                if(job.Patch!=null)
                {
                    phase=job.Partition+":patch";
                    var patched=WorkspacePatchExecutor.Apply(workspace,Path.Combine(jobRoot,"patched"),job.Patch,token);
                    workspace=patched.Directory;
                    rebuild=rebuild with{ManifestSha256=patched.ManifestSha256};
                }
                phase=job.Partition+":rebuild";
                string rebuilt=Path.Combine(jobRoot,"rebuilt");
                var result=await PartitionRebuilder.BuildAsync(workspace,rebuilt,rebuild,token);
                if(!result.ObservedMatch||result.Comparison.DifferenceCount!=0||result.Comparison.UnknownCount!=0)
                    throw new InvalidDataException("Rebuilt partition differs from the expected workspace.");
                selected.Add(new(job.Partition,rebuilt,result.Sha256));
                completed.Add(new(job.Partition,result.ManifestSha256,result.Sha256,result.Bytes,
                    "jobs/"+job.Partition+"/rebuilt/rebuild-report.json"));
            }
            phase="super-prepare";
            string prepared=Path.Combine(stage,"prepared");
            var prep=new SuperPreparationRecipe(1,recipe.Slot,recipe.MaxSuperBytes,recipe.ReserveBytes,sourceDigest,selected.AsReadOnly());
            await SuperRecipePreparer.PrepareAsync(sourceSuper,prepared,prep,token);
            phase="super-resize";
            var superRecipe=SuperBuildRecipe.ReadFile(Path.Combine(prepared,"super-recipe.json"));
            var built=await ResizedSuperBuilder.BuildAsync(sourceSuper,Path.Combine(stage,"super.img"),superRecipe,token);
            var final=new PortPipelineResult(output,"EXPERIMENTAL_SUPER", "super.img",built.Sha256,built.Bytes,
                completed.AsReadOnly(),false,false);
            using(var file=File.Create(Path.Combine(stage,"pipeline-report.json")))JsonSerializer.Serialize(file,final,RecipeJson.Options);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return final;
        }
        catch(Exception error) when(error is not OperationCanceledException)
        {
            throw new InvalidOperationException("Pipeline stopped at "+phase+": "+error.Message,error);
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
