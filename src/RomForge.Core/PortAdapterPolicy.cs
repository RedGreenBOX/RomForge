using System.Text.Json;
namespace RomForge.Core;
public sealed record AdapterRule(string Role,string Partition,bool Prefix);

/// <summary>Declarative allowlist narrowing the built-in role safety policy. No executable recipes.</summary>
public sealed class PortAdapterPolicy
{
    public string Id{get;}
    public IReadOnlyList<AdapterRule> Rules{get;}
    private PortAdapterPolicy(string id,IReadOnlyList<AdapterRule> rules){Id=id;Rules=rules;}
    public bool Allows(string partition,string role)=>Rules.Any(r=>r.Role==role&&
        (r.Prefix?partition.StartsWith(r.Partition,StringComparison.OrdinalIgnoreCase)&&partition.Length>r.Partition.Length:
        partition.Equals(r.Partition,StringComparison.OrdinalIgnoreCase)));
    public static PortAdapterPolicy ReadFile(string filename)
    {
        using var stream=File.OpenRead(filename);
        if(stream.Length>1024*1024)throw new InvalidDataException("Adapter too large.");
        using var doc=JsonDocument.Parse(stream,new JsonDocumentOptions{MaxDepth=8});
        var root=doc.RootElement;Fields(root,"schemaVersion","id","rules");
        if(root.GetProperty("schemaVersion").GetInt32()!=1)throw new InvalidDataException("Unsupported adapter schema.");
        string id=Required(root,"id");
        if(id.Length>80||!id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))throw new InvalidDataException("Invalid adapter ID.");
        var rules=new List<AdapterRule>();var seen=new HashSet<(string,string,bool)>();
        foreach(var item in root.GetProperty("rules").EnumerateArray())
        {
            Fields(item,"role","partition","prefix");
            string role=Required(item,"role"),name=Required(item,"partition");
            bool prefix=item.GetProperty("prefix").GetBoolean();
            if(role is not ("base" or "donor" or "stock")||name.Length>128||
                !name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                (prefix&&(role!="donor"||name!="my_"))||rules.Count>=512||
                !seen.Add((role,name.ToLowerInvariant(),prefix)))
                throw new InvalidDataException("Invalid or duplicate adapter rule.");
            rules.Add(new(role,name,prefix));
        }
        if(rules.Count==0)throw new InvalidDataException("No adapter rules.");
        return new(id,rules.AsReadOnly());
    }
    private static string Required(JsonElement e,string key)
    {
        string? s=e.GetProperty(key).GetString();
        return string.IsNullOrEmpty(s)?throw new InvalidDataException("Missing "+key):s;
    }
    private static void Fields(JsonElement obj,params string[] keys)
    {
        if(obj.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Expected adapter object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in obj.EnumerateObject())
            if(!keys.Contains(p.Name,StringComparer.Ordinal)||!seen.Add(p.Name))throw new InvalidDataException("Unknown or duplicate adapter field.");
        if(seen.Count!=keys.Length)throw new InvalidDataException("Missing adapter fields.");
    }
}
