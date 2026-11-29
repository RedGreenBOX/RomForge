using System.Text.Json;
namespace RomForge.Core;

public sealed record FirmwareAvbPolicy(string DescriptorName,string Mode,string PublicKeySha256,
    string HashAlgorithm,string SignatureHashAlgorithm,string SaltHex,ulong RollbackIndex,long PartitionBytes,long MaxTreeBytes)
{
    internal AvbSigningRecipe Recipe(string sha,long bytes,long limit)
    {
        if(bytes<=0||limit<=0||PartitionBytes>limit)throw new InvalidDataException("AVB partition budget exceeded.");
        return new(1,Mode,DescriptorName,sha,PublicKeySha256,HashAlgorithm,SignatureHashAlgorithm,
            SaltHex,RollbackIndex,bytes,PartitionBytes,MaxTreeBytes);
    }
}
public sealed record FirmwareLogicalJob(string Partition,FirmwareAvbPolicy Signing);
public sealed record FirmwareBootJob(string Partition,string Source,string SourceSha256,string? Fragment,
    long MaxBytes,RamdiskEditRecipe Ramdisk,FirmwareAvbPolicy Signing);
public sealed record FirmwarePipelineRecipe(int SchemaVersion,string SourceSuper,PortPipelineRecipe Super,
    string PublicKeySha256,string SignatureHashAlgorithm,ulong VbmetaRollbackIndex,long MaxBootBytes,
    IReadOnlyList<FirmwareLogicalJob> LogicalSigning,IReadOnlyList<FirmwareBootJob> Boot)
{
    public static FirmwarePipelineRecipe ReadFile(string file)=>RecipeJson.Read<FirmwarePipelineRecipe>(file);
}
public sealed record FirmwareArtifact(string Partition,string File,long Bytes,string Sha256);
public sealed record FirmwarePipelineResult(string Directory,string Status,IReadOnlyList<FirmwareArtifact> Artifacts,
    IReadOnlyList<string> UnchangedLogicalPartitions,int VerifiedDescriptors,string PublicKeySha256,
    bool CompleteAvbChainVerified,bool MetadataRoundtripVerified,bool FlashEnabled);

