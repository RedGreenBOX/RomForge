using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
namespace RomForge.Core;

public sealed record MetadataAssessment(bool Representable,IReadOnlyList<string> Configs,IReadOnlyList<string> Contexts,IReadOnlyList<MetadataExportIssue> Issues);
public sealed record MetadataExportIssue(string Path,string Code);
public sealed record AndroidMetadataExportResult(string Directory,int Entries,int FsConfigRows,int ContextRows,
    bool Representable,bool RoundtripVerified,IReadOnlyList<MetadataExportIssue> Issues);

/// <summary>Translate only representable Android metadata. Unknown values never become defaults.</summary>
public static class AndroidMetadataExporter
{
    public static ulong DecodeCapabilities(ReadOnlySpan<byte> value)
    {
        // Android canned fs_config can express a permitted/effective mask, not
        // inheritable sets or namespace root IDs. Accept exact revision 2 only.
        if(value.Length!=20||BinaryPrimitives.ReadUInt32LittleEndian(value)!=0x02000001||
            BinaryPrimitives.ReadUInt32LittleEndian(value[8..])!=0||
            BinaryPrimitives.ReadUInt32LittleEndian(value[16..])!=0)
            throw new NotSupportedException("Capability encoding cannot be preserved by canned fs_config.");
        ulong mask=BinaryPrimitives.ReadUInt32LittleEndian(value[4..])|
            ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(value[12..])<<32);
        if(mask==0||mask>long.MaxValue)throw new NotSupportedException("Explicit empty or unsupported capability mask.");
        return mask;
    }

    public static AndroidMetadataExportResult Export(WorkspaceManifest manifest,string mountPoint,string output,CancellationToken token=default)
    {
        var assessment=Evaluate(manifest,mountPoint,token);
        var configs=assessment.Configs;var contexts=assessment.Contexts;var issues=assessment.Issues;
        bool representable=assessment.Representable;
        output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if(Path.Exists(output))throw new IOException("Output already exists.");
        string parent=Directory.GetParent(output)?.FullName??throw new IOException("Missing output parent.");
        if(!Directory.Exists(parent))throw new DirectoryNotFoundException(parent);
        string stage=Path.Combine(parent,".romforge-meta-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string suffix=representable?"":".preview";
            File.WriteAllLines(Path.Combine(stage,"fs_config"+suffix),configs,new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(stage,"file_contexts"+suffix),contexts,new UTF8Encoding(false));
            var result=new AndroidMetadataExportResult(output,manifest.Entries.Count,configs.Count,contexts.Count,representable,false,issues);
            using(var report=File.Create(Path.Combine(stage,"metadata-report.json")))
                JsonSerializer.Serialize(report,result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
    public static MetadataAssessment Assess(WorkspaceManifest manifest,string mountPoint,CancellationToken token=default)
        =>Evaluate(manifest,mountPoint,token);
    private static MetadataAssessment Evaluate(WorkspaceManifest manifest,string mountPoint,CancellationToken token)
    {
        if(manifest.Format is not ("EROFS" or "EXT")||manifest.SchemaVersion!=1||manifest.Entries.Count is <1 or >100000)
            throw new InvalidDataException("Unsupported workspace.");
        if(mountPoint.Length is <2 or >65||mountPoint[0]!='/'||
            !mountPoint[1..].All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'))
            throw new ArgumentException("Specify a single non-root mount point such as /system.");
        var issues=new List<MetadataExportIssue>();
        var configs=new List<string>();var contexts=new List<string>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        void Issue(string path,string code)=>issues.Add(new(path,code));
        if(!manifest.TraversalComplete)Issue("/","incomplete-traversal");
        foreach(var e in manifest.Entries.OrderBy(x=>x.Path,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if(!seen.Add(e.Path))throw new InvalidDataException("Duplicate workspace path.");
            if(!ValidPath(e.Path)){Issue(e.Path,"unrepresentable-path");continue;}
            string full=e.Path=="/"?mountPoint:mountPoint+e.Path;
            if(e.Node.Type is not (0x4000 or 0x8000 or 0xa000)){Issue(e.Path,"special-node");continue;}
            if(e.Node.Type==0x4000?e.ContentStatus!="directory":e.Node.Type==0x8000?e.ContentStatus!="exported":e.ContentStatus!="link-recorded")
                Issue(e.Path,"missing-content");
            if(e.XattrStatus!="read"||e.Xattrs==null){Issue(e.Path,"unknown-xattrs");continue;}
            ulong caps=0;bool capKnown=true;string? context=null;
            var attrs=new HashSet<(byte,string)>();
            foreach(var x in e.Xattrs)
            {
                byte[] name=Convert.FromHexString(x.NameHex);byte[] data=Convert.FromBase64String(x.ValueBase64);
                string key=Convert.ToHexStringLower(name);
                if(!attrs.Add((x.NamespaceIndex,key)))throw new InvalidDataException("Duplicate xattr.");
                if(x.NamespaceIndex==6&&name.AsSpan().SequenceEqual("capability"u8))
                {
                    try
                    {
                        if(e.Node.Type!=0x8000)throw new NotSupportedException();
                        caps=DecodeCapabilities(data);
                    }
                    catch(NotSupportedException){capKnown=false;Issue(e.Path,"unrepresentable-capability");}
                }
                else if(x.NamespaceIndex==6&&name.AsSpan().SequenceEqual("selinux"u8))
                {
                    try
                    {
                        // On-disk security.selinux is normally NUL-terminated.
                        if(data.Length==0||data[^1]!=0)throw new InvalidDataException();
                        string label=new UTF8Encoding(false,true).GetString(data,0,data.Length-1);
                        if(!ValidContext(label))throw new InvalidDataException();
                        context=label;
                    }
                    catch(Exception err) when(err is InvalidDataException or DecoderFallbackException)
                    {Issue(e.Path,"unrepresentable-selinux-context");}
                }
                else Issue(e.Path,"unrepresented-xattr:"+x.NamespaceIndex+":"+key);
            }
            if(capKnown)
                configs.Add(string.Create(CultureInfo.InvariantCulture,$"{full[1..]} {e.Node.Uid} {e.Node.Gid} {Convert.ToString(e.Node.Mode&0xfff,8).PadLeft(4,'0')} capabilities=0x{caps:x}"));
            if(context==null)Issue(e.Path,"missing-selinux-context");
            else
            {
                // ValidPath permits only a small ASCII alphabet. Dot is the only
                // regex metacharacter that survives that allowlist.
                string literal=full.Replace(".",@"\.",StringComparison.Ordinal);
                string type=e.Node.Type switch{0x4000=>"-d",0xa000=>"-l",_=>"--"};
                contexts.Add(literal+" "+type+" "+context);
            }
        }
        if(!seen.Contains("/"))Issue("/","missing-root");
        bool representable=issues.Count==0&&configs.Count==manifest.Entries.Count&&contexts.Count==manifest.Entries.Count;
        return new(representable,configs.AsReadOnly(),contexts.AsReadOnly(),issues.AsReadOnly());
    }
    private static bool ValidPath(string path)=>path=="/"||
        path.StartsWith('/')&&path.Length<=4096&&path[1..].Split('/').All(p=>
            p.Length is >0 and <=255&&p is not ("." or "..")&&p.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.'));
    private static bool ValidContext(string s)=>s.Length is >0 and <=4096&&s.Split(':').Length>=4&&
        s.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or ':' or '.' or ',');
}
