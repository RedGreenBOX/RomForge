namespace RomForge.Core;

public sealed record FstabEntry(int Line,string Source,string MountPoint,string FileSystem,
    IReadOnlyList<string> MountFlags,IReadOnlyList<string> ManagerFlags)
{
    public bool Logical=>ManagerFlags.Contains("logical",StringComparer.Ordinal);
    public bool SlotSelect=>ManagerFlags.Contains("slotselect",StringComparer.Ordinal);
    public bool FirstStage=>ManagerFlags.Contains("first_stage_mount",StringComparer.Ordinal);
    public bool Verified=>ManagerFlags.Any(x=>x=="avb"||x.StartsWith("avb=",StringComparison.Ordinal)||x=="verify");
}
public sealed record FstabDiagnostic(string MountPoint,string Expected,string Actual,string Severity);

/// <summary>Read-only Android fs_mgr five-column text parser. No mount or security changes.</summary>
public static class FstabReader
{
    public static IReadOnlyList<FstabEntry> Read(TextReader reader)
    {
        var entries=new List<FstabEntry>();int lineNumber=0;
        string? raw;
        while((raw=reader.ReadLine())!=null)
        {
            if(++lineNumber>100000||raw.Length>32768)throw new InvalidDataException("Fstab limit exceeded.");
            string line=raw.Trim();
            if(line.Length==0||line.StartsWith('#'))continue;
            var fields=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            int comment=Array.FindIndex(fields,x=>x.StartsWith('#'));
            if(comment>=0)fields=fields[..comment];
            if(fields.Length!=5||fields.Any(x=>x.Any(char.IsControl)))
                throw new InvalidDataException($"Fstab line {lineNumber}: expected five fields.");
            string[] Flags(string value)
            {
                var flags=value.Split(',');
                if(flags.Any(string.IsNullOrEmpty))throw new InvalidDataException($"Fstab line {lineNumber}: empty flag.");
                return flags;
            }
            entries.Add(new(lineNumber,fields[0],fields[1],fields[2],
                Array.AsReadOnly(Flags(fields[3])),Array.AsReadOnly(Flags(fields[4]))));
        }
        return entries.AsReadOnly();
    }
    // Caller explicitly associates a known image with a mount point. Alternative fstab rows
    // are valid: accept a matching candidate; never infer device/slot mapping from a path.
    public static IReadOnlyList<FstabDiagnostic> Compare(IReadOnlyList<FstabEntry> entries,
        IReadOnlyDictionary<string,FileSystemInfo> images)
    {
        var results=new List<FstabDiagnostic>();
        foreach(var pair in images.OrderBy(x=>x.Key,StringComparer.Ordinal))
        {
            var rows=entries.Where(x=>x.MountPoint==pair.Key).ToArray();
            string actual=pair.Value.Format;
            if(rows.Length==0){results.Add(new(pair.Key,"unknown",actual,"unmapped"));continue;}
            bool Match(string expected)=>actual=="EROFS"?expected=="erofs":
                actual=="EXT"?(expected is "ext2" or "ext3" or "ext4"):false;
            if(!rows.Any(x=>Match(x.FileSystem)))
                results.Add(new(pair.Key,string.Join("|",rows.Select(x=>x.FileSystem).Distinct(StringComparer.Ordinal)),actual,"mismatch"));
        }
        return results.AsReadOnly();
    }
}
