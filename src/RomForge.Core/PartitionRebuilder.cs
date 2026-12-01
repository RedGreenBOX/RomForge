using System.Text.Json;
namespace RomForge.Core;

public sealed record PartitionRebuildRecipe(int SchemaVersion,string Partition,string ManifestSha256,
    string Format,string MountPoint,long MaxContentBytes,long MaxImageBytes,string Compression,ToolSpec? Mkfs,ToolSpec? Populate,string Backend="external",long TimestampSeconds=0,bool MetadataChecksums=false,bool WideDescriptors=false,bool SparseFiles=false,bool CompactIndexes=false,bool InlineTails=false)
{
    public static PartitionRebuildRecipe ReadFile(string file)=>RecipeJson.Read<PartitionRebuildRecipe>(file);
}
public sealed record PartitionRebuildResult(string Directory,string Partition,string ImageFile,long Bytes,string Sha256,
    string ManifestSha256,string Status,bool ObservedMatch,bool MetadataRoundtripVerified,bool FlashEnabled,
    WorkspaceRoundtripReport Comparison);

/// <summary>Workspace to filesystem image orchestration using the optional external backend.</summary>
public static class PartitionRebuilder
{
    public static async Task<PartitionRebuildResult> BuildAsync(string workspace,string output,PartitionRebuildRecipe recipe,
        CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxContentBytes<0||recipe.MaxImageBytes<4096||
            recipe.Partition.Length is <1 or >64||!recipe.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'))
            throw new InvalidDataException("Invalid partition rebuild recipe.");
        if(recipe.Backend is not ("external" or "native-erofs" or "native-ext4")||
            (recipe.Backend=="native-erofs"&&(recipe.Format!="erofs"||recipe.Mkfs!=null||recipe.Populate!=null))||
            (recipe.Backend=="native-ext4"&&(recipe.Format!="ext4"||recipe.Compression!="none"||recipe.Mkfs!=null||recipe.Populate!=null))||
            (recipe.Backend=="external"&&recipe.Mkfs==null)||((recipe.MetadataChecksums||recipe.WideDescriptors||recipe.SparseFiles)&&recipe.Backend!="native-ext4")||
            (recipe.CompactIndexes&&(recipe.Backend!="native-erofs"||recipe.Compression!="lz4"))||
            (recipe.InlineTails&&recipe.Backend!="native-erofs"))
            throw new InvalidDataException("Invalid rebuild backend selection.");
        workspace=Path.GetFullPath(workspace);output=PipelinePaths.NewDirectory(output,workspace);
        string manifestPath=Path.Combine(workspace,"workspace.json");
        string digest=PipelinePaths.Hash(manifestPath,token);
        if(digest!=SuperBuildRecipe.Digest(recipe.ManifestSha256))throw new InvalidDataException("Manifest digest mismatch.");
        var before=ImageWorkspace.ReadManifest(workspace);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            string imageFile="partition.img",imagePath=Path.Combine(stage,imageFile);
            long builtBytes;string builtSha;
            string tree=Path.Combine(stage,"tree");
            if(recipe.Backend=="native-erofs")
            {
                var native=NativeErofsWriter.Build(workspace,imagePath,new(1,digest,recipe.MaxImageBytes,
                    recipe.MaxContentBytes,recipe.TimestampSeconds,recipe.Compression,recipe.CompactIndexes,recipe.InlineTails),token);
                builtBytes=native.Bytes;builtSha=native.Sha256;
            }
            else if(recipe.Backend=="native-ext4")
            {
                var native=NativeExt4Writer.Build(workspace,imagePath,new(1,digest,recipe.MaxImageBytes,
                    recipe.MaxContentBytes,recipe.TimestampSeconds,recipe.MetadataChecksums,recipe.WideDescriptors,recipe.SparseFiles),token);
                builtBytes=native.Bytes;builtSha=native.Sha256;
            }
            else
            {
                string metadata=Path.Combine(stage,"metadata");
                var config=AndroidMetadataExporter.Export(before,recipe.MountPoint,metadata,token);
                if(!config.Representable)throw new InvalidDataException("Metadata cannot be represented; run metadata-export for details.");
                ImageWorkspace.Materialize(workspace,tree,recipe.MaxContentBytes,token);
                if(PipelinePaths.Hash(manifestPath,token)!=digest)throw new InvalidDataException("Workspace manifest changed.");
                var build=new AndroidFsBuildRecipe(1,recipe.Format,tree,imagePath,recipe.MountPoint,
                    Path.Combine(metadata,"fs_config"),Path.Combine(metadata,"file_contexts"),
                    recipe.MaxImageBytes,recipe.Compression,recipe.Mkfs!,recipe.Populate);
                var built=await AndroidFileSystemBuilder.BuildAsync(build,token);
                builtBytes=built.Bytes;builtSha=built.Sha256;
            }
            // Re-read actual output; an unsupported or mismatching filesystem cannot
            // be promoted to a Super recipe by the next stage.
            WorkspaceManifest after;
            using(var input=File.OpenRead(imagePath))
                after=ImageWorkspace.Observe(input,recipe.MaxContentBytes,token);
            string observedDirectory=Directory.CreateDirectory(Path.Combine(stage,"observed")).FullName;
            ImageWorkspace.WriteManifest(Path.Combine(observedDirectory,"workspace.json"),after);
            var compare=WorkspaceRoundtrip.Compare(before,after,token);
            bool observed=compare.ObservedMatch&&before.TraversalComplete&&after.TraversalComplete;
            var result=new PartitionRebuildResult(output,recipe.Partition,imageFile,builtBytes,builtSha,digest,
                observed?"EXPERIMENTAL_OBSERVED_MATCH":"EXPERIMENTAL_DIFFERENCES",observed,false,false,compare);
            using(var report=File.Create(Path.Combine(stage,"rebuild-report.json")))
                JsonSerializer.Serialize(report,result,RecipeJson.Options);
            if(PipelinePaths.Hash(manifestPath,token)!=digest)throw new InvalidDataException("Workspace manifest changed.");
            if(Directory.Exists(tree))Directory.Delete(tree,true);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
