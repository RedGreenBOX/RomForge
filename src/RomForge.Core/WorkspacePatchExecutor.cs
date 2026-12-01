using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
namespace RomForge.Core;

public sealed record WorkspaceFileEdit(string Path,AndroidTextRecipe? Text,string? SourceSha256,string? ResultSha256,IReadOnlyList<BytePatch>? Bytes);
public sealed record WorkspacePatchRecipe(int SchemaVersion,string ManifestSha256,long MaxBytes,IReadOnlyList<WorkspaceFileEdit> Edits)
{
    public static WorkspacePatchRecipe ReadFile(string path)=>RecipeJson.Read<WorkspacePatchRecipe>(path);
}
public sealed record WorkspacePatchRecord(string Path,string BeforeSha256,string AfterSha256,ulong BeforeBytes,ulong AfterBytes);
public sealed record WorkspacePatchResult(string Directory,string ManifestSha256,int Files,long ContentBytes,
    IReadOnlyList<WorkspacePatchRecord> Changes,bool FlashEnabled);

/// <summary>Transactional patching of exported blobs, preserving the original metadata ledger.</summary>
public static class WorkspacePatchExecutor
{
    public static WorkspacePatchResult Apply(string source,string output,WorkspacePatchRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxBytes<0||recipe.Edits==null||recipe.Edits.Count is <1 or >1000)
            throw new InvalidDataException("Invalid workspace patch recipe.");
        source=Path.GetFullPath(source);output=PipelinePaths.NewDirectory(output,source);
        string manifestFile=Path.Combine(source,"workspace.json");
        string manifestHash=PipelinePaths.Hash(manifestFile,token);
        if(manifestHash!=SuperBuildRecipe.Digest(recipe.ManifestSha256))throw new InvalidDataException("Workspace manifest hash mismatch.");
        var manifest=ImageWorkspace.ReadManifest(source);
        if(!manifest.TraversalComplete)throw new InvalidDataException("Incomplete workspace traversal.");
        var edits=new Dictionary<string,WorkspaceFileEdit>(StringComparer.Ordinal);
        foreach(var edit in recipe.Edits)
            if(edit==null||string.IsNullOrEmpty(edit.Path)||!edits.TryAdd(edit.Path,edit))
                throw new InvalidDataException("Invalid or duplicate workspace edit.");
        var entries=manifest.Entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        var aliases=manifest.Entries.Where(e=>e.Node.Type!=0x4000).GroupBy(e=>e.Node.Id).ToDictionary(g=>g.Key,g=>g.Count());
        foreach(var e in edits.Values)
        {
            if(!entries.TryGetValue(e.Path,out var old)||old.Node.Type!=0x8000||old.ContentStatus!="exported"||
                aliases[old.Node.Id]!=1||old.Blob==null||old.Sha256==null)
                throw new InvalidDataException("Patch requires a unique exported regular file: "+e.Path);
            if(e.Text!=null?(e.Bytes!=null||e.SourceSha256!=null||e.ResultSha256!=null):
                (e.Bytes==null||e.SourceSha256==null||e.ResultSha256==null))
                throw new InvalidDataException("Choose exactly one edit kind.");
            string expected=SuperBuildRecipe.Digest(e.Text?.SourceSha256??e.SourceSha256);
            if(expected!=SuperBuildRecipe.Digest(old.Sha256))throw new InvalidDataException("Edit differs from ledger hash.");
            string basename=e.Path.Split('/').Last();
            if(e.Text!=null&&(e.Text.Kind=="build.prop"?basename!="build.prop":!basename.StartsWith("fstab",StringComparison.Ordinal)))
                throw new InvalidDataException("Text recipe does not match file kind.");
        }
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            string blobs=Directory.CreateDirectory(Path.Combine(stage,"blobs")).FullName;
            var rows=new List<WorkspaceEntry>();var changes=new List<WorkspacePatchRecord>();
            var blobNames=new HashSet<string>(StringComparer.Ordinal);long total=0;
            foreach(var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                if(entry.Node.Type==0x4000)
                {
                    if(entry.ContentStatus!="directory")throw new InvalidDataException("Unreadable directory.");
                    rows.Add(entry);continue;
                }
                if(entry.Node.Type==0xa000)
                {
                    if(entry.ContentStatus!="link-recorded"||entry.LinkBase64==null||entry.Sha256==null)
                        throw new InvalidDataException("Unreadable link.");
                    byte[] link=Convert.FromBase64String(entry.LinkBase64);
                    if((ulong)link.Length!=entry.Node.Size||Convert.ToHexStringLower(SHA256.HashData(link))!=SuperBuildRecipe.Digest(entry.Sha256)||
                        link.Length>recipe.MaxBytes-total)throw new InvalidDataException("Link evidence or budget mismatch.");
                    total+=link.Length;rows.Add(entry);continue;
                }
                if(entry.Node.Type!=0x8000||entry.ContentStatus!="exported"||entry.Blob==null||entry.Sha256==null)
                    throw new NotSupportedException("Incomplete or special file: "+entry.Path);
                if(entry.Blob.Length!=12||!entry.Blob.EndsWith(".bin",StringComparison.Ordinal)||
                    !entry.Blob[..8].All(char.IsAsciiDigit)||!blobNames.Add(entry.Blob))
                    throw new InvalidDataException("Invalid or duplicate blob identifier.");
                string from=Path.Combine(source,"blobs",entry.Blob),to=Path.Combine(blobs,entry.Blob);
                ImageWorkspace.Ordinary(from);
                if((ulong)new FileInfo(from).Length!=entry.Node.Size)throw new InvalidDataException("Blob size mismatch.");
                string before=SuperBuildRecipe.Digest(entry.Sha256);
                if(edits.TryGetValue(entry.Path,out var edit))
                {
                    if(entry.Node.Size>(ulong)(recipe.MaxBytes-total))throw new InvalidDataException("Patch input exceeds budget.");
                    if(edit.Text!=null)AndroidTextEditor.Apply(from,to,edit.Text,token);
                    else FilePatchEngine.Apply(from,to,edit.SourceSha256!,edit.ResultSha256!,edit.Bytes!,recipe.MaxBytes-total,token);
                    string after=PipelinePaths.Hash(to,token);
                    long length=new FileInfo(to).Length;
                    if(length>recipe.MaxBytes-total)throw new InvalidDataException("Patched content exceeds budget.");
                    changes.Add(new(entry.Path,before,after,entry.Node.Size,(ulong)length));
                    total+=length;rows.Add(entry with{Node=entry.Node with{Size=(ulong)length},Sha256=after});
                }
                else
                {
                    if(entry.Node.Size>(ulong)(recipe.MaxBytes-total))throw new InvalidDataException("Content exceeds budget.");
                    PipelinePaths.Copy(from,to,(long)entry.Node.Size,before,token);
                    total+=(long)entry.Node.Size;rows.Add(entry);
                }
            }
            if(PipelinePaths.Hash(manifestFile,token)!=manifestHash)throw new InvalidDataException("Source manifest changed.");
            string newManifest=Path.Combine(stage,"workspace.json");
            using(var file=File.Create(newManifest))
                JsonSerializer.Serialize(file,manifest with{Entries=rows.AsReadOnly(),ContentBytes=total,RebuildVerified=false},
                    new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true,MaxDepth=32});
            var result=new WorkspacePatchResult(output,PipelinePaths.Hash(newManifest,token),blobNames.Count,total,changes.AsReadOnly(),false);
            using(var file=File.Create(Path.Combine(stage,"patch-report.json")))JsonSerializer.Serialize(file,result,RecipeJson.Options);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}

