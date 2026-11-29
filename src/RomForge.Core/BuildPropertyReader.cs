using System.Collections.ObjectModel;
namespace RomForge.Core;

public sealed record PropertyConflict(string Key,string First,string Other,int Line);
public sealed record BuildProperties(IReadOnlyDictionary<string,string> Values,IReadOnlyList<PropertyConflict> Conflicts,
    IReadOnlyList<string> UnresolvedDirectives)
{
    // Conflicting keys have no authoritative value.
    public string? Get(string key)=>Conflicts.Any(x=>x.Key==key)?null:Values.GetValueOrDefault(key);
}
public static class BuildPropertyReader
{
    public static BuildProperties Read(TextReader reader)
    {
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        var conflicts=new List<PropertyConflict>();var directives=new List<string>();
        string? raw;int line=0;long chars=0;
        while((raw=reader.ReadLine())!=null)
        {
            if(++line>100000||raw.Length>32768||(chars+=raw.Length)>16*1024*1024)
                throw new InvalidDataException("Property input limit exceeded.");
            string s=raw.Trim();if(s.Length==0||s.StartsWith('#'))continue;
            if(s.StartsWith("import ",StringComparison.Ordinal)||s.StartsWith("import\t",StringComparison.Ordinal))
            {directives.Add(s);continue;}
            int equal=s.IndexOf('=');
            if(equal<=0)throw new InvalidDataException($"Invalid property on line {line}.");
            string key=s[..equal].Trim(),value=s[(equal+1)..].Trim();
            if(key.Length==0||key.Length>256||!key.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '_' or '-')||
                value.Any(char.IsControl))throw new InvalidDataException($"Invalid property on line {line}.");
            if(!values.TryAdd(key,value)&&values[key]!=value)conflicts.Add(new(key,values[key],value,line));
        }
        return new(new ReadOnlyDictionary<string,string>(values),conflicts.AsReadOnly(),directives.AsReadOnly());
    }
}
