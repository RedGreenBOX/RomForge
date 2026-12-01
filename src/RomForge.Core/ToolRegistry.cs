namespace RomForge.Core;

public sealed record RegisteredTool(string Id,ToolSpec Spec);
public sealed record ToolVerification(string Id,string Executable,string ExpectedSha256,string? ObservedSha256,string Status);
public sealed record ToolRegistry(int SchemaVersion,IReadOnlyList<RegisteredTool> Tools)
{
    public static ToolRegistry ReadFile(string path)=>Validate(RecipeJson.Read<ToolRegistry>(path));
    public static ToolRegistry Validate(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if(registry.SchemaVersion!=1||registry.Tools==null||registry.Tools.Count>3)
            throw new InvalidDataException("Invalid tool registry.");
        var ids=new HashSet<string>(StringComparer.Ordinal);var rows=new List<RegisteredTool>();
        foreach(var row in registry.Tools)
        {
            if(row==null||row.Id is not ("mkfs.erofs" or "mke2fs" or "e2fsdroid")||!ids.Add(row.Id)||
                row.Spec==null||!Path.IsPathFullyQualified(row.Spec.Executable))
                throw new InvalidDataException("Invalid or duplicate tool entry.");
            string exe=Path.GetFullPath(row.Spec.Executable);
            if(OperatingSystem.IsWindows()&&!Path.GetExtension(exe).Equals(".exe",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Direct .exe tools required on Windows.");
            rows.Add(new(row.Id,new(exe,SuperBuildRecipe.Digest(row.Spec.Sha256))));
        }
        return new(1,rows.AsReadOnly());
    }
    public void SaveNew(string path)=>ProjectFiles.WriteNew(path,Validate(this));
    public ToolSpec Require(string id)=>Tools.SingleOrDefault(x=>x.Id==id)?.Spec
        ??throw new InvalidDataException("Missing configured tool: "+id);
    public IReadOnlyList<ToolVerification> Verify(CancellationToken token=default)
    {
        var rows=new List<ToolVerification>();
        foreach(var tool in Validate(this).Tools)
        {
            token.ThrowIfCancellationRequested();
            string? actual=null;string status;
            try
            {
                actual=PipelinePaths.Hash(tool.Spec.Executable,token);
                status=actual==tool.Spec.Sha256?"digest-match":"digest-mismatch";
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException)
            {status="unavailable: "+e.Message;}
            rows.Add(new(tool.Id,tool.Spec.Executable,tool.Spec.Sha256,actual,status));
        }
        return rows.AsReadOnly();
    }
}
