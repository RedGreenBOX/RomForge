using System.Text.Json;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record PipelinePartition(string Partition,string Workspace,WorkspacePatchRecipe? Patch,PartitionRebuildRecipe Rebuild);
public sealed record PortPipelineRecipe(int SchemaVersion,string SourceSha256,uint Slot,long MaxSuperBytes,ulong ReserveBytes,
    long MaxTotalContentBytes,IReadOnlyList<PipelinePartition> Partitions,int MaxParallelPartitions=1)
{
    public static PortPipelineRecipe ReadFile(string file)=>RecipeJson.Read<PortPipelineRecipe>(file);
}
public sealed record PipelinePartitionResult(string Partition,string WorkspaceManifestSha256,string ImageSha256,long ImageBytes,string RebuildReport,string? SignedImage=null,AvbSigningResult? Signing=null);
public sealed record PortPipelineResult(string Directory,string Status,string SuperFile,string SuperSha256,long SuperBytes,
    IReadOnlyList<PipelinePartitionResult> Partitions,bool FlashEnabled,bool MetadataRoundtripVerified);

/// <summary>Experimental offline pipeline for already exported, explicitly selected partition workspaces.</summary>
public static class PortPipelineExecutor
{
    public static async Task<PortPipelineResult> RunAsync(string sourceSuper,string output,PortPipelineRecipe recipe,CancellationToken token=default,IReadOnlyDictionary<string,FirmwareAvbPolicy>? signing=null,string? keyPem=null,Action<int,int,string>? progress=null)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxSuperBytes<=0||recipe.MaxTotalContentBytes<0||
            recipe.Partitions==null||recipe.Partitions.Count is <1 or >32||recipe.MaxParallelPartitions is <1 or >2)
            throw new InvalidDataException("Invalid pipeline recipe.");
        sourceSuper=Path.GetFullPath(sourceSuper);ImageWorkspace.Ordinary(sourceSuper);
        string sourceDigest=SuperBuildRecipe.Digest(recipe.SourceSha256);
        if(new FileInfo(sourceSuper).Length>recipe.MaxSuperBytes||PipelinePaths.Hash(sourceSuper,token)!=sourceDigest)
            throw new InvalidDataException("Super source size or hash mismatch.");
        SuperMetadata super;
        using(var stream=File.OpenRead(sourceSuper))super=SuperMetadataReader.Read(stream,recipe.Slot);
        var available=super.Partitions.Select(p=>p.Name).ToHashSet(StringComparer.Ordinal);
        var names=new HashSet<string>(StringComparer.Ordinal);
        var inputs=new List<string>();
        long reservedContent=0;
        foreach(var job in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            if(!Regex.IsMatch(job.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",RegexOptions.CultureInvariant)||
                !names.Add(job.Partition)||!available.Contains(job.Partition)||job.Rebuild.Partition!=job.Partition)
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
        if(signing!=null&&(string.IsNullOrWhiteSpace(keyPem)||signing.Count!=names.Count||
            signing.Keys.Any(k=>!names.Contains(k))))
            throw new InvalidDataException("Signed pipeline requires one explicit AVB policy per rebuilt partition.");
        output=PipelinePaths.NewDirectory(output,inputs.ToArray());
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        string phase="initialization";
        try
        {
            string jobsDirectory=Directory.CreateDirectory(Path.Combine(stage,"jobs")).FullName;
            var completed=new PipelinePartitionResult[recipe.Partitions.Count];
            var replacements=new SuperReplacement[recipe.Partitions.Count];
            // Opt-in native unsigned work only; weak machines and external tools remain serial.
            int workers=recipe.MaxParallelPartitions==2&&signing==null&&Environment.ProcessorCount>=4&&
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes>=4L*1024*1024*1024&&
                recipe.Partitions.All(j=>j.Rebuild.Backend is "native-ext4" or "native-erofs")?2:1;
            phase="partition-jobs";
            int completedCount=0,totalSteps=recipe.Partitions.Count+1;
            progress?.Invoke(0,totalSteps,"partition-rebuild");
            async Task RunJob(int index,CancellationToken jobToken)
            {
                var job=recipe.Partitions[index];
                string jobPhase=job.Partition+":initialize";
                try
                {
                jobToken.ThrowIfCancellationRequested();
                string jobRoot=Directory.CreateDirectory(Path.Combine(jobsDirectory,job.Partition)).FullName;
                string workspace=Path.GetFullPath(job.Workspace);
                var rebuild=job.Rebuild;
                if(job.Patch!=null)
                {
                    jobPhase=job.Partition+":patch";
                    var patched=WorkspacePatchExecutor.Apply(workspace,Path.Combine(jobRoot,"patched"),job.Patch,jobToken);
                    workspace=patched.Directory;
                    rebuild=rebuild with{ManifestSha256=patched.ManifestSha256};
                }
                jobPhase=job.Partition+":rebuild";
                string rebuilt=Path.Combine(jobRoot,"rebuilt");
                var result=await PartitionRebuilder.BuildAsync(workspace,rebuilt,rebuild,jobToken);
                if(!result.ObservedMatch||result.Comparison.DifferenceCount!=0||result.Comparison.UnknownCount!=0)
                    throw new InvalidDataException("Rebuilt partition differs from the expected workspace.");
                if(result.Status!="EXPERIMENTAL_OBSERVED_MATCH"||result.FlashEnabled||result.ImageFile!="partition.img"||result.Partition!=job.Partition||result.Bytes<=0)
                    throw new InvalidDataException("Invalid rebuild result for Super assembly.");
                string imagePath=Path.Combine(rebuilt,result.ImageFile);
                ImageWorkspace.Ordinary(imagePath);
                if(new FileInfo(imagePath).Length!=result.Bytes)throw new InvalidDataException("Rebuilt image length mismatch.");
                if(signing==null)replacements[index]=new(job.Partition,imagePath,result.Sha256);
                string? signedImage=null;AvbSigningResult? signed=null;
                if(signing!=null)
                {
                    jobPhase=job.Partition+":avb";
                    var policy=signing[job.Partition];
                    if(policy.Mode!="hashtree-footer"||!FirmwarePipeline.ValidDescriptorName(job.Partition,policy.DescriptorName))
                        throw new InvalidDataException("Logical partition requires an explicit matching hashtree policy.");
                    signedImage="jobs/"+job.Partition+"/signed.img";
                    signed=AvbWriter.Build(Path.Combine(rebuilt,result.ImageFile),Path.Combine(stage,signedImage),keyPem!,
                        policy.Recipe(result.Sha256,result.Bytes,recipe.MaxSuperBytes),jobToken);
                    replacements[index]=new(job.Partition,Path.Combine(stage,signedImage),signed.OutputSha256);
                    signed=signed with{Output=signedImage};
                }
                completed[index]=new(job.Partition,result.ManifestSha256,result.Sha256,result.Bytes,
                    "jobs/"+job.Partition+"/rebuilt/rebuild-report.json",signedImage,signed);
                int done=Interlocked.Increment(ref completedCount);
                progress?.Invoke(done,totalSteps,job.Partition);
                }
                catch(Exception error) when(error is not OperationCanceledException)
                {throw new InvalidOperationException(jobPhase+": "+error.Message,error);}
            }
            if(workers==1)
            {
                for(int i=0;i<recipe.Partitions.Count;i++)await RunJob(i,token);
            }
            else
            {
                await Parallel.ForEachAsync(Enumerable.Range(0,recipe.Partitions.Count),
                    new ParallelOptions{MaxDegreeOfParallelism=workers,CancellationToken=token},
                    async (index,jobToken)=>await RunJob(index,jobToken));
            }
            // The rebuilds are owned by this transaction. Reuse them directly instead of
            // duplicating all images in a second preparation directory. The builder checks
            // capacity, source digest, replacement digests and readback independently.
            var superRecipe=new SuperBuildRecipe(recipe.Slot,recipe.MaxSuperBytes,recipe.ReserveBytes,sourceDigest,Array.AsReadOnly(replacements));
            phase="super-resize";
            progress?.Invoke(recipe.Partitions.Count,totalSteps,"super-resize");
            var built=await ResizedSuperBuilder.BuildAsync(sourceSuper,Path.Combine(stage,"super.img"),superRecipe,token);
            foreach(var replacement in replacements)
                if(!built.PartitionHashes.TryGetValue(replacement.Partition,out string? sha)||sha!=SuperBuildRecipe.Digest(replacement.Sha256))
                    throw new InvalidDataException("Super partition readback mismatch.");
            var final=new PortPipelineResult(output,"EXPERIMENTAL_SUPER", "super.img",built.Sha256,built.Bytes,
                Array.AsReadOnly(completed),false,false);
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
