using System.Buffers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record PortImage(string Name,long Bytes,string Sha256,ImageKind Kind);
public sealed record PortSource(string Role,string Directory,BuildProperties? Properties,IReadOnlyList<PortImage> Images,string? PropertyOrigin=null,string? PropertyError=null);
public sealed record PortCandidate(string Partition,string Role,string Status,string Reason,PortImage? Image);
public sealed record PortIssue(string Severity,string Code,string Message);
public sealed record PortAnalysis(string Status,bool FlashEnabled,PortProfile Profile,IReadOnlyList<PortSource> Sources,
    IReadOnlyList<PortCandidate> Candidates,IReadOnlyList<PortIssue> Issues);

/// <summary>Read-only dry-run. Never approves installation or generates flashing instructions.</summary>
public static class PortPlanner
{
    private static readonly string[] Hardware=["boot","init_boot","vendor_boot","dtbo","vendor","odm","vendor_dlkm","odm_dlkm","system_dlkm"];
    private static readonly string[] Framework=["system","system_ext","product"];
    private static readonly string[] Firmware=["modem","bluetooth","dsp","adsp","cdsp"];
    private static readonly string[] Protected=["abl","xbl","xbl_config","xbl_ramdump","uefi","sbl1","lk","preloader","tz","hyp","devcfg","aop","aop_config","qupfw","keymaster","cmnlib","cmnlib64","uefisecapp","persist","persistbak","modemst1","modemst2","fsg","fsc","frp","userdata","metadata","keystore","sec","misc","vbmeta","vbmeta_system","vbmeta_vendor","super"];
    internal static bool IsSourcePartition(string partition,string role)
        =>partition.Equals("system",StringComparison.OrdinalIgnoreCase)||(role switch
        {
            "base"=>Hardware.Contains(partition,StringComparer.OrdinalIgnoreCase),
            "donor"=>Framework.Contains(partition,StringComparer.OrdinalIgnoreCase)||partition.StartsWith("my_",StringComparison.OrdinalIgnoreCase),
            "stock"=>Firmware.Contains(partition,StringComparer.OrdinalIgnoreCase),
            _=>false
        });
    internal static bool SupportsReviewFormat(string partition,ImageKind kind)
    {
        if(partition.Equals("boot",StringComparison.OrdinalIgnoreCase)||partition.Equals("init_boot",StringComparison.OrdinalIgnoreCase))
            return kind==ImageKind.Boot;
        if(partition.Equals("vendor_boot",StringComparison.OrdinalIgnoreCase))return kind==ImageKind.VendorBoot;
        // DTBO has its own table parser; the generic image probe has no DTBO kind.
        if(partition.Equals("dtbo",StringComparison.OrdinalIgnoreCase))return kind==ImageKind.Unknown;
        return kind is ImageKind.Ext4 or ImageKind.Erofs or ImageKind.Sparse;
    }
    public static async Task<PortAnalysis> AnalyzeAsync(PortProfile profile,string baseDir,string donorDir,string stockDir,CancellationToken token=default,PortAdapterPolicy? adapter=null)
        => Analyze(profile,await ReadSources(baseDir,donorDir,stockDir,token),token,adapter);

    public static async Task<PortAnalysis> AnalyzeAutoAsync(string baseDir,string donorDir,string stockDir,
        CancellationToken token=default,PortAdapterPolicy? adapter=null)
    {
        var sources=await ReadSources(baseDir,donorDir,stockDir,token);
        var profile=InferProfile(sources);
        return Analyze(profile,sources,token,adapter);
    }