internal static class PipelinePaths
{
    internal static string NewDirectory(string output,params string[] inputs)
    {
        output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if(Path.Exists(output))throw new IOException("Output exists.");
        var parent=Directory.GetParent(output)??throw new IOException("Missing output parent.");
        if(!parent.Exists)throw new DirectoryNotFoundException(parent.FullName);
        for(var d=parent;d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked output directory.");
        foreach(string input in inputs)
        {
            string rel=Path.GetRelativePath(Path.GetFullPath(input),output);
            if(!Path.IsPathRooted(rel)&&rel!=".."&&!rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Output must be outside input workspace.");
        }
        return output;
    }
    internal static string Hash(string file,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(file);
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        return HashStream(input,token);
    }
    internal static string HashStream(Stream input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int limit=1024*1024;
        int size=input.CanSeek?(int)Math.Clamp(input.Length-input.Position,1,limit):limit;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int n;
            while((n=input.Read(buffer,0,size))!=0){token.ThrowIfCancellationRequested();h.AppendData(buffer,0,n);}
            token.ThrowIfCancellationRequested();
            return Convert.ToHexStringLower(h.GetHashAndReset());
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    internal static void Copy(string source,string dest,long bytes,string expected,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(source);
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        if(input.Length!=bytes||bytes<0)throw new InvalidDataException("Input size mismatch.");
        string digest=SuperBuildRecipe.Digest(expected);
        int size=(int)Math.Clamp(bytes,1,1024*1024);
        byte[] buffer=ArrayPool<byte>.Shared.Rent(size);
        bool created=false,complete=false;
        try
        {
            using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.SequentialScan))
            {
                created=true;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long left=bytes;
                while(left>0)
                {
                    token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,size);
                    input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);output.Write(buffer,0,n);left-=n;
                }
                if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=digest)
                    throw new InvalidDataException("Input digest mismatch.");
                token.ThrowIfCancellationRequested();output.Flush(true);
            }
            token.ThrowIfCancellationRequested();complete=true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if(created&&!complete)File.Delete(dest);
        }
    }
}
