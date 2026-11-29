using System.Collections.ObjectModel;
namespace RomForge.Core;
public sealed record KernelConfig(IReadOnlyDictionary<string,string> Values,IReadOnlyList<string> Conflicts)
{
    public string State(string key)=>Conflicts.Contains(key,StringComparer.Ordinal)?"unknown":
        Values.TryGetValue(key,out var value)?value switch {"y"=>"built-in","m"=>"module","n"=>"disabled",_=>"other"}:"unknown";
    public IReadOnlyDictionary<string,string> FileSystemSupport=>new Dictionary<string,string>
    {
        ["EXT4"]=State("CONFIG_EXT4_FS"),["EROFS"]=State("CONFIG_EROFS_FS"),["F2FS"]=State("CONFIG_F2FS_FS"),
        ["EROFS compression"]=State("CONFIG_EROFS_FS_ZIP"),["EROFS LZMA"]=State("CONFIG_EROFS_FS_ZIP_LZMA"),
        ["EROFS DEFLATE"]=State("CONFIG_EROFS_FS_ZIP_DEFLATE"),["EROFS ZSTD"]=State("CONFIG_EROFS_FS_ZIP_ZSTD")
    };
}
public static class KernelConfigReader
{
    public static KernelConfig Read(TextReader reader)
    {
        var values=new Dictionary<string,string>(StringComparer.Ordinal);var conflicts=new HashSet<string>(StringComparer.Ordinal);
        string? raw;int line=0;long chars=0;
        while((raw=reader.ReadLine())!=null)
        {
            if(++line>200000||raw.Length>32768||(chars+=raw.Length)>16*1024*1024)
                throw new InvalidDataException("Kernel configuration limit exceeded.");
            string s=raw.Trim();if(s.Length==0)continue;
            string key,value;
            if(s.StartsWith("# CONFIG_",StringComparison.Ordinal)&&s.EndsWith(" is not set",StringComparison.Ordinal))
            {key=s[2..^11];value="n";}
            else if(s.StartsWith('#'))continue;
            else
            {
                int eq=s.IndexOf('=');if(eq<=0)throw new InvalidDataException($"Invalid kernel config line {line}.");
                key=s[..eq];value=s[(eq+1)..];
            }
            if(!key.StartsWith("CONFIG_",StringComparison.Ordinal)||key.Length<=7||
                !key.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||value.Length==0||value.Any(char.IsControl))
                throw new InvalidDataException($"Invalid kernel config line {line}.");
            if(!values.TryAdd(key,value)&&values[key]!=value)conflicts.Add(key);
        }
        return new(new ReadOnlyDictionary<string,string>(values),conflicts.Order(StringComparer.Ordinal).ToArray());
    }
}
