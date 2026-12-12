using System.Text;
using System.Xml;
using System.Xml.Linq;
namespace RomForge.Core;

public sealed record CompatibilityWorkspace(string Partition,string Role,string Workspace,string ManifestSha256);
public sealed record CompatibilityRecipe(int SchemaVersion,IReadOnlyList<CompatibilityWorkspace> Workspaces,
    long MaxElfBytes,long MaxEvidenceBytes,string? KernelConfigFile,string? KernelConfigSha256,string? ExpectedKernelRelease,bool ScanSymbols=false,bool ScanInit=true)
{
    public static CompatibilityRecipe ReadFile(string path)=>RecipeJson.Read<CompatibilityRecipe>(path);
}
public sealed record CompatibilityFinding(string Area,string Partition,string Path,string Status,string Detail);
public sealed record HalMatrixObservation(string Partition,string Path,string Direction,VintfCompatibilityReport Report);
public sealed record ModuleObservation(string Partition,string Path,KernelModuleInfo Info,string Status);
public sealed record CompatibilityReport(string Status,int Workspaces,int VintfDocuments,int ModuleFiles,
    long EvidenceBytes,IReadOnlyList<HalMatrixObservation> Hal,IReadOnlyList<ModuleObservation> Modules,
    ElfDependencyReport? Elf,IReadOnlyList<CompatibilityFinding> Findings,bool CompatibilityVerified,bool FlashEnabled,InitReview? Init=null);

