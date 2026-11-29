using System.Text;
namespace RomForge.Core;
public sealed record InitService(string Name,string Executable,int Line,bool Override,bool Disabled,
    IReadOnlyList<string> Classes,IReadOnlyList<string> Interfaces);
public sealed record InitReference(int Line,string Command,string Target,string? Service);
public sealed record InitDocument(IReadOnlyList<InitService> Services,IReadOnlyList<InitReference> References);
public sealed record InitScript(string Partition,string Path,InitDocument Document);
public sealed record InitFinding(string Partition,string Path,int Line,string Code,string Detail);
public sealed record InitReview(int Scripts,int Services,int OplusCandidates,IReadOnlyList<InitFinding> Findings,bool RuntimeVerified);

/// <summary>Read-only subset of Android init language; never execute imported commands.</summary>
public static class InitRcReader
{
    private sealed class Service(string name,string exe,int line)
    {
        internal string Name=name,Executable=exe;
        internal int Line=line;
        internal bool Override,Disabled;
        internal List<string> Classes=new(),Interfaces=new();
        internal InitService Freeze()=>new(Name,Executable,Line,Override,Disabled,Classes.ToArray(),Interfaces.ToArray());
    }
    public static InitDocument Read(TextReader reader,CancellationToken token=default)
    {
        var services=new List<Service>();var references=new List<InitReference>();
        Service? current=null;bool action=false;
        int line=0,start=0;long total=0;var pending=new StringBuilder();
        string? raw;
        while((raw=reader.ReadLine())!=null)
        {
            token.ThrowIfCancellationRequested();
            if(++line>100000||raw.Length>32768||(total+=raw.Length)>8*1024*1024)
                throw new InvalidDataException("Init script exceeds limit.");
            if(pending.Length==0)start=line;
            if(raw.EndsWith('\\')){pending.Append(raw[..^1]);if(pending.Length>65536)throw new InvalidDataException("Init continuation too long.");continue;}
            pending.Append(raw);string[] words=Tokens(pending.ToString());pending.Clear();
            if(words.Length==0)continue;
            string cmd=words[0];
            if(cmd=="service")
            {
                if(words.Length<3||services.Count>=10000)throw new InvalidDataException("Invalid service declaration.");
                current=new(words[1],words[2],start);services.Add(current);action=false;continue;
            }
            if(cmd=="on"){current=null;action=true;continue;}
            if(cmd=="import")
            {
                if(words.Length!=2)throw new InvalidDataException("Invalid init import.");
                references.Add(new(start,cmd,words[1],null));current=null;action=false;continue;
            }
            if(current!=null)
            {
                switch(cmd)
                {
                    case "override": current.Override=true;break;
                    case "disabled": current.Disabled=true;break;
                    case "class": current.Classes.AddRange(words.Skip(1));break;
                    case "interface": current.Interfaces.Add(string.Join(" ",words.Skip(1)));break;
                    case "onrestart":
                        if(words.Length>=3&&IsReference(words[1]))references.Add(new(start,words[1],words[2],current.Name));
                        break;
                }
            }
            else if(action&&IsReference(cmd)&&words.Length>=2)references.Add(new(start,cmd,words[1],null));
            if(references.Count>50000)throw new InvalidDataException("Init reference limit exceeded.");
        }
        if(pending.Length!=0)throw new InvalidDataException("Unterminated init continuation.");
        return new(services.Select(x=>x.Freeze()).ToArray(),references.AsReadOnly());
    }
    private static bool IsReference(string s)=>s is "start" or "restart" or "stop" or "exec_start" or "enable" or
        "interface_start" or "interface_restart" or "interface_stop" or "class_start" or "class_stop" or "class_restart";
    private static string[] Tokens(string line)
    {
        var result=new List<string>();var item=new StringBuilder();bool quote=false,active=false;
        for(int i=0;i<line.Length;i++)
        {
            char c=line[i];
            if(c=='#'&&!quote&&!active)break;
            if(c=='"'){quote=!quote;active=true;continue;}
            if(c=='\\')
            {
                if(++i>=line.Length)throw new InvalidDataException("Trailing init escape.");
                c=line[i];item.Append(c switch{'n'=>'\n','r'=>'\r','t'=>'\t',_=>c});active=true;continue;
            }
            if(char.IsWhiteSpace(c)&&!quote)
            {if(active){result.Add(item.ToString());item.Clear();active=false;}continue;}
            item.Append(c);active=true;
        }
        if(quote)throw new InvalidDataException("Unterminated init quote.");
        if(active)result.Add(item.ToString());
        return result.ToArray();
    }
    public static InitReview Review(IReadOnlyList<InitScript> scripts,IReadOnlyDictionary<string,ushort> nodes,CancellationToken token=default)
    {
        var findings=new List<InitFinding>();
        var all=scripts.SelectMany(d=>d.Document.Services.Select(s=>(Script:d,Service:s))).ToArray();
        if(all.Length>50000||scripts.Sum(s=>(long)s.Document.References.Count)>250000)throw new InvalidDataException("Init review budget exceeded.");
        var services=all.ToLookup(x=>x.Service.Name,StringComparer.Ordinal);
        var interfaces=all.SelectMany(x=>x.Service.Interfaces.Select(i=>i.StartsWith("aidl ",StringComparison.Ordinal)?"aidl/"+i[5..]:i.Replace(' ','/'))).ToHashSet(StringComparer.Ordinal);
        var classes=all.SelectMany(x=>x.Service.Classes.Count==0?new[]{"default"}:x.Service.Classes).ToHashSet(StringComparer.Ordinal);
        void Note(InitScript d,int line,string code,string detail)
        {
            if(findings.Count>=50000)throw new InvalidDataException("Init findings limit exceeded.");
            findings.Add(new(d.Partition,d.Path,line,code,detail));
        }
        bool Literal(string path)=>path.StartsWith('/')&&!path.Contains('$')&&!path.Contains('\\')&&!path.Split('/').Any(p=>p is "." or "..");
        bool Oplus(string s)=>s.Contains("oplus",StringComparison.OrdinalIgnoreCase)||s.Contains("oppo",StringComparison.OrdinalIgnoreCase)||
            s.Contains("oneplus",StringComparison.OrdinalIgnoreCase)||s.Contains("coloros",StringComparison.OrdinalIgnoreCase);
        foreach(var (doc,s) in all)
        {
            token.ThrowIfCancellationRequested();
            if(services[s.Name].Count()>1)Note(doc,s.Line,"duplicate-service","Multiple declarations: "+s.Name+"; override and load order require review.");
            if(!Literal(s.Executable))Note(doc,s.Line,"executable-dynamic",s.Executable);
            else if(!nodes.TryGetValue(s.Executable,out ushort mode))Note(doc,s.Line,"executable-not-observed",s.Executable);
            else if((mode&0xf000)==0xa000)Note(doc,s.Line,"executable-symlink",s.Executable);
            else if((mode&0xf000)!=0x8000||(mode&0x49)==0)Note(doc,s.Line,"executable-mode-review",s.Executable);
            if(Oplus(s.Name)||Oplus(s.Executable))Note(doc,s.Line,"oplus-service-candidate",s.Name+"; no automatic disabling or replacement.");
        }
        foreach(var doc in scripts)
        foreach(var reference in doc.Document.References)
        {
            token.ThrowIfCancellationRequested();string target=reference.Target;
            if(target.Contains('$')){Note(doc,reference.Line,"dynamic-reference",reference.Command+" "+target);continue;}
            bool observed=reference.Command switch
            {
                "import"=>Literal(target)&&nodes.ContainsKey(target),
                "interface_start" or "interface_restart" or "interface_stop"=>interfaces.Contains(target),
                "class_start" or "class_stop" or "class_restart"=>classes.Contains(target),
                _=>services.Contains(target)
            };
            if(!observed)Note(doc,reference.Line,"reference-not-observed",reference.Command+" "+target);
        }
        return new(scripts.Count,all.Length,all.Count(x=>Oplus(x.Service.Name)||Oplus(x.Service.Executable)),findings.AsReadOnly(),false);
    }
}
