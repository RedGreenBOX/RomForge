using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RomForge.Core;

internal static class RealImageChecks
{
    internal sealed record Recipe(int SchemaVersion,string Source,string Sha256,string Kind,
        long MaxInputBytes,long MaxLogicalBytes,long MaxHashBytes=0,uint Slot=0,
        string? Partition=null,string? PartitionSha256=null);
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true,MaxDepth=16};
    static string Digest(string? value)
    {
        if(value==null||value.Length!=64||!value.All(Uri.IsHexDigit))throw new InvalidDataException("Expected SHA-256 pin.");
        return value.ToLowerInvariant();
    }
    static void CheckParents(string path)
    {
        for(var directory=Directory.GetParent(path);directory!=null;directory=directory.Parent)
            if((directory.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Linked parent directory.");
    }
    static void CheckFile(string path)
    {
        if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new InvalidDataException("Expected ordinary file.");
        CheckParents(path);
    }
    static string Hash(Stream input,long bytes,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[1024*1024];
        while(bytes>0)
        {
            token.ThrowIfCancellationRequested();
            int n=(int)Math.Min(bytes,buffer.Length);
            input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);bytes-=n;
        }
        token.ThrowIfCancellationRequested();
        if(input.ReadByte()!=-1)throw new InvalidDataException("Input grew during hashing.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    internal static async Task RunFile(string recipePath,string reportPath,CancellationToken token)
    {
        recipePath=Path.GetFullPath(recipePath);reportPath=Path.GetFullPath(reportPath);
        CheckFile(recipePath);CheckParents(reportPath);
        using var config=File.OpenRead(recipePath);
        if(config.Length>64*1024)throw new InvalidDataException("Real image recipe too large.");
        var recipe=await JsonSerializer.DeserializeAsync<Recipe>(config,Json,token)??throw new InvalidDataException("Missing recipe.");
        if(!Path.IsPathFullyQualified(recipe.Source))throw new InvalidDataException("Absolute image path required.");
        if(Path.Exists(reportPath))throw new IOException("Report exists.");
        object result=await Inspect(recipe,token);
        token.ThrowIfCancellationRequested();
        string stage=reportPath+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            await using(var output=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;await JsonSerializer.SerializeAsync(output,result,Json,token);}
            token.ThrowIfCancellationRequested();File.Move(stage,reportPath,false);created=false;
        }
        finally{if(created)File.Delete(stage);}
        Console.WriteLine("Local image verification completed. See JSON report.");
    }
    internal static async Task<object> Inspect(Recipe recipe,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const long max=1024L*1024*1024*1024;
        if(recipe.SchemaVersion!=1||recipe.Kind is not ("ext4" or "erofs" or "sparse" or "super" or "payload" or "avb")||
            recipe.MaxInputBytes is <=0 or >max||recipe.MaxLogicalBytes is <=0 or >max||
            recipe.MaxHashBytes<0||recipe.MaxHashBytes>recipe.MaxLogicalBytes||
            (recipe.Partition!=null&&recipe.Kind is not ("super" or "payload"))||
            (recipe.Partition==null)!=(recipe.PartitionSha256==null))
            throw new InvalidDataException("Invalid real image recipe.");
        string expected=Digest(recipe.Sha256);
        string? partitionPin=recipe.PartitionSha256==null?null:Digest(recipe.PartitionSha256);
        if(recipe.Partition!=null&&(recipe.Partition.Length is <1 or >128||!recipe.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')))
            throw new InvalidDataException("Invalid partition name.");
        string source=Path.GetFullPath(recipe.Source);
        CheckFile(source);
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.RandomAccess);
        long length=input.Length;
        if(length<=0||length>recipe.MaxInputBytes)throw new InvalidDataException("Input exceeds budget.");
        var timer=Stopwatch.StartNew();
        if(Hash(input,length,token)!=expected)throw new InvalidDataException("Source SHA-256 mismatch.");
        input.Position=0;
        byte[] prefix=new byte[12288];
        int n=input.ReadAtLeast(prefix,prefix.Length,false);
        var physicalKind=ImageProbe.Identify(prefix.AsSpan(0,n));input.Position=0;
        using var sparse=physicalKind==ImageKind.Sparse?SparseImageStream.Open(input,recipe.MaxLogicalBytes,token,leaveOpen:true):null;
        Stream view=sparse??(Stream)input;
        long logical=view.Length;
        if(logical>recipe.MaxLogicalBytes)throw new InvalidDataException("Logical image exceeds budget.");
        object evidence;
        switch(recipe.Kind)
        {
            case "sparse":
                if(sparse==null)throw new InvalidDataException("Expected sparse image.");
                evidence=new{crc32=sparse.Crc32.ToString("x8"),logicalSha256=Hash(view,logical,token),status="decoded"};
                break;
            case "ext4": case "erofs":
                var reader=new VirtualImageReader(view);
                if(reader.Format!=(recipe.Kind=="ext4"?"EXT":"EROFS"))throw new InvalidDataException("Unexpected filesystem.");
                var inventory=reader.Inventory(recipe.MaxHashBytes,token);
                evidence=new{inventory.TraversalComplete,inventory.HashedBytes,entries=inventory.Entries.Count,
                    statuses=inventory.Entries.GroupBy(e=>e.ContentStatus).ToDictionary(g=>g.Key,g=>g.Count()),
                    status=inventory.TraversalComplete&&inventory.Entries.All(e=>e.ContentStatus is "directory" or "hashed")
                        ?"all-supported-content-hashed":"partial-evidence"};
                break;
            case "super":
                var meta=SuperMetadataReader.Read(view,recipe.Slot);
                string? partitionHash=null;ulong? partitionBytes=null;
                if(recipe.Partition!=null)
                {
                    var partition=meta.Partitions.SingleOrDefault(p=>p.Name==recipe.Partition)??throw new InvalidDataException("Partition missing.");
                    if(partition.SizeBytes>(ulong)recipe.MaxHashBytes)throw new InvalidDataException("Partition exceeds hash budget.");
                    using var sha=SHA256.Create();
                    using(var sink=new CryptoStream(Stream.Null,sha,CryptoStreamMode.Write,true))
                    {await SuperPartitionExtractor.CopyAsync(view,partition,sink,token);sink.FlushFinalBlock();}
                    partitionHash=Convert.ToHexStringLower(sha.Hash!);partitionBytes=partition.SizeBytes;
                    if(partitionHash!=partitionPin)throw new InvalidDataException("Independent partition digest mismatch.");
                }
                evidence=new{meta.Slot,meta.BackupUsed,partitions=meta.Partitions.Count,partitionHash,partitionBytes,
                    status=partitionHash==null?"inventory-only":"partition-digest-matches"};
                break;
            case "payload":
                if(sparse!=null||physicalKind!=ImageKind.Payload)throw new InvalidDataException("Expected raw OTA payload.");
                var ota=PayloadReader.Read(input,token:token);
                string? otaHash=null;long? otaBytes=null;
                if(recipe.Partition!=null)
                {
                    var temp=Directory.CreateTempSubdirectory("romforge-real-payload-");
                    try
                    {
                        input.Position=0;
                        using var output=new FileStream(Path.Combine(temp.FullName,"partition.img"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.DeleteOnClose);
                        var extracted=PayloadReader.Extract(input,output,recipe.Partition,recipe.MaxHashBytes,token);
                        otaHash=Digest(extracted.Sha256);otaBytes=extracted.Bytes;
                        if(otaHash!=partitionPin)throw new InvalidDataException("Independent partition digest mismatch.");
                    }
                    finally{temp.Delete(true);}
                }
                evidence=new{ota.Version,ota.MinorVersion,ota.PartialUpdate,partitions=ota.Partitions.Count,partitionHash=otaHash,partitionBytes=otaBytes,
                    status=otaHash==null?"inventory-only":"partition-digest-matches",oemSignatureVerified=false};
                break;
            case "avb":
                var avb=AvbInspector.Read(view,token);
                evidence=new{avb.Algorithm,avb.DigestStatus,avb.SignatureStatus,descriptors=avb.Descriptors.Count,status="inventory-only"};
                break;
            default:throw new InvalidDataException("Unknown image kind.");
        }
        input.Position=0;
        if(Hash(input,length,token)!=expected||input.Length!=length)throw new InvalidDataException("Source changed during inspection.");
        timer.Stop();
        return new{schemaVersion=1,recipe.Kind,physicalKind=physicalKind.ToString(),sourceSha256=expected,inputBytes=length,
            logicalBytes=logical,elapsedMilliseconds=timer.Elapsed.TotalMilliseconds,evidence,flashEnabled=false};
    }
    internal static async Task Smoke()
    {
        var temp=Directory.CreateTempSubdirectory("romforge-real-harness-");
        try
        {
            byte[] raw=new byte[4096];new Random(44).NextBytes(raw);
            byte[] payload=PayloadExtractionChecks.Fixture(0,raw,raw);
            string source=Path.Combine(temp.FullName,"payload.bin");
            File.WriteAllBytes(source,payload);
            string pin=Convert.ToHexStringLower(SHA256.HashData(payload)),rawPin=Convert.ToHexStringLower(SHA256.HashData(raw));
            var recipe=new Recipe(1,source,pin,"payload",65536,65536,4096,0,"system",rawPin);
            string config=Path.Combine(temp.FullName,"recipe.json"),report=Path.Combine(temp.FullName,"report.json");
            File.WriteAllText(config,JsonSerializer.Serialize(recipe,Json));
            await RunFile(config,report,default);
            using var result=JsonDocument.Parse(File.ReadAllText(report));
            if(result.RootElement.GetProperty("evidence").GetProperty("status").GetString()!="partition-digest-matches"||
                result.RootElement.GetProperty("flashEnabled").GetBoolean()||File.ReadAllText(report).Contains(source,StringComparison.Ordinal))
                throw new Exception("Local report mismatch.");
            async Task Reject(Recipe bad)
            {try{await Inspect(bad,default);}catch(InvalidDataException){return;}throw new Exception("Invalid real image recipe accepted.");}
            await Inspect(recipe with{Sha256=pin.ToUpperInvariant(),PartitionSha256=rawPin.ToUpperInvariant()},default);
            await Reject(recipe with{Sha256=new string('0',64)});
            await Reject(recipe with{PartitionSha256=new string('0',64)});
            await Reject(recipe with{MaxInputBytes=1});
            if(!File.ReadAllBytes(source).SequenceEqual(payload))throw new Exception("Source modified.");
        }
        finally{temp.Delete(true);}
    }
}
