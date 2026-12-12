using System.Text.Json;
namespace RomForge.Core;

public sealed record ProjectWorkspaceItem(string Partition,string Role,string SourceSha256,string? Workspace,
    string? Format,string? ManifestSha256,long ContentBytes,int Entries,int IncompleteEntries,string Status);
public sealed record ProjectWorkspaceSet(string Directory,string Status,bool FlashEnabled,long ContentBytes,
    IReadOnlyList<ProjectWorkspaceItem> Partitions);

/// <summary>Convert prepared review images into isolated, metadata-aware filesystem workspaces.
/// No adaptation, rebuilding or compatibility approval is implied.</summary>
public static class ProjectWorkspacePreparer
{
    public static ProjectWorkspaceSet Prepare(PortExecutionResult review,long maxProjectBytes,
        CancellationToken token=default,Action<int,int,string>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        if(review.Status!="REVIEW_WORKSPACE"||review.FlashEnabled||review.Bytes<0||
            maxProjectBytes<=0||review.Bytes>maxProjectBytes||review.Partitions.Count is <1 or >128)
            throw new InvalidDataException("Invalid review project or workspace budget.");
        string root=Path.GetFullPath(review.Directory);
        string output=PipelinePaths.NewDirectory(Path.Combine(root,"workspaces"));
        string stage=Path.Combine(root,".romforge-workspaces-"+Guid.NewGuid().ToString("N"));
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows=new List<ProjectWorkspaceItem>();long total=0;
        Directory.CreateDirectory(stage);
        try
        {
            foreach(var part in review.Partitions)
            {
                token.ThrowIfCancellationRequested();
                if(part.Partition.Length is <1 or >64||
                    !part.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                    !seen.Add(part.Partition)||part.Role is not ("base" or "donor")||
                    part.File!="partitions/"+part.Partition.ToLowerInvariant()+".img")
                    throw new InvalidDataException("Invalid staged partition mapping.");
                progress?.Invoke(rows.Count,review.Partitions.Count,part.Partition);
                string source=Path.Combine(root,part.File);
                ImageWorkspace.Ordinary(source);
                using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);
                string digest=SuperBuildRecipe.Digest(part.Sha256);
                if(input.Length!=part.Bytes||PipelinePaths.HashStream(input,token)!=digest)
                    throw new InvalidDataException("Staged partition changed: "+part.Partition);
                input.Position=0;
                if(part.Kind is not (ImageKind.Ext4 or ImageKind.Erofs or ImageKind.Sparse))
                {
                    rows.Add(new(part.Partition,part.Role,digest,null,null,null,0,0,0,"image-only"));
                    continue;
                }
                string name=part.Partition.ToLowerInvariant(),workspace=Path.Combine(stage,name);
                WorkspaceManifest? manifest=null;
                try
                {
                    using var sparse=part.Kind==ImageKind.Sparse
                        ?SparseImageStream.Open(input,maxProjectBytes,token,leaveOpen:true):null;
                    manifest=ImageWorkspace.Export(sparse??(Stream)input,workspace,
                        maxProjectBytes-review.Bytes-total,token);
                }
                catch(NotSupportedException)
                {
                    rows.Add(new(part.Partition,part.Role,digest,null,null,null,0,0,0,"unsupported-filesystem"));
                }
                input.Position=0;
                if(PipelinePaths.HashStream(input,token)!=digest)
                    throw new InvalidDataException("Staged partition changed during export: "+part.Partition);
                if(manifest==null)continue;
                int incomplete=manifest.Entries.Count(e=>e.XattrStatus!="read"||e.Xattrs==null||
                    (e.Node.Type switch {0x4000=>e.ContentStatus!="directory",0x8000=>e.ContentStatus!="exported",
                        0xa000=>e.ContentStatus!="link-recorded",_=>true}));
                total=checked(total+manifest.ContentBytes);
                rows.Add(new(part.Partition,part.Role,digest,name,manifest.Format,
                    PipelinePaths.Hash(Path.Combine(workspace,"workspace.json"),token),manifest.ContentBytes,
                    manifest.Entries.Count,incomplete,manifest.TraversalComplete&&incomplete==0?
                        "workspace-complete":"review-required"));
            }
            var result=new ProjectWorkspaceSet(output,"REVIEW_WORKSPACES",false,total,rows.AsReadOnly());
            using(var file=new FileStream(Path.Combine(stage,"workspace-set.json"),FileMode.CreateNew,FileAccess.Write))
                JsonSerializer.Serialize(file,result,RecipeJson.Options);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage,output);
            return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