    private static PortProfile InferProfile(PortSource[] sources)
    {
        string Required(int i,string key)
        {
            var p=sources[i].Properties;
            if(p==null||p.Conflicts.Count!=0||p.UnresolvedDirectives.Count!=0||AndroidSourceIdentity.Value(p,key) is not {Length:>0} value)
                throw new InvalidDataException(sources[i].Role+": cannot determine "+key+". Supply a valid build.prop or supported system.img.");
            return value;
        }
        int Android(int i)
        {
            _=Required(i,"ro.build.version.release");
            return AndroidSourceIdentity.AndroidMajor(sources[i].Properties)
                ??throw new InvalidDataException(sources[i].Role+": unsupported Android release.");
        }
        string device=Required(0,"ro.product.device");
        if(device.Length>128||!device.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))
            throw new InvalidDataException("Invalid detected target codename.");
        string abi=Required(0,"ro.product.cpu.abi");
        if(abi.Length>128||!abi.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))
            throw new InvalidDataException("Invalid detected ABI.");
        string soc=sources[0].Properties?.Get("ro.soc.model")??sources[0].Properties?.Get("ro.board.platform")??"unknown";
        if(soc.Length>128||!soc.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-'))soc="unknown";
        return new(device,soc,abi,Android(0),Android(1),0,true,Android(2),AndroidSourceIdentity.Value(sources[2].Properties,"ro.build.version.incremental"));
    }

    private static async Task<PortSource[]> ReadSources(string baseDir,string donorDir,string stockDir,CancellationToken token)
    {
        string[] dirs=[Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir)),Path.TrimEndingDirectorySeparator(Path.GetFullPath(donorDir)),Path.TrimEndingDirectorySeparator(Path.GetFullPath(stockDir))];
        if(dirs.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=3)throw new ArgumentException("Distinct source directories required.");
        return [await ReadSource("base",dirs[0],token),await ReadSource("donor",dirs[1],token),await ReadSource("stock",dirs[2],token)];
    }

    private static PortAnalysis Analyze(PortProfile profile,PortSource[] sources,CancellationToken token,PortAdapterPolicy? adapter)
    {
        if(!profile.StockRequired)throw new InvalidDataException("Stock input required.");
        var issues=new List<PortIssue>();
        void Issue(string code,string message)=>issues.Add(new("blocker",code,message));
        void Check(PortSource source,string key,string expected)
        {
            string? value=key=="ro.build.version.release"?AndroidSourceIdentity.AndroidMajor(source.Properties)?.ToString(System.Globalization.CultureInfo.InvariantCulture):AndroidSourceIdentity.Value(source.Properties,key);
            if(value==null)Issue("missing-property",source.Role+": missing or conflicting "+key);
            else if(!value.Equals(expected,StringComparison.OrdinalIgnoreCase))
                Issue("property-mismatch",source.Role+": "+key+" = "+value+", expected "+expected);
        }
        foreach(var s in sources)
        {
            if(s.Properties==null)Issue("missing-properties",s.Role+": "+(s.PropertyError??"provide independently extracted build.prop."));
            else if(s.Properties.Conflicts.Count>0||s.Properties.UnresolvedDirectives.Count>0)
                Issue("ambiguous-properties",s.Role+": conflicting properties or unresolved imports.");
            if(s.Images.Count==0)Issue("empty-source",s.Role+": no extracted partition images.");
        }
        Check(sources[0],"ro.product.device",profile.Codename);
        // Xiaomi regional codenames are aliases only when the exact stock release confirms the region.
        if(sources[2].Properties is {} stockProps&&AndroidSourceIdentity.Value(stockProps,"ro.product.device") is {} stockDevice&&
            !stockDevice.Equals(profile.Codename,StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var firmware=XiaomiFirmwareMetadata.Read(stockProps);
                if(!firmware.Codename.Equals(profile.Codename,StringComparison.Ordinal))
                    Issue("property-mismatch","stock: firmware codename differs from profile.");
            }
            catch(Exception e) when(e is InvalidDataException or ArgumentException)
            {Issue("property-mismatch","stock: regional device identity not confirmed: "+e.Message);}
        }
        else Check(sources[2],"ro.product.device",profile.Codename);
        Check(sources[0],"ro.build.version.release",profile.BaseAndroid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Check(sources[1],"ro.build.version.release",profile.DonorAndroid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach(var s in sources)Check(s,"ro.product.cpu.abi",profile.Abi);
        string? stockVersion=sources[2].Properties?.Get("ro.mi.os.version.name");
        var match=Regex.Match(stockVersion??"",@"\AOS(?<major>[0-9]+)(?:\.|\z)",RegexOptions.CultureInvariant);
        if(profile.StockMajor>0&&(!match.Success||!int.TryParse(match.Groups["major"].Value,out int major)||major!=profile.StockMajor))
            Issue("stock-version","Stock HyperOS major version not established by ro.mi.os.version.name.");
        if(profile.StockAndroid is int stockAndroid)Check(sources[2],"ro.build.version.release",stockAndroid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if(profile.StockIncremental!=null)Check(sources[2],"ro.build.version.incremental",profile.StockIncremental);
        string? baseSoc=sources[0].Properties?.Get("ro.soc.model"),stockSoc=sources[2].Properties?.Get("ro.soc.model");
        if(!string.IsNullOrWhiteSpace(baseSoc)&&!string.IsNullOrWhiteSpace(stockSoc)&&!baseSoc.Equals(stockSoc,StringComparison.OrdinalIgnoreCase))
            Issue("property-mismatch","base and stock declare different SoC models.");
        // Build properties are untrusted assertions. Independent verification remains mandatory.
        foreach(string code in new[]{"device-region","rollback","oem-provenance","kernel-module-abi","vintf","selinux","avb","partition-budgets","real-device-test"})
            Issue(code,"Independent "+code+" verification is still required.");
        var byRole=sources.ToDictionary(s=>s.Role,s=>s.Images.ToDictionary(i=>i.Name,StringComparer.OrdinalIgnoreCase),StringComparer.Ordinal);
        var candidates=new List<PortCandidate>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var source in sources)
        foreach(var image in source.Images)
        {
            token.ThrowIfCancellationRequested();
            string name=image.Name;
            if(!seen.Add(name))continue;
            string? role=Hardware.Contains(name,StringComparer.OrdinalIgnoreCase)?"base":
                Framework.Contains(name,StringComparer.OrdinalIgnoreCase)||name.StartsWith("my_",StringComparison.OrdinalIgnoreCase)?"donor":
                Firmware.Contains(name,StringComparer.OrdinalIgnoreCase)?"stock":null;
            if(role==null||Protected.Contains(name,StringComparer.OrdinalIgnoreCase)||(adapter!=null&&!adapter.Allows(name,role)))
            {
                candidates.Add(new(name,"none","blocked","Protected or unclassified partition; no automatic selection.",null));
                continue;
            }
            var selected=byRole[role].GetValueOrDefault(name);
            if(selected==null)
            {
                Issue("missing-partition",name+" missing from required "+role+" source.");
                candidates.Add(new(name,role,"missing","No fallback to another source.",null));
            }
            else if(role!="stock"&&!SupportsReviewFormat(name,selected.Kind))
                candidates.Add(new(name,role,"unsupported-format","Image format is not supported for this partition.",selected));
            else candidates.Add(new(name,role,"review",role=="stock"?"Firmware requires independent target, region and rollback verification.":"Candidate only; format and compatibility checks required.",selected));
        }
        foreach(var required in new[]{("boot","base"),("vendor","base"),("system","donor")})
            if(!candidates.Any(c=>c.Partition.Equals(required.Item1,StringComparison.OrdinalIgnoreCase)&&c.Role==required.Item2&&c.Status=="review"&&c.Image!=null))
                Issue("required-image","Required candidate missing or unsupported: "+required.Item2+"/"+required.Item1);
        return new("ANALYSIS_ONLY",false,profile,sources,candidates.OrderBy(x=>x.Partition,StringComparer.Ordinal).ToArray(),issues.AsReadOnly());
    }

    private static async Task<PortSource> ReadSource(string role,string dir,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!Directory.Exists(dir))throw new DirectoryNotFoundException(dir);
        for(DirectoryInfo? d=new(dir);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked source directory.");
        BuildProperties? props=null;string? propertyOrigin=null,propertyError=null;
        string prop=Path.Combine(dir,"build.prop");
        if(File.Exists(prop))
        {
            if((File.GetAttributes(prop)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked build.prop.");
            using var file=File.OpenRead(prop);
            if(file.Length>16L*1024*1024)throw new InvalidDataException("External build.prop exceeds size limit.");
            using var reader=new StreamReader(file,new System.Text.UTF8Encoding(false,true));
            props=BuildPropertyReader.Read(reader);propertyOrigin="external build.prop";
        }
        var images=new List<PortImage>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int scanned=0;
        const int bufferSize=256*1024;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
        foreach(string path in Directory.EnumerateFiles(dir))
        {
            token.ThrowIfCancellationRequested();
            if(++scanned>10000)throw new InvalidDataException("Source directory entry limit exceeded.");
            if(!Path.GetExtension(path).Equals(".img",StringComparison.OrdinalIgnoreCase))continue;
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked image.");
            string name=Path.GetFileNameWithoutExtension(path);
            if(name.Length==0||name.Length>128||!name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||!names.Add(name))
                throw new InvalidDataException("Invalid or duplicate image name.");
            await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
            long length=input.Length;if(length<=0)throw new InvalidDataException("Empty image.");
            int n=await input.ReadAtLeastAsync(buffer.AsMemory(0,12288),12288,false,token);
            var kind=ImageProbe.Identify(buffer.AsSpan(0,n));
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(buffer,0,n);
            long read=n;
            while(read<length)
            {
                token.ThrowIfCancellationRequested();
                int take=(int)Math.Min(bufferSize,length-read);
                await input.ReadExactlyAsync(buffer.AsMemory(0,take),token);
                hash.AppendData(buffer,0,take);read+=take;
            }
            if(read!=length||input.ReadByte()!=-1||input.Length!=length)throw new InvalidDataException("Image changed during analysis.");
            var digest=hash.GetHashAndReset();
            images.Add(new(name,length,Convert.ToHexStringLower(digest),kind));
            if(props==null&&name.Equals("system",StringComparison.OrdinalIgnoreCase)&&kind is ImageKind.Ext4 or ImageKind.Erofs or ImageKind.Sparse)
            {
                try
                {
                    input.Position=0;
                    using var sparse=kind==ImageKind.Sparse?SparseImageStream.Open(input,128L*1024*1024*1024,token,leaveOpen:true):null;
                    var fs=new VirtualImageReader(sparse??(Stream)input);
                    var evidence=fs.ReadBuildProperties(token);
                    props=evidence.Properties;propertyOrigin=name+".img:"+evidence.Path;
                }
                catch(Exception e) when(e is InvalidDataException or NotSupportedException or EndOfStreamException or System.Text.DecoderFallbackException or FileNotFoundException)
                {propertyError="Automatic build.prop read failed: "+e.Message;}
            }
        }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
        return new(role,dir,props,images.OrderBy(x=>x.Name,StringComparer.Ordinal).ToArray(),propertyOrigin,propertyError);
    }
}
