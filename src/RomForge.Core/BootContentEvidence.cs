using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record RamdiskMountEvidence(string Path,string Source,string MountPoint,string FileSystem,
    bool Logical,bool FirstStage,bool Verified);
public sealed record RamdiskContentEvidence(string Section,string Status,string? Compression,int Entries,int InitScripts,
    int Services,IReadOnlyList<RamdiskMountEvidence> Mounts,IReadOnlyList<string> UnavailableFiles);
public sealed record KernelContentEvidence(string Status,string? Release,string ConfigurationStatus,
    IReadOnlyDictionary<string,string> Options,string Compression="none");
public sealed record BootCompatibilityFinding(string Area,string Partition,string Path,string Status,string Detail);

/// <summary>Bounded read-only content observations. Does not execute scripts or change security parameters.</summary>
public static class BootContentEvidence
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    public static RamdiskContentEvidence ReadRamdisk(Stream image,BootSection section,CancellationToken token=default)
    {
        const int limit=32*1024*1024;
        token.ThrowIfCancellationRequested();
        if(section.Size>limit)return new(section.Name,"budget",null,0,0,0,[],[]);
        try
        {
            using var buffer=new MemoryStream();
            BootImageReader.CopySection(image,section,buffer,limit,token);
            var decoded=RamdiskEngine.Decode(buffer.ToArray(),limit,token);
            var mounts=new List<RamdiskMountEvidence>();var unavailable=new List<string>();
            int scripts=0,services=0,files=0;
            foreach(var entry in decoded.Entries)
            {
                token.ThrowIfCancellationRequested();
                if((entry.Mode&0xf000)!=0x8000)continue;
                string name=entry.Path.Split('/').Last();
                bool fstab=name=="fstab"||name.StartsWith("fstab.",StringComparison.Ordinal);
                bool init=name.EndsWith(".rc",StringComparison.Ordinal);
                if(!fstab&&!init)continue;
                if(++files>512)return new(section.Name,"file-limit",decoded.Compression,decoded.Entries.Count,scripts,services,mounts.AsReadOnly(),unavailable.AsReadOnly());
                if(entry.Data.Length>1024*1024||entry.Links!=1)
                {unavailable.Add(entry.Path);continue;}
                try
                {
                    using var reader=new StringReader(Utf8.GetString(entry.Data));
                    if(fstab)
                    {
                        var rows=FstabReader.Read(reader);
                        if(rows.Count>8192-mounts.Count){unavailable.Add(entry.Path);continue;}
                        mounts.AddRange(rows.Select(r=>new RamdiskMountEvidence(entry.Path,r.Source,r.MountPoint,r.FileSystem,r.Logical,r.FirstStage,r.Verified)));
                    }
                    else
                    {
                        var doc=InitRcReader.Read(reader,token);scripts++;services=checked(services+doc.Services.Count);
                    }
                }
                catch(Exception e) when(e is InvalidDataException or DecoderFallbackException)
                {unavailable.Add(entry.Path);}
            }
            return new(section.Name,unavailable.Count==0?"observed":"partial",decoded.Compression,decoded.Entries.Count,
                scripts,services,mounts.AsReadOnly(),unavailable.AsReadOnly());
        }
        catch(Exception e) when(e is InvalidDataException or NotSupportedException or DecoderFallbackException or EndOfStreamException)
        {return new(section.Name,"unavailable",null,0,0,0,[],[]);}
    }

    public static KernelContentEvidence ReadKernel(Stream image,BootSection section,CancellationToken token=default)
    {
        const int limit=64*1024*1024;
        var options=new Dictionary<string,string>(StringComparer.Ordinal);
        string compression="none";
        KernelContentEvidence Unknown(string status)=>new(status,null,"unknown",options,compression);
        if(section.Size<4||section.Size>limit)return Unknown("size-unavailable");
        using var buffer=new MemoryStream();
        BootImageReader.CopySection(image,section,buffer,limit,token);
        byte[] bytes=buffer.ToArray();
        // Decode only recognized bounded formats; require the decoded ARM64 Image header.
        try
        {
            if(bytes.AsSpan().StartsWith(new byte[]{0x1f,0x8b}))
            {
                compression="gzip";
                using var input=new MemoryStream(bytes,false);
                using var gzip=new GZipStream(input,CompressionMode.Decompress);
                bytes=RamdiskEngine.ReadBounded(gzip,limit,token);
            }
            else if(Lz4LegacyFrame.IsLegacy(bytes))
            {
                compression="lz4-legacy";
                bytes=Lz4LegacyFrame.Decode(bytes,limit,token);
            }
        }
        catch(Exception e) when(e is InvalidDataException or NotSupportedException or EndOfStreamException)
        {return Unknown("compressed-kernel-unavailable");}
        if(bytes.Length<64||!bytes.AsSpan(56,4).SequenceEqual("ARMd"u8))return Unknown("unsupported-kernel-format");
        string? release=null;var banners=new HashSet<string>(StringComparer.Ordinal);
        int pos=0,occurrences=0;
        while(pos<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int found=bytes.AsSpan(pos).IndexOf("Linux version "u8);
            if(found<0)break;
            int start=pos+found+14;pos=start;
            if(++occurrences>128)break;
            int end=start;
            while(end<bytes.Length&&end-start<256&&bytes[end]>=33&&bytes[end]<=126)end++;
            if(end>start&&end<bytes.Length&&bytes[end]==32)
            {
                string candidate=Encoding.ASCII.GetString(bytes,start,end-start);
                if(Regex.IsMatch(candidate,@"\A[0-9]+\.[0-9]+\.[0-9]+[A-Za-z0-9._+\-]*\z",RegexOptions.CultureInvariant))
                    banners.Add(candidate);
            }
        }
        if(occurrences<=128&&banners.Count==1)release=banners.Single();
        string configStatus="not-observed";
        int begin=bytes.AsSpan().IndexOf("IKCFG_ST"u8);
        if(begin>=0)
        {
            int start=begin+8;
            int end=bytes.AsSpan(start).IndexOf("IKCFG_ED"u8);
            if(end>0&&end<=4*1024*1024&&bytes.AsSpan(start).IndexOf("IKCFG_ST"u8)<0&&
                bytes.AsSpan(start+end+8).IndexOf("IKCFG_ED"u8)<0)
            {
                try
                {
                    using var compressed=new MemoryStream(bytes,start,end,false);
                    using var gzip=new GZipStream(compressed,CompressionMode.Decompress);
                    byte[] data=RamdiskEngine.ReadBounded(gzip,4*1024*1024,token);
                    var config=KernelConfigReader.Read(new StringReader(Utf8.GetString(data)));
                    foreach(string key in new[]{"CONFIG_EXT4_FS","CONFIG_EROFS_FS","CONFIG_EROFS_FS_ZIP",
                        "CONFIG_MODVERSIONS","CONFIG_MODULE_SIG","CONFIG_MODULE_SIG_FORCE","CONFIG_SECURITY_SELINUX"})
                        options.Add(key,config.State(key));
                    configStatus=config.Conflicts.Count==0?"observed":"conflicts";
                }
                catch(Exception e) when(e is InvalidDataException or DecoderFallbackException or EndOfStreamException)
                {configStatus="unavailable";}
            }
            else configStatus="ambiguous-or-over-budget";
        }
        return new(compression=="none"?"raw-arm64-header-observed":"decoded-arm64-header-observed",release,configStatus,options,compression);
    }

    public static IReadOnlyList<BootCompatibilityFinding> Compare(IReadOnlyList<ReferenceBootObservation> boot,
        IReadOnlyList<FinalPartitionEvidence> partitions,CompatibilityReport report,CancellationToken token=default)
    {
        var findings=new List<BootCompatibilityFinding>();
        string Canonical(string name)=>name.EndsWith("_a",StringComparison.Ordinal)||name.EndsWith("_b",StringComparison.Ordinal)?name[..^2]:name;
        var kernels=boot.Where(b=>b.Partition=="boot"&&b.Kernel!=null).Select(b=>b.Kernel!).ToArray();
        var kernel=kernels.Length==1?kernels[0]:null;
        foreach(var part in partitions)
        {
            token.ThrowIfCancellationRequested();
            string? option=part.Format switch{"EXT"=>"CONFIG_EXT4_FS","EROFS"=>"CONFIG_EROFS_FS",_=>null};
            if(option!=null)
            {
                string state=kernel?.Options.GetValueOrDefault(option)??"unknown";
                findings.Add(new("kernel-filesystem",part.Partition,"/",state,option+"; early boot support not verified."));
            }
        }
        foreach(var module in report.Modules)
        {
            token.ThrowIfCancellationRequested();
            string? release=module.Info.Vermagic?.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            string status=kernel?.Release==null||release==null?"release-unknown":kernel.Release==release?"release-observed-match":"release-mismatch";
            findings.Add(new("module-release",module.Partition,module.Path,status,"Compared with observed reference boot kernel banner only; ABI not verified."));
        }
        foreach(var b in boot)
        foreach(var ramdisk in b.Ramdisks??[])
        foreach(var group in ramdisk.Mounts.Where(m=>m.Logical&&m.FirstStage).GroupBy(m=>(m.Path,m.MountPoint)))
        {
            token.ThrowIfCancellationRequested();
            if(group.Key.MountPoint is not ("/system" or "/vendor" or "/product" or "/system_ext" or "/odm"))continue;
            string name=group.Key.MountPoint[1..];
            var matches=partitions.Where(p=>Canonical(p.Partition)==name).ToArray();
            if(matches.Length!=1||group.Any(m=>m.Source!=name&&m.Source!="/dev/block/mapper/"+name))
            {findings.Add(new("first-stage-mount",b.Partition,group.Key.Path,"mapping-unknown",group.Key.MountPoint));continue;}
            string? format=matches[0].Format switch{"EXT"=>"ext4","EROFS"=>"erofs",_=>null};
            string status=format==null?"format-unknown":group.Any(m=>m.FileSystem==format)?"format-observed-match":"format-mismatch";
            findings.Add(new("first-stage-mount",b.Partition,group.Key.Path,status,group.Key.MountPoint+"; alternative rows considered within this file only."));
        }
        return findings.AsReadOnly();
    }
}
