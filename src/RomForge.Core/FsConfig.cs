using System.Globalization;
namespace RomForge.Core;

public sealed record FsEntry(string Path,uint Uid,uint Gid,string Mode,string? Capabilities);
public sealed record FsConfigDiff(IReadOnlyList<string> MissingMetadata,IReadOnlyList<string> RemovedPaths);
public static class FsConfig
{
    // Canonical Android fs_config text subset. Unsupported syntax is rejected, not guessed.
    public static IReadOnlyDictionary<string,FsEntry> Read(TextReader reader)
    {
        var result=new Dictionary<string,FsEntry>(StringComparer.Ordinal);
        string? line;
        while((line=reader.ReadLine())!=null)
        {
            if(string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            var p=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(p.Length is <4 or >5 || !ValidPath(p[0]) ||
                !uint.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out uint uid) ||
                !uint.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out uint gid) ||
                p[3].Length is <3 or >4 || !p[3].All(c=>c>='0'&&c<='7'))
                throw new InvalidDataException("Invalid fs_config row.");
            string? cap=p.Length==5?p[4]:null;
            if(cap!=null && (!cap.StartsWith("capabilities=0x",StringComparison.Ordinal) ||
                !ulong.TryParse(cap.AsSpan(15),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out _)))
                throw new InvalidDataException("Invalid capabilities.");
            if(!result.TryAdd(p[0],new(p[0],uid,gid,p[3],cap))) throw new InvalidDataException("Duplicate fs_config path.");
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string,FsEntry>(result);
    }
    public static FsConfigDiff Compare(IReadOnlyDictionary<string,FsEntry> entries,IEnumerable<string> paths)
    {
        var current=new HashSet<string>(paths,StringComparer.Ordinal);
        if(current.Any(p=>!ValidPath(p))) throw new InvalidDataException("Invalid workspace path.");
        return new(current.Except(entries.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            entries.Keys.Except(current,StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }
    private static bool ValidPath(string p)=>p.Length>0 && !p.StartsWith('/') && !p.Contains('\\') &&
        !p.Any(char.IsWhiteSpace) && !p.Any(char.IsControl) && p.Split('/').All(s=>s.Length>0 && s!="." && s!="..");
}
