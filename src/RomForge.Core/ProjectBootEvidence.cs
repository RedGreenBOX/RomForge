using System.Security.Cryptography;
namespace RomForge.Core;

public sealed record ReferenceBootSection(string Name,long Bytes,string Sha256);
public sealed record ReferenceBootObservation(string Partition,long Bytes,string Sha256,string Status,
    uint? HeaderVersion,IReadOnlyList<ReferenceBootSection> Sections,int? DtboEntries,string KernelReleaseStatus,
    KernelContentEvidence? Kernel=null,IReadOnlyList<RamdiskContentEvidence>? Ramdisks=null);

/// <summary>Read-only structural observations of pinned reference boot images, not a trust or runtime verdict.</summary>
public static class ProjectBootEvidence
{
    public static IReadOnlyList<ReferenceBootObservation> Analyze(PortExecutionResult review,
        IReadOnlyList<string> names,CancellationToken token=default)
    {
        if(review.Status!="REVIEW_WORKSPACE"||review.FlashEnabled||names.Count>4)
            throw new InvalidDataException("Invalid reference boot review.");
        var result=new List<ReferenceBootObservation>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(string name in names)
        {
            token.ThrowIfCancellationRequested();
            if(name is not ("boot" or "init_boot" or "vendor_boot" or "dtbo")||!seen.Add(name))
                throw new InvalidDataException("Invalid boot partition.");
            var row=review.Partitions.SingleOrDefault(p=>p.Partition==name);
            if(row==null||row.Role!="base"||row.File!="partitions/"+name+".img"||row.Bytes<=0||row.Bytes>review.Bytes)
                throw new InvalidDataException("Reference boot mapping mismatch.");
            string path=Path.Combine(Path.GetFullPath(review.Directory),row.File);
            string pin=SuperBuildRecipe.Digest(row.Sha256);
            ImageWorkspace.Ordinary(path);
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(input.Length!=row.Bytes||PipelinePaths.HashStream(input,token)!=pin)
                throw new InvalidDataException("Reference boot digest mismatch.");
            string status="header-observed";uint? version=null;int? dtbo=null;
            var sections=new List<ReferenceBootSection>();
            KernelContentEvidence? kernel=null;
            var ramdisks=new List<RamdiskContentEvidence>();
            try
            {
                if(name=="dtbo")
                {
                    var info=DtboReader.Read(input);version=info.Version;dtbo=info.Entries.Count;
                }
                else
                {
                    var info=BootImageReader.Read(input);version=info.Version;
                    if(info.Format!=(name=="vendor_boot"?"vendor_boot":"boot"))
                        throw new InvalidDataException("Boot format and partition differ.");
                    foreach(var section in info.Sections)
                    {
                        token.ThrowIfCancellationRequested();
                        using var hash=SHA256.Create();
                        using var sink=new CryptoStream(Stream.Null,hash,CryptoStreamMode.Write,true);
                        BootImageReader.CopySection(input,section,sink,row.Bytes,token);
                        sink.FlushFinalBlock();
                        sections.Add(new(section.Name,section.Size,Convert.ToHexStringLower(hash.Hash!)));
                        if(section.Name=="kernel")kernel=BootContentEvidence.ReadKernel(input,section,token);
                        if(section.Name=="ramdisk"||(section.Name=="vendor_ramdisk"&&info.VendorRamdisks.Count==0))
                            ramdisks.Add(BootContentEvidence.ReadRamdisk(input,section,token));
                        else if(section.Name=="vendor_ramdisk")
                        {
                            // Fragments have their own bounded offsets; never concatenate or execute them.
                            foreach(var fragment in info.VendorRamdisks.Take(64))
                                ramdisks.Add(BootContentEvidence.ReadRamdisk(input,new BootSection("vendor_ramdisk:"+fragment.Name,
                                    checked(section.Offset+fragment.Offset),fragment.Size),token));
                            if(info.VendorRamdisks.Count>64)ramdisks.Add(new("vendor_ramdisk","fragment-limit",null,0,0,0,[],[]));
                        }
                    }
                }
            }
            catch(Exception e) when(e is InvalidDataException or NotSupportedException or OverflowException)
            {status="header-unavailable";sections.Clear();version=null;dtbo=null;kernel=null;ramdisks.Clear();}
            input.Position=0;
            if(input.Length!=row.Bytes||PipelinePaths.HashStream(input,token)!=pin)
                throw new InvalidDataException("Reference boot changed during observation.");
            result.Add(new(name,row.Bytes,pin,status,version,sections.AsReadOnly(),dtbo,
                kernel?.Release==null?"unknown":"banner-observed",kernel,ramdisks.AsReadOnly()));
        }
        return result.AsReadOnly();
    }
}
