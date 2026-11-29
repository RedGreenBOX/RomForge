using System.Text.Json;
namespace RomForge.Core;

public sealed record SuperBuildRecipe(uint Slot,long MaxBytes,ulong ReserveBytes,string SourceSha256,IReadOnlyList<SuperReplacement> Replacements)
{
    /// <summary>Versioned data-only recipe. No scripts or absolute replacement paths.</summary>
    public static SuperBuildRecipe ReadFile(string filename)
    {
        string path=Path.GetFullPath(filename);
        using var input=File.OpenRead(path);
        if(input.Length>1024*1024)throw new InvalidDataException("Recipe exceeds size limit.");
        using var doc=JsonDocument.Parse(input,new JsonDocumentOptions{MaxDepth=12});
        var root=doc.RootElement;
        Fields(root,"schemaVersion","slot","maxBytes","reserveBytes","sourceSha256","replacements");
        if(root.GetProperty("schemaVersion").GetInt32()!=1)throw new InvalidDataException("Unsupported recipe schema.");
        var list=new List<SuperReplacement>();
        foreach(var item in root.GetProperty("replacements").EnumerateArray())
        {
            Fields(item,"partition","file","sha256");
            string name=item.GetProperty("partition").GetString()??"";
            string file=item.GetProperty("file").GetString()??"";
            if(file.Length is <1 or >128||!file.EndsWith(".img",StringComparison.OrdinalIgnoreCase)||
                !file.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.')||file.StartsWith('.'))
                throw new InvalidDataException("Replacement must be an IMG basename next to recipe.");
            if(list.Count>=128)throw new InvalidDataException("Too many replacements.");
            list.Add(new(name,Path.Combine(Path.GetDirectoryName(path)!,file),Digest(item.GetProperty("sha256").GetString())));
        }
        if(list.Count==0)throw new InvalidDataException("Recipe has no replacements.");
        long max=root.GetProperty("maxBytes").GetInt64();
        if(max<=0)throw new InvalidDataException("Invalid output size limit.");
        return new(root.GetProperty("slot").GetUInt32(),max,root.GetProperty("reserveBytes").GetUInt64(),
            Digest(root.GetProperty("sourceSha256").GetString()),list.AsReadOnly());
    }
    private static void Fields(JsonElement obj,params string[] fields)
    {
        if(obj.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Expected recipe object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in obj.EnumerateObject())
            if(!fields.Contains(p.Name,StringComparer.Ordinal)||!seen.Add(p.Name))throw new InvalidDataException("Unknown or duplicate recipe property.");
        if(seen.Count!=fields.Length)throw new InvalidDataException("Missing recipe property.");
    }
    internal static string Digest(string? value)
    {
        if(value==null||value.Length!=64||!value.All(Uri.IsHexDigit))throw new InvalidDataException("Expected SHA-256 hex.");
        return value.ToLowerInvariant();
    }
}
