namespace RomForge.Core;
public sealed record WorkspaceTextPreview(WorkspacePatchRecipe Recipe,TextEditPreview Text);

/// <summary>Build a workspace patch recipe from one explicitly chosen virtual text file.</summary>
public static class WorkspaceTextEditor
{
    public static WorkspaceTextPreview Preview(string workspace,string path,string kind,IReadOnlyList<PropertyChange>? properties,
        IReadOnlyList<FstabChange>? fstab,long maxBytes,CancellationToken token=default)
    {
        if(maxBytes<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        workspace=Path.GetFullPath(workspace);
        string manifestFile=Path.Combine(workspace,"workspace.json");
        string sha=PipelinePaths.Hash(manifestFile,token);
        var m=ImageWorkspace.ReadManifest(workspace);
        if(!m.TraversalComplete||m.ContentBytes>maxBytes)throw new InvalidDataException("Incomplete or over-budget workspace.");
        var entry=m.Entries.SingleOrDefault(x=>x.Path==path)??throw new FileNotFoundException(path);
        string name=path.Split('/').Last();
        if(kind=="build.prop"?name!="build.prop":kind!="fstab"||!name.StartsWith("fstab",StringComparison.Ordinal))
            throw new InvalidDataException("Text kind does not match path.");
        if(entry.Node.Type!=0x8000||entry.ContentStatus!="exported"||entry.Sha256==null||entry.Blob==null||
            m.Entries.Count(x=>x.Node.Id==entry.Node.Id)!=1||entry.Blob.Length!=12||
            !entry.Blob.EndsWith(".bin",StringComparison.Ordinal)||!entry.Blob[..8].All(char.IsAsciiDigit))
            throw new InvalidDataException("Unique exported regular text file required.");
        string blob=Path.Combine(workspace,"blobs",entry.Blob);
        ImageWorkspace.Ordinary(blob);
        if((ulong)new FileInfo(blob).Length!=entry.Node.Size)throw new InvalidDataException("Blob size mismatch.");
        var preview=AndroidTextEditor.Preview(blob,kind,properties,fstab,token);
        if(preview.Recipe.SourceSha256!=SuperBuildRecipe.Digest(entry.Sha256)||
            PipelinePaths.Hash(manifestFile,token)!=sha)
            throw new InvalidDataException("Workspace evidence changed.");
        return new(new(1,sha,maxBytes,new[]{new WorkspaceFileEdit(path,preview.Recipe,null,null,null)}),preview);
    }
    public static void SaveRecipe(string path,WorkspaceTextPreview preview)=>ProjectFiles.WriteNew(path,preview.Recipe);
}