/// <summary>Static diagnostics over explicit final partition workspaces. No policy weakening or automatic binary replacement.</summary>
public static class FirmwareCompatibility
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private sealed record Input(CompatibilityWorkspace Spec,WorkspaceManifest Manifest);
    private sealed record Document(Input Input,string Path,VintfDocument Value,IReadOnlyList<string> Vndk);
    public static CompatibilityReport Analyze(CompatibilityRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.Workspaces==null||recipe.Workspaces.Count is <2 or >16||
            recipe.MaxElfBytes<0||recipe.MaxEvidenceBytes<=0||
            (recipe.KernelConfigFile==null)!=(recipe.KernelConfigSha256==null)||
            recipe.ExpectedKernelRelease is {Length:>256})
            throw new InvalidDataException("Invalid compatibility recipe.");
        var inputs=new List<Input>();var names=new HashSet<string>(StringComparer.Ordinal);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var findings=new List<CompatibilityFinding>();var modules=new List<ModuleObservation>();var docs=new List<Document>();
        long used=0;int nodes=0;
        var scripts=new List<InitScript>();var runtimeNodes=new Dictionary<string,ushort>(StringComparer.Ordinal);
        var ambiguousNodes=new HashSet<string>(StringComparer.Ordinal);
        void Note(string area,string partition,string path,string status,string detail)
        {
            if(findings.Count>=50000)throw new InvalidDataException("Compatibility findings limit exceeded.");
            findings.Add(new(area,partition,path,status,detail));
        }
        foreach(var w in recipe.Workspaces)
        {
            if(!Path.IsPathFullyQualified(w.Workspace)||!names.Add(w.Partition)||!paths.Add(Path.GetFullPath(w.Workspace))||
                w.Partition.Length is <1 or >128||!w.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                w.Role is not ("framework" or "device"))
                throw new InvalidDataException("Invalid workspace role or duplicate input.");
            string manifestPath=Path.Combine(w.Workspace,"workspace.json");
            if(PipelinePaths.Hash(manifestPath,token)!=SuperBuildRecipe.Digest(w.ManifestSha256))
                throw new InvalidDataException("Manifest digest mismatch.");
            var m=ImageWorkspace.ReadManifest(w.Workspace);
            nodes=checked(nodes+m.Entries.Count);
            if(nodes>250000)throw new InvalidDataException("Workspace entry limit exceeded.");
            if(!m.TraversalComplete)Note("input",w.Partition,"/","incomplete","Workspace traversal incomplete.");
            inputs.Add(new(w,m));
        }
        if(!inputs.Any(x=>x.Spec.Role=="framework")||!inputs.Any(x=>x.Spec.Role=="device"))
            throw new InvalidDataException("Both framework and device roles required.");
        byte[] ReadEvidence(Input input,WorkspaceEntry e,int max)
        {
            token.ThrowIfCancellationRequested();
            if(e.Node.Type!=0x8000||e.ContentStatus!="exported"||e.Blob==null||e.Blob.Length!=12||
                !e.Blob.EndsWith(".bin",StringComparison.Ordinal)||!e.Blob[..8].All(char.IsAsciiDigit)||
                e.Node.Size>(ulong)max||e.Node.Size>(ulong)(recipe.MaxEvidenceBytes-used))
                throw new NotSupportedException("Unavailable evidence or evidence budget exhausted.");
            string blob=Path.Combine(input.Spec.Workspace,"blobs",e.Blob);ImageWorkspace.Ordinary(blob);
            using var f=File.OpenRead(blob);
            if((ulong)f.Length!=e.Node.Size)throw new InvalidDataException("Evidence length mismatch.");
            byte[] b=new byte[(int)f.Length];f.ReadExactly(b);
            if(f.ReadByte()!=-1||Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(b))!=SuperBuildRecipe.Digest(e.Sha256))
                throw new InvalidDataException("Evidence digest mismatch.");
            used+=b.Length;return b;
        }
        var mappingFiles=new HashSet<string>(StringComparer.Ordinal);
        var versions=new HashSet<string>(StringComparer.Ordinal);
        var declaredTypes=new HashSet<string>(StringComparer.Ordinal);
        var labels=new Dictionary<(string Partition,string Type),int>();
        var properties=new List<(string Partition,string Key,string Value)>();
        var policyFiles=0;
        foreach(var input in inputs)
        foreach(var e in input.Manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path=e.Path,partition=input.Spec.Partition,basename=path.Split('/').Last();
            if(recipe.ScanInit)
            {
                string mount=partition.EndsWith("_a",StringComparison.Ordinal)||partition.EndsWith("_b",StringComparison.Ordinal)?partition[..^2]:partition;
                // Exported system-as-root images can contain /system; otherwise
                // the partition root is mounted at /system. Other partitions use their own root.
                string runtime=mount=="system"&&(path=="/system"||path.StartsWith("/system/",StringComparison.Ordinal))
                    ?path:"/"+mount+(path=="/"?"":path);
                if(!ambiguousNodes.Contains(runtime)&&!runtimeNodes.TryAdd(runtime,e.Node.Mode))
                {runtimeNodes.Remove(runtime);ambiguousNodes.Add(runtime);}
            }
            if(e.XattrStatus!="read"||e.Xattrs==null)
                Note("selinux",partition,path,"unknown-label","Extended attributes unavailable.");
            else
            {
                var attrs=e.Xattrs.Where(a=>a.NamespaceIndex==6&&a.NameHex.Equals("73656c696e7578",StringComparison.OrdinalIgnoreCase)).ToArray();
                if(attrs.Length==1)
                {
                    byte[] b=Convert.FromBase64String(attrs[0].ValueBase64);
                    string? type=LabelType(b);
                    if(type==null)Note("selinux",partition,path,"invalid-label","Unrecognized security.selinux context.");
                    else{var k=(partition,type);labels[k]=labels.GetValueOrDefault(k)+1;}
                }
                else if(attrs.Length!=0)Note("selinux",partition,path,"ambiguous-label","Duplicate SELinux attributes.");
                else if(e.Node.Type is 0x8000 or 0x4000 or 0xa000)
                    Note("selinux",partition,path,"label-not-observed","No exported security.selinux attribute.");
            }
            if(e.Node.Type!=0x8000)continue;
            try
            {
                if(recipe.ScanInit&&basename.EndsWith(".rc",StringComparison.Ordinal)&&
                    (path.Contains("/etc/init/",StringComparison.Ordinal)||path=="/init.rc"))
                {
                    if(scripts.Count>=4096)throw new InvalidDataException("Init script limit exceeded.");
                    var document=InitRcReader.Read(new StringReader(Utf8.GetString(ReadEvidence(input,e,8*1024*1024))),token);
                    scripts.Add(new(partition,path,document));
                }
                else if(path.Contains("/etc/vintf/",StringComparison.Ordinal)&&basename.EndsWith(".xml",StringComparison.Ordinal))
                {
                    if(docs.Count>=256)throw new InvalidDataException("VINTF document limit exceeded.");
                    byte[] data=ReadEvidence(input,e,8*1024*1024);
                    using var stream=new MemoryStream(data,false);
                    var parsed=VintfInventory.Read(stream);
                    stream.Position=0;
                    using var xml=XmlReader.Create(stream,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=8*1024*1024});
                    var root=XDocument.Load(xml).Root!;
                    var vndk=root.Elements("vendor-ndk").SelectMany(x=>x.Elements("version")).Select(x=>x.Value.Trim()).Distinct(StringComparer.Ordinal).ToArray();
                    docs.Add(new(input,path,parsed,vndk));
                }
                else if(path.Contains("/etc/selinux/",StringComparison.Ordinal)&&basename.EndsWith(".cil",StringComparison.Ordinal))
                {
                    string cil=Utf8.GetString(ReadEvidence(input,e,16*1024*1024));
                    if(++policyFiles>256)throw new InvalidDataException("Policy file limit exceeded.");
                    foreach(var type in CilTypes(cil,token))
                    {
                        declaredTypes.Add(type);
                        if(declaredTypes.Count>200000)throw new InvalidDataException("CIL type inventory limit exceeded.");
                    }
                    if(input.Spec.Role=="framework"&&path.Contains("/mapping/",StringComparison.Ordinal)&&
                        IsVersion(basename[..^4]))mappingFiles.Add(basename[..^4]);
                }
                else if(path.Contains("/etc/selinux/",StringComparison.Ordinal)&&basename=="plat_sepolicy_vers.txt"&&input.Spec.Role=="device")
                {
                    string version=Utf8.GetString(ReadEvidence(input,e,4096)).Trim();
                    if(!IsVersion(version))Note("selinux",partition,path,"unknown-version","Unrecognized platform policy version.");
                    else versions.Add(version);
                }
                else if(basename=="build.prop")
                {
                    var p=BuildPropertyReader.Read(new StringReader(Utf8.GetString(ReadEvidence(input,e,16*1024*1024))));
                    foreach(string key in new[]{"ro.vndk.version","ro.vendor.vndk.version","ro.product.vndk.version","ro.vendor.api_level","ro.board.api_level","ro.build.version.sdk"})
                        if(p.Get(key) is string value)properties.Add((partition,key,value));
                    if(p.Conflicts.Count!=0||p.UnresolvedDirectives.Count!=0)Note("vndk",partition,path,"ambiguous-properties","Conflicts or imports; property observations are not authoritative.");
                }
                else if(basename.EndsWith(".ko",StringComparison.Ordinal)||basename.EndsWith(".ko.gz",StringComparison.Ordinal))
                {
                    if(modules.Count>=10000)throw new InvalidDataException("Module count limit exceeded.");
                    byte[] data=ReadEvidence(input,e,64*1024*1024);
                    if(basename.EndsWith(".ko.gz",StringComparison.Ordinal))
                    {
                        try
                        {
                            int limit=(int)Math.Min(64L*1024*1024,recipe.MaxEvidenceBytes-used);
                            using var compressed=new MemoryStream(data,false);
                            using var gzip=new System.IO.Compression.GZipStream(compressed,System.IO.Compression.CompressionMode.Decompress);
                            data=RamdiskEngine.ReadBounded(gzip,limit,token);
                            used+=data.Length;
                        }
                        catch(Exception error) when(error is InvalidDataException or EndOfStreamException)
                        {Note("kernel",partition,path,"compressed-module-unavailable","Gzip decode failed or evidence budget exhausted.");continue;}
                    }
                    using var stream=new MemoryStream(data,false);
                    var module=KernelModuleInspector.Read(stream,token);
                    string? release=module.Vermagic?.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    string status=module.Machine!=183||module.Bits!=64?"architecture-mismatch":
                        recipe.ExpectedKernelRelease==null||release==null?"release-unknown":
                        release==recipe.ExpectedKernelRelease?"release-observed-match":"release-mismatch";
                    modules.Add(new(partition,path,module,status));
                    if(status!="release-observed-match")Note("kernel",partition,path,status,"Expected caller-provided kernel release and ARM64 module metadata.");
                }
                else if(basename.EndsWith(".ko.xz",StringComparison.Ordinal)||basename.EndsWith(".ko.zst",StringComparison.Ordinal))
                    Note("kernel",partition,path,"compressed-module-unsupported","Module requires decompression before inspection.");
            }
            catch(Exception error) when(error is NotSupportedException or System.Text.DecoderFallbackException or XmlException)
            {Note("input",partition,path,"evidence-unavailable",error.Message);}
        }
        var hal=new List<HalMatrixObservation>();
        foreach(var matrix in docs.Where(d=>d.Value.Kind=="compatibility-matrix"))
        {
            token.ThrowIfCancellationRequested();
            string role=matrix.Input.Spec.Role,expectedType=role=="framework"?"framework":"device";
            if(matrix.Value.Type!=expectedType)
            {Note("hal",matrix.Input.Spec.Partition,matrix.Path,"role-review","Matrix type does not match explicit role.");continue;}
            string opposite=role=="framework"?"device":"framework";
            var providers=docs.Where(d=>d.Input.Spec.Role==opposite&&d.Value.Kind=="manifest"&&d.Value.Type==opposite).Select(d=>d.Value).ToArray();
            if(providers.Length is <1 or >64)
            {Note("hal",matrix.Input.Spec.Partition,matrix.Path,"providers-unknown","No bounded matching provider manifest set.");continue;}
            hal.Add(new(matrix.Input.Spec.Partition,matrix.Path,role+"-to-"+opposite,VintfCompatibility.Compare(matrix.Value,providers)));
        }
        if(!hal.Any(h=>h.Direction=="framework-to-device")||!hal.Any(h=>h.Direction=="device-to-framework"))
            Note("hal","all","/","coverage-incomplete","Both matrix directions require evidence; FCM selection and merging not evaluated.");
        foreach(var version in versions.Order(StringComparer.Ordinal))
            Note("selinux","device","/etc/selinux",mappingFiles.Contains(version)?"mapping-observed":"mapping-not-observed",
                "Vendor policy version "+version+"; framework mapping filename observation only.");
        if(versions.Count==0)Note("selinux","device","/etc/selinux","version-unknown","No device platform policy version observed.");
        foreach(var (key,count) in labels.OrderBy(x=>x.Key.Partition,StringComparer.Ordinal).ThenBy(x=>x.Key.Type,StringComparer.Ordinal))
            if(!declaredTypes.Contains(key.Type))
                Note("selinux",key.Partition,"/","type-not-observed",key.Type+": "+count+" labeled nodes; type not observed in scanned CIL declarations.");
        if(policyFiles==0)Note("selinux","all","/","policy-unknown","No supported CIL inputs.");
        var suppliedVndk=docs.Where(d=>d.Input.Spec.Role=="framework"&&d.Value.Kind=="manifest"&&d.Value.Type=="framework")
            .SelectMany(d=>d.Vndk).ToHashSet(StringComparer.Ordinal);
        foreach(var doc in docs.Where(d=>d.Input.Spec.Role=="device"&&d.Value.Kind=="compatibility-matrix"&&d.Value.Type=="device"))
        foreach(string version in doc.Vndk)
            Note("vndk",doc.Input.Spec.Partition,doc.Path,suppliedVndk.Contains(version)?"version-observed":"version-not-observed",
                "Explicit vendor-ndk version "+version+"; library and ABI compatibility not established.");
        foreach(var p in properties.Distinct())
            Note("vndk",p.Partition,"build.prop","property-observed",p.Key+"="+p.Value);
        if(suppliedVndk.Count==0)Note("vndk","framework","/","snapshot-unknown","No explicit framework VNDK snapshot version; newer Android configurations may not require one.");
        if(recipe.KernelConfigFile!=null)
        {
            if(!Path.IsPathFullyQualified(recipe.KernelConfigFile))throw new InvalidDataException("Absolute kernel config required.");
            ImageWorkspace.Ordinary(recipe.KernelConfigFile);
            using var file=File.OpenRead(recipe.KernelConfigFile);
            if(file.Length>16*1024*1024||file.Length>recipe.MaxEvidenceBytes-used)throw new InvalidDataException("Kernel config budget exceeded.");
            byte[] bytes=new byte[(int)file.Length];file.ReadExactly(bytes);
            if(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))!=SuperBuildRecipe.Digest(recipe.KernelConfigSha256))
                throw new InvalidDataException("Kernel config pin mismatch.");
            used+=bytes.Length;var config=KernelConfigReader.Read(new StringReader(Utf8.GetString(bytes)));
            foreach(string format in inputs.Select(i=>i.Manifest.Format).Distinct())
            {
                string option=format=="EROFS"?"CONFIG_EROFS_FS":format=="EXT"?"CONFIG_EXT4_FS":"unknown";
                Note("kernel","base",recipe.KernelConfigFile,config.State(option),option+"; early boot availability not verified.");
            }
            foreach(string option in new[]{"CONFIG_EROFS_FS_ZIP","CONFIG_MODVERSIONS","CONFIG_MODULE_SIG","CONFIG_MODULE_SIG_FORCE","CONFIG_SECURITY_SELINUX"})
                Note("kernel","base",recipe.KernelConfigFile,config.State(option),option);
        }
        else Note("kernel","base","/","config-unknown","No pinned kernel configuration supplied.");
        if(modules.Count==0)Note("kernel","device","/","modules-unknown","No raw module metadata observed.");
        ElfDependencyReport? elf=recipe.MaxElfBytes==0?null:ElfDependencyResolver.Scan(inputs.Select(i=>i.Spec.Workspace).ToArray(),recipe.MaxElfBytes,token,recipe.ScanSymbols);
        if(elf==null)Note("vndk","all","/","elf-scan-disabled","No ELF scan budget supplied.");
        for(int i=0;i<inputs.Count;i++)
            if(PipelinePaths.Hash(Path.Combine(inputs[i].Spec.Workspace,"workspace.json"),token)!=SuperBuildRecipe.Digest(inputs[i].Spec.ManifestSha256))
                throw new InvalidDataException("Manifest changed during compatibility scan.");
        return new("STATIC_COMPATIBILITY_REVIEW",inputs.Count,docs.Count,modules.Count,used,hal.AsReadOnly(),
            modules.AsReadOnly(),elf,findings.AsReadOnly(),false,false,recipe.ScanInit?InitRcReader.Review(scripts,runtimeNodes,token):null);
    }
    private static bool IsVersion(string v)=>v.Length is >0 and <=32&&v.All(c=>char.IsAsciiDigit(c)||c=='.')&&char.IsAsciiDigit(v[0])&&char.IsAsciiDigit(v[^1]);
    private static string? LabelType(byte[] b)
    {
        if(b.Length is <2 or >4096||b[^1]!=0)return null;
        string s;
        try{s=Utf8.GetString(b,0,b.Length-1);}catch(DecoderFallbackException){return null;}
        var parts=s.Split(':',4);
        return parts.Length==4&&parts[2].Length>0&&parts[2].All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')&&!s.Any(char.IsControl)?parts[2]:null;
    }
    // Tokenize only enough CIL syntax for literal (type NAME) forms.
    // Comments and quoted strings are skipped, nested/conditional types are
    // observations only, not proof of a declaration in the compiled policy.
    private static IEnumerable<string> CilTypes(string text,CancellationToken token)
    {
        int i=0,depth=0,state=0;string? name=null;
        while(i<text.Length)
        {
            if((i&4095)==0)token.ThrowIfCancellationRequested();
            char c=text[i++];
            if(char.IsWhiteSpace(c))continue;
            if(c==';'){while(i<text.Length&&text[i]!='\n')i++;continue;}
            if(c=='"')
            {
                bool closed=false;
                while(i<text.Length){char q=text[i++];if(q=='\\'&&i<text.Length){i++;continue;}if(q=='"'){closed=true;break;}}
                if(!closed)throw new InvalidDataException("Unterminated CIL string.");state=0;continue;
            }
            if(c=='('){if(++depth>256)throw new InvalidDataException("CIL nesting limit.");state=1;continue;}
            if(c==')')
            {
                if(depth--<=0)throw new InvalidDataException("Unbalanced CIL.");
                if(state==3&&name!=null)yield return name;
                state=0;name=null;continue;
            }
            int start=i-1;while(i<text.Length&&!char.IsWhiteSpace(text[i])&&text[i] is not ('(' or ')' or ';' or '"'))i++;
            int len=i-start;
            if(state==1)state=len==4&&string.CompareOrdinal(text,start,"type",0,4)==0?2:0;
            else if(state==2)
            {
                name=len<=512?text.Substring(start,len):null;
                state=name!=null&&name.All(x=>char.IsAsciiLetterOrDigit(x)||x=='_')?3:0;
            }
            else state=0;
        }
        if(depth!=0)throw new InvalidDataException("Unbalanced CIL.");
    }
}
