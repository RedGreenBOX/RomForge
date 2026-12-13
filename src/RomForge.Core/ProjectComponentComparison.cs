using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record ComponentDifference(string Path,string Kind,string Status,string? BaseSha256,
    string? DonorSha256,IReadOnlyList<string> Observations);
public sealed record ComponentPartitionComparison(string Partition,string Status,string? BaseSha256,string? DonorSha256,
    int Paths,int Equal,int Different,int Unknown,IReadOnlyList<ComponentDifference> Differences);
public sealed record ProjectComponentReport(string Status,long EvidenceBytes,int PairedPartitions,
    IReadOnlyList<ComponentPartitionComparison> Partitions,bool CompatibilityVerified,bool FlashEnabled);

/// <summary>Compare explicit same-partition source images offline. Differences are evidence, not replacement instructions.</summary>
public static class ProjectComponentComparison
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] Names=["system","system_ext","product","vendor","odm","system_dlkm","vendor_dlkm","odm_dlkm"];
    private static string? Kind(string path)
    {
        string name=path.Split('/').Last();
        if(name=="build.prop")return "properties";
        if(path.Contains("/etc/vintf/",StringComparison.Ordinal)&&name.EndsWith(".xml",StringComparison.Ordinal))return "vintf";
        if(name.EndsWith(".rc",StringComparison.Ordinal)&&(path.Contains("/etc/init/",StringComparison.Ordinal)||path=="/init.rc"))return "init";
        if(name.EndsWith(".so",StringComparison.Ordinal))return "elf";
        return null;
    }
    private static bool Supported(PortImage image)=>image.Kind is ImageKind.Ext4 or ImageKind.Erofs or ImageKind.Sparse;

    public static ProjectComponentReport Analyze(ProjectAnalysis snapshot,long maxEvidenceBytes,
        CancellationToken token=default,Action<int,int,string>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        if(maxEvidenceBytes<=0||maxEvidenceBytes>snapshot.Project.MaxBytes||snapshot.Analysis.FlashEnabled)
            throw new InvalidDataException("Invalid component evidence budget.");
        var b=snapshot.Analysis.Sources.Single(s=>s.Role=="base");
        var d=snapshot.Analysis.Sources.Single(s=>s.Role=="donor");
        if(Path.GetFullPath(b.Directory)!=snapshot.Project.BaseDirectory||Path.GetFullPath(d.Directory)!=snapshot.Project.DonorDirectory)
            throw new InvalidDataException("Source directory mapping changed.");
        var rows=new List<ComponentPartitionComparison>();long used=0;int pairs=0,reported=0;
        var names=Names.Where(n=>b.Images.Any(i=>i.Name==n)||d.Images.Any(i=>i.Name==n)).ToArray();
        foreach(string name in names)
        {
            token.ThrowIfCancellationRequested();
            progress?.Invoke(rows.Count,names.Length,name);
            var bi=b.Images.SingleOrDefault(i=>i.Name==name);
            var di=d.Images.SingleOrDefault(i=>i.Name==name);
            if(bi==null||di==null||!Supported(bi)||!Supported(di))
            {
                rows.Add(new(name,bi==null?"base-not-observed":di==null?"donor-not-observed":"unsupported-image",
                    bi?.Sha256,di?.Sha256,0,0,0,0,[]));continue;
            }
            string PathFor(PortSource source,PortImage image)
            {
                string p=Directory.EnumerateFiles(source.Directory).Single(f=>
                    Path.GetExtension(f).Equals(".img",StringComparison.OrdinalIgnoreCase)&&Path.GetFileNameWithoutExtension(f)==image.Name);
                ImageWorkspace.Ordinary(p);return p;
            }
            using var br=new FileStream(PathFor(b,bi),FileMode.Open,FileAccess.Read,FileShare.Read);
            using var dr=new FileStream(PathFor(d,di),FileMode.Open,FileAccess.Read,FileShare.Read);
            void Pin(Stream stream,PortImage image)
            {
                stream.Position=0;
                if(stream.Length!=image.Bytes||PipelinePaths.HashStream(stream,token)!=SuperBuildRecipe.Digest(image.Sha256))
                    throw new InvalidDataException("Source image changed: "+image.Name);
                stream.Position=0;
            }
            Pin(br,bi);Pin(dr,di);
            using var bv=bi.Kind==ImageKind.Sparse?SparseImageStream.Open(br,snapshot.Project.MaxBytes,token,leaveOpen:true):null;
            using var dv=di.Kind==ImageKind.Sparse?SparseImageStream.Open(dr,snapshot.Project.MaxBytes,token,leaveOpen:true):null;
            var differences=new List<ComponentDifference>();
            int equal=0,different=0,unknown=0,paths=0;
            try
            {
                var bf=new VirtualImageReader(bv??(Stream)br);
                var df=new VirtualImageReader(dv??(Stream)dr);
                var bm=bf.Inventory(0,token);var dm=df.Inventory(0,token);
                var left=bm.Entries.Where(e=>Kind(e.Path)!=null).ToDictionary(e=>e.Path,StringComparer.Ordinal);
                var right=dm.Entries.Where(e=>Kind(e.Path)!=null).ToDictionary(e=>e.Path,StringComparer.Ordinal);
                foreach(string path in left.Keys.Union(right.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();paths++;
                    var x=left.GetValueOrDefault(path);var y=right.GetValueOrDefault(path);
                    string kind=Kind(path)!;string status;string? xh=null,yh=null;
                    var notes=new List<string>();
                    if(x==null||y==null)
                        status=bm.TraversalComplete&&dm.TraversalComplete?"presence-difference":"presence-unknown";
                    else if(x.Node.Type!=0x8000||y.Node.Type!=0x8000)
                        status="non-regular-unknown";
                    else if(x.Node.Size>16*1024*1024||y.Node.Size>16*1024*1024||
                        x.Node.Size+y.Node.Size>(ulong)(maxEvidenceBytes-used))
                        status="budget-unknown";
                    else
                    {
                        byte[] Read(VirtualImageReader fs,ImageTreeEntry entry)
                        {
                            using var output=new MemoryStream((int)entry.Node.Size);
                            used=checked(used+(long)entry.Node.Size);
                            fs.CopyFile(entry.Node,output,(long)entry.Node.Size,token);
                            if((ulong)output.Length!=entry.Node.Size)throw new InvalidDataException("Component size changed.");
                            return output.ToArray();
                        }
                        try
                        {
                            byte[] xb=Read(bf,x),yb=Read(df,y);
                            xh=Convert.ToHexStringLower(SHA256.HashData(xb));yh=Convert.ToHexStringLower(SHA256.HashData(yb));
                            status=xh==yh?"observed-equal":"content-difference";
                            if(status=="content-difference")
                            {
                                try
                                {
                                    if(kind=="elf")
                                    {
                                        var a=ElfInspector.Read(new MemoryStream(xb,false));var z=ElfInspector.Read(new MemoryStream(yb,false));
                                        if(a.Bits!=z.Bits||a.Machine!=z.Machine)notes.Add("ELF class or machine differs.");
                                        if(a.Soname!=z.Soname)notes.Add("SONAME differs.");
                                        if(!a.Needed.ToHashSet(StringComparer.Ordinal).SetEquals(z.Needed))notes.Add("DT_NEEDED sets differ.");
                                        notes.Add("Linker namespaces, symbol versions and runtime ABI remain unverified.");
                                    }
                                    else if(kind=="vintf")
                                    {
                                        var a=VintfInventory.Read(new MemoryStream(xb,false));var z=VintfInventory.Read(new MemoryStream(yb,false));
                                        if(a.Kind!=z.Kind||a.Type!=z.Type||a.TargetLevel!=z.TargetLevel)notes.Add("VINTF document role or target level differs.");
                                        string[] Keys(VintfDocument v)=>v.Hals.Select(h=>h.Format+":"+h.Name+":"+string.Join(",",h.Versions.Order(StringComparer.Ordinal))+":"+string.Join(",",h.Instances.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal).ToArray();
                                        if(!Keys(a).SequenceEqual(Keys(z)))notes.Add("HAL names, versions or instances differ; full VINTF validation required.");
                                    }
                                    else if(kind=="init")
                                    {
                                        var a=InitRcReader.Read(new StringReader(Utf8.GetString(xb)),token);
                                        var z=InitRcReader.Read(new StringReader(Utf8.GetString(yb)),token);
                                        string[] Keys(InitDocument doc)=>doc.Services.Select(s=>s.Name+":"+s.Executable+":"+string.Join(",",s.Classes.Order(StringComparer.Ordinal))+":"+string.Join(",",s.Interfaces.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal).ToArray();
                                        if(!Keys(a).SequenceEqual(Keys(z)))notes.Add("Service declarations differ; review matching executables and interfaces.");
                                        notes.Add("Init ordering and runtime behavior are not inferred.");
                                    }
                                }
                                catch(Exception e) when(e is InvalidDataException or NotSupportedException or EndOfStreamException or DecoderFallbackException or System.Xml.XmlException)
                                {notes.Add("Structured component metadata unavailable.");}
                            }
                        }
                        catch(NotSupportedException){status="content-unknown";}
                    }
                    if(status=="observed-equal"){equal++;continue;}
                    if(status.EndsWith("-difference",StringComparison.Ordinal))different++;else unknown++;
                    if(++reported>20000)throw new InvalidDataException("Component comparison report limit exceeded.");
                    differences.Add(new(path,kind,status,xh,yh,notes.AsReadOnly()));
                }
                pairs++;
                rows.Add(new(name,bm.TraversalComplete&&dm.TraversalComplete&&unknown==0?"observed":"partial",
                    bi.Sha256,di.Sha256,paths,equal,different,unknown,differences.AsReadOnly()));
            }
            catch(NotSupportedException)
            {rows.Add(new(name,"filesystem-unavailable",bi.Sha256,di.Sha256,0,0,0,0,[]));}
            Pin(br,bi);Pin(dr,di);
        }
        token.ThrowIfCancellationRequested();
        progress?.Invoke(names.Length,names.Length,"complete");
        return new("STATIC_COMPONENT_COMPARISON",used,pairs,rows.AsReadOnly(),false,false);
    }
    public static void SaveReport(string path,ProjectComponentReport report)=>ProjectFiles.WriteNew(path,report);
}
