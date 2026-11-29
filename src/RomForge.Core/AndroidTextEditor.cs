using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record PropertyChange(string Key,string Expected,string Replacement);
public sealed record FstabChange(string Source,string MountPoint,string ExpectedFileSystem,string ReplacementFileSystem);
public sealed record AndroidTextRecipe(int SchemaVersion,string Kind,string SourceSha256,string ResultSha256,
    IReadOnlyList<PropertyChange>? Properties,IReadOnlyList<FstabChange>? Fstab);
public sealed record TextEditPreview(AndroidTextRecipe Recipe,string Original,string Edited,int Changes);
public sealed record TextEditResult(string Output,string Kind,int Changes,string SourceSha256,string ResultSha256);

/// <summary>Explicit exact-precondition text changes to a separate file. No security flag modifications.</summary>
public static class AndroidTextEditor
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static AndroidTextRecipe ReadRecipe(string filename)=>RecipeJson.Read<AndroidTextRecipe>(filename);
    public static TextEditResult Apply(string source,string output,AndroidTextRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.Kind is not ("build.prop" or "fstab"))
            throw new InvalidDataException("Unsupported text recipe.");
        ImageWorkspace.Ordinary(source);
        using var input=File.OpenRead(source);
        if(input.Length>16*1024*1024)throw new InvalidDataException("Text input too large.");
        byte[] bytes=new byte[(int)input.Length];input.ReadExactly(bytes);
        string sourceHash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        if(sourceHash!=SuperBuildRecipe.Digest(recipe.SourceSha256)||input.ReadByte()!=-1)
            throw new InvalidDataException("Text source hash mismatch.");
        var (edited,changes,after)=Transform(bytes,recipe,token);
        if(after!=SuperBuildRecipe.Digest(recipe.ResultSha256))throw new InvalidDataException("Result SHA-256 mismatch.");
        output=Path.GetFullPath(output);
        if(Path.Exists(output))throw new IOException("Output already exists.");
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            token.ThrowIfCancellationRequested();
            using(var file=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;file.Write(edited);file.Flush(true);}
            token.ThrowIfCancellationRequested();File.Move(stage,output,false);created=false;
            return new(output,recipe.Kind,changes,sourceHash,after);
        }
        finally{if(created)File.Delete(stage);}
    }
    public static TextEditPreview Preview(string source,string kind,IReadOnlyList<PropertyChange>? properties,
        IReadOnlyList<FstabChange>? fstab,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(source);using var file=File.OpenRead(source);
        if(file.Length>16*1024*1024)throw new InvalidDataException("Text input too large.");
        byte[] bytes=new byte[(int)file.Length];file.ReadExactly(bytes);
        if(file.ReadByte()!=-1)throw new InvalidDataException("Text source changed.");
        var recipe=new AndroidTextRecipe(1,kind,Convert.ToHexStringLower(SHA256.HashData(bytes)), "",properties,fstab);
        var (edited,count,sha)=Transform(bytes,recipe,token);
        return new(recipe with{ResultSha256=sha},Utf8.GetString(bytes),Utf8.GetString(edited),count);
    }
    public static void SaveRecipe(string path,TextEditPreview preview)=>ProjectFiles.WriteNew(path,preview.Recipe);
    private static (byte[] Bytes,int Count,string Sha256) Transform(byte[] bytes,AndroidTextRecipe recipe,CancellationToken token)
    {
        if(recipe.SchemaVersion!=1||recipe.Kind is not ("build.prop" or "fstab"))
            throw new InvalidDataException("Unsupported text recipe.");
        string text=Utf8.GetString(bytes);
        if(text.StartsWith('\ufeff')||text.Contains('\0'))throw new InvalidDataException("BOM or NUL unsupported.");
        // Split with newline characters retained; unchanged lines remain byte-for-byte.
        var lines=new List<string>();int start=0;
        for(int i=0;i<text.Length;i++)if(text[i]=='\n'){lines.Add(text[start..(i+1)]);start=i+1;}
        if(start<text.Length)lines.Add(text[start..]);
        if(lines.Count>100000)throw new InvalidDataException("Too many text lines.");
        int changes=0;
        if(recipe.Kind=="build.prop")
        {
            if(recipe.Properties==null||recipe.Properties.Count is <1 or >1000||recipe.Fstab is {Count:>0})
                throw new InvalidDataException("Invalid property recipe.");
            var parsed=BuildPropertyReader.Read(new StringReader(text));
            if(parsed.Conflicts.Count!=0||parsed.UnresolvedDirectives.Count!=0)throw new InvalidDataException("Ambiguous property input.");
            var keys=new HashSet<string>(StringComparer.Ordinal);
            foreach(var change in recipe.Properties)
            {
                token.ThrowIfCancellationRequested();
                // Device-description properties only; do not rewrite verified boot, debugging,
                // fingerprints, security patch claims or runtime security configuration.
                if(change.Key is not ("ro.product.model" or "ro.product.brand" or "ro.product.manufacturer" or
                    "ro.product.name" or "ro.product.device")||!keys.Add(change.Key)||change.Expected==null||
                    change.Replacement==null||change.Replacement.Length>256||change.Replacement.Any(char.IsControl)||
                    change.Replacement.Trim()!=change.Replacement)
                    throw new InvalidDataException("Unsupported property edit.");
                if(parsed.Get(change.Key)!=change.Expected)throw new InvalidDataException("Property precondition mismatch: "+change.Key);
                var matches=Enumerable.Range(0,lines.Count).Where(i=>
                {
                    string l=lines[i].Trim();int eq=l.IndexOf('=');
                    return eq>0&&!l.StartsWith('#')&&l[..eq].Trim()==change.Key;
                }).ToArray();
                if(matches.Length!=1)throw new InvalidDataException("Property must occur exactly once.");
                int j=matches[0];string eol=Ending(lines[j]);
                lines[j]=change.Key+"="+change.Replacement+eol;changes++;
            }
            var result=BuildPropertyReader.Read(new StringReader(string.Concat(lines)));
            if(result.Conflicts.Count!=0||result.UnresolvedDirectives.Count!=0)throw new InvalidDataException("Invalid edited properties.");
        }
        else
        {
            if(recipe.Fstab==null||recipe.Fstab.Count is <1 or >1000||recipe.Properties is {Count:>0})
                throw new InvalidDataException("Invalid fstab recipe.");
            var parsed=FstabReader.Read(new StringReader(text));
            var used=new HashSet<int>();
            foreach(var change in recipe.Fstab)
            {
                token.ThrowIfCancellationRequested();
                if(change.ExpectedFileSystem is not ("erofs" or "ext4")||change.ReplacementFileSystem is not ("erofs" or "ext4")||
                    change.ExpectedFileSystem==change.ReplacementFileSystem)
                    throw new InvalidDataException("Only explicit EXT4/EROFS type edits supported.");
                var match=parsed.Where(x=>x.Source==change.Source&&x.MountPoint==change.MountPoint&&x.FileSystem==change.ExpectedFileSystem).ToArray();
                if(match.Length!=1||!used.Add(match[0].Line))throw new InvalidDataException("Ambiguous or missing fstab precondition.");
                var row=match[0];
                // Preserve every flag, including AVB and encryption. Require read-only OS mounts.
                if(!row.MountFlags.Contains("ro",StringComparer.Ordinal)||row.MountFlags.Contains("rw",StringComparer.Ordinal)||
                    row.MountPoint is not ("/system" or "/vendor" or "/product" or "/system_ext" or "/odm"))
                    throw new InvalidDataException("Only read-only OS mount rows are eligible.");
                int i=row.Line-1;
                var tokens=System.Text.RegularExpressions.Regex.Matches(lines[i],@"\S+");
                var fs=tokens[2];
                lines[i]=lines[i][..fs.Index]+change.ReplacementFileSystem+lines[i][(fs.Index+fs.Length)..];
                changes++;
            }
            _=FstabReader.Read(new StringReader(string.Concat(lines)));
        }
        byte[] edited=Utf8.GetBytes(string.Concat(lines));
        string after=Convert.ToHexStringLower(SHA256.HashData(edited));
        return (edited,changes,after);
    }
    private static string Ending(string line)=>line.EndsWith("\r\n",StringComparison.Ordinal)?"\r\n":line.EndsWith('\n')?"\n":"";
}