/// <summary>Explicit selected-partition firmware assembly; no automatic full device compatibility or flash authorization.</summary>
public static class FirmwarePipeline
{
    internal static bool ValidDescriptorName(string partition,string name)
    {
        // AVB flags zero means the bootloader applies the slot suffix itself.
        string expected=partition.EndsWith("_a",StringComparison.Ordinal)||partition.EndsWith("_b",StringComparison.Ordinal)
            ?partition[..^2]:partition;
        return name==expected;
    }
    public static async Task<FirmwarePipelineResult> RunAsync(string output,string keyPem,FirmwarePipelineRecipe recipe,
        CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.Super==null||recipe.Super.Partitions==null||
            recipe.LogicalSigning==null||recipe.Boot==null||recipe.Boot.Count is <1 or >3||
            recipe.LogicalSigning.Count is <1 or >32||recipe.MaxBootBytes<=0||recipe.MaxBootBytes>8L*1024*1024*1024||
            !Path.IsPathFullyQualified(recipe.SourceSuper)||!Path.IsPathFullyQualified(keyPem))
            throw new InvalidDataException("Invalid firmware recipe.");
        string pin=SuperBuildRecipe.Digest(recipe.PublicKeySha256);
        if(AvbWriter.PublicKeyDigest(keyPem)!=pin)throw new InvalidDataException("Firmware key pin mismatch.");
        _=AvbHashTree.Algorithm(recipe.SignatureHashAlgorithm);
        var logical=new Dictionary<string,FirmwareAvbPolicy>(StringComparer.Ordinal);
        var descriptorNames=new HashSet<string>(StringComparer.Ordinal);
        void CheckPolicy(FirmwareAvbPolicy p,string partition,string mode)
        {
            if(p==null||p.Mode!=mode||!ValidDescriptorName(partition,p.DescriptorName)||
                SuperBuildRecipe.Digest(p.PublicKeySha256)!=pin||!descriptorNames.Add(p.DescriptorName)||
                p.PartitionBytes<=0||p.PartitionBytes%4096!=0)
                throw new InvalidDataException("Invalid, duplicate or mismatched AVB policy: "+partition);
        }
        foreach(var job in recipe.LogicalSigning)
        {
            CheckPolicy(job.Signing,job.Partition,"hashtree-footer");
            if(!logical.TryAdd(job.Partition,job.Signing))throw new InvalidDataException("Duplicate logical signing job.");
        }
        if(recipe.Super.Partitions.Count!=logical.Count||recipe.Super.Partitions.Any(j=>!logical.ContainsKey(j.Partition)))
            throw new InvalidDataException("Signing must cover every rebuilt logical partition.");
        var bootNames=new HashSet<string>(StringComparer.Ordinal);long reservedBoot=0;
        foreach(var job in recipe.Boot)
        {
            if(job.Partition is not ("boot" or "init_boot" or "vendor_boot")||!bootNames.Add(job.Partition)||
                !Path.IsPathFullyQualified(job.Source)||job.Ramdisk==null||job.MaxBytes<=0||
                job.MaxBytes>2L*1024*1024*1024)
                throw new InvalidDataException("Invalid boot job.");
            CheckPolicy(job.Signing,job.Partition,"hash-footer");
            if(job.Signing.PartitionBytes>recipe.MaxBootBytes-reservedBoot||job.MaxBytes>job.Signing.PartitionBytes)
                throw new InvalidDataException("Boot budget exceeded.");
            reservedBoot+=job.Signing.PartitionBytes;
            if(PipelinePaths.Hash(job.Source,token)!=SuperBuildRecipe.Digest(job.SourceSha256))
                throw new InvalidDataException("Boot source digest mismatch.");
        }
        var dirs=recipe.Super.Partitions.Select(j=>j.Workspace).ToArray();
        output=PipelinePaths.NewDirectory(output,dirs);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        string phase="super";
        try
        {
            var super=await PortPipelineExecutor.RunAsync(recipe.SourceSuper,Path.Combine(stage,"super"),
                recipe.Super,token,logical,keyPem);
            var artifacts=new List<FirmwareArtifact>{new("super","super/super.img",super.SuperBytes,super.SuperSha256)};
            var sources=new List<AvbDescriptorSource>();
            foreach(var part in super.Partitions)
            {
                if(part.Signing==null||part.SignedImage==null)throw new InvalidDataException("Missing logical signing result.");
                sources.Add(new(logical[part.Partition].DescriptorName,Path.Combine(stage,"super",part.SignedImage),
                    part.Signing.OutputSha256,logical[part.Partition].PartitionBytes));
            }
            string bootDir=Directory.CreateDirectory(Path.Combine(stage,"boot")).FullName;
            foreach(var job in recipe.Boot)
            {
                token.ThrowIfCancellationRequested();phase=job.Partition+":extract";
                string jobDir=Directory.CreateDirectory(Path.Combine(bootDir,job.Partition)).FullName;
                BootImageInfo info;
                using(var f=File.OpenRead(job.Source))info=BootImageReader.Read(f);
                bool vendor=job.Partition=="vendor_boot";
                if(info.Format!=(vendor?"vendor_boot":"boot")||
                    (job.Partition=="init_boot"&&info.Sections.Any(s=>s.Name=="kernel"))||
                    (job.Partition=="boot"&&!info.Sections.Any(s=>s.Name=="kernel"))||
                    (vendor&&info.Version==4&&string.IsNullOrEmpty(job.Fragment))||
                    ((!vendor||info.Version!=4)&&job.Fragment!=null))
                    throw new InvalidDataException("Boot partition type or fragment mismatch.");
                string section=vendor?(info.Version==4?"fragment:"+job.Fragment:"vendor_ramdisk"):"ramdisk";
                string ramdisk=Path.Combine(jobDir,"original-ramdisk.bin"),patched=Path.Combine(jobDir,"patched-ramdisk.bin");
                var extracted=BootRepacker.Extract(job.Source,section,ramdisk,RamdiskEngine.Maximum,token);
                if(extracted.Sha256!=SuperBuildRecipe.Digest(job.Ramdisk.SourceSha256))
                    throw new InvalidDataException("Extracted ramdisk digest mismatch.");
                phase=job.Partition+":ramdisk";
                var edited=RamdiskEngine.Repack(ramdisk,patched,job.Ramdisk,token);
                phase=job.Partition+":repack";
                string raw=Path.Combine(jobDir,"unsigned.img");
                var rebuilt=BootRepacker.Repack(job.Source,patched,raw,
                    new(1,job.SourceSha256,edited.Sha256,job.Fragment,job.MaxBytes,job.Ramdisk.MaxDecodedBytes),token);
                phase=job.Partition+":avb";
                string relative=job.Partition+".img",signed=Path.Combine(stage,relative);
                var result=AvbWriter.Build(raw,signed,keyPem,job.Signing.Recipe(rebuilt.Sha256,rebuilt.Bytes,recipe.MaxBootBytes),token);
                artifacts.Add(new(job.Partition,relative,result.OutputBytes,result.OutputSha256));
                sources.Add(new(job.Signing.DescriptorName,signed,result.OutputSha256,job.Signing.PartitionBytes));
            }
            phase="aggregate-vbmeta";
            var aggregate=AvbAggregateWriter.Build(sources,Path.Combine(stage,"vbmeta.img"),keyPem,pin,
                recipe.SignatureHashAlgorithm,recipe.VbmetaRollbackIndex,token);
            artifacts.Add(new("vbmeta","vbmeta.img",new FileInfo(Path.Combine(stage,"vbmeta.img")).Length,aggregate.Sha256));
            var unchanged=new List<string>();
            using(var f=File.OpenRead(Path.Combine(stage,"super","super.img")))
                unchanged.AddRange(SuperMetadataReader.Read(f,recipe.Super.Slot).Partitions
                    .Where(p=>p.SizeBytes!=0&&!logical.ContainsKey(p.Name)).Select(p=>p.Name));
            phase="manifest";
            foreach(var artifact in artifacts)
                if(PipelinePaths.Hash(Path.Combine(stage,artifact.File),token)!=artifact.Sha256)
                    throw new InvalidDataException("Final artifact digest mismatch.");
            var final=new FirmwarePipelineResult(output,"EXPERIMENTAL_SELECTED_PARTITIONS",artifacts.AsReadOnly(),
                unchanged.AsReadOnly(),aggregate.Descriptors,pin,false,false,false);
            using(var f=File.Create(Path.Combine(stage,"firmware-manifest.json")))JsonSerializer.Serialize(f,final,RecipeJson.Options);
            using(var f=File.Create(Path.Combine(stage,"avb-verification.json")))
                JsonSerializer.Serialize(f,aggregate with{Output="vbmeta.img"},RecipeJson.Options);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return final;
        }
        catch(Exception e) when(e is not OperationCanceledException)
        {throw new InvalidOperationException("Firmware pipeline stopped at "+phase+": "+e.Message,e);}
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
