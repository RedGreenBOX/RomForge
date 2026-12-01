using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record SuperPartitionDigest(ulong Bytes,string Sha256);
public sealed record SuperImageDigest(string Path,string Format,SuperMetadata Metadata,SortedDictionary<string,SuperPartitionDigest> Partitions);
public sealed record SuperDifference(string Name,SuperPartitionDigest? Stock,SuperPartitionDigest? Rebuilt);
public sealed record SuperComparison(int SchemaVersion,uint Slot,bool Matches,bool MetadataMatches,SuperImageDigest Stock,SuperImageDigest Rebuilt,IReadOnlyList<SuperDifference> Differences);
public sealed record SuperExtraction(string Directory,int Count,long Bytes,IReadOnlyList<string> Partitions);

public static class SuperImageOperations
{
    public static async Task<T> WithRawAsync<T>(string source,long maxBytes,Func<Stream,ImageKind,Task<T>> operation,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(maxBytes<=0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        source=Path.GetFullPath(source);ImageWorkspace.Ordinary(source);
        await using var sourceStream=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
        byte[] prefix=new byte[12288];
        int count=await sourceStream.ReadAtLeastAsync(prefix.AsMemory(),prefix.Length,false,token);
        var kind=ImageProbe.Identify(prefix.AsSpan(0,count));
        sourceStream.Position=0;
        if(kind==ImageKind.Super)
        {
            if(sourceStream.Length>maxBytes)throw new InvalidDataException("Super exceeds byte limit.");
            return await operation(sourceStream,kind);
        }
        if(kind!=ImageKind.Sparse)throw new InvalidDataException("Expected RAW or Sparse Super.");
        var work=Directory.CreateTempSubdirectory("romforge-super-");
        try
        {
            var raw=Path.Combine(work.FullName,"super.raw.img");
            long limit=Math.Min(maxBytes,new DriveInfo(Path.GetPathRoot(work.FullName)!).AvailableFreeSpace);
            // The same open handle used for identification supplies the expansion.
            using(var expanded=new FileStream(raw,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.SequentialScan))
            {
                SparseConverter.Expand(sourceStream,expanded,limit,token);
                expanded.Flush(true);
            }
            await using var image=File.OpenRead(raw);
            return await operation(image,kind);
        }
        finally{work.Delete(recursive:true);}
    }
    public static Task<SuperMetadata> InspectAsync(string source,uint slot,long maxBytes,CancellationToken token=default)=>
        WithRawAsync(source,maxBytes,(image,_)=>Task.FromResult(SuperMetadataReader.Read(image,slot)),token);
    public static Task<SuperExtraction> ExtractAsync(string source,string output,uint slot,IReadOnlyList<string> names,long maxBytes,CancellationToken token=default)=>
        WithRawAsync(source,maxBytes,async (image,_) =>
        {
            string destination=PipelinePaths.NewDirectory(output);
            var metadata=SuperMetadataReader.Read(image,slot);
            var available=metadata.Partitions.ToDictionary(p=>p.Name,StringComparer.Ordinal);
            if(names.Count is <1 or >128)throw new ArgumentException("Select 1–128 partitions.");
            var selected=new List<SuperPartition>();
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total=0;
            foreach(string name in names)
            {
                token.ThrowIfCancellationRequested();
                if(!available.TryGetValue(name,out var partition)||!seen.Add(name))
                    throw new InvalidDataException("Unknown or duplicate partition: "+name);
                ImageWorkspace.ValidatePath("/"+name+".img");
                if(partition.SizeBytes>(ulong)(maxBytes-total))throw new InvalidDataException("Extraction limit exceeded.");
                total+=(long)partition.SizeBytes;selected.Add(partition);
            }
            string stage=destination+"."+Guid.NewGuid().ToString("N")+".partial";
            Directory.CreateDirectory(stage);
            try
            {
                foreach(var partition in selected)
                {
                    token.ThrowIfCancellationRequested();
                    await using var file=new FileStream(Path.Combine(stage,partition.Name+".img"),FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous);
                    await SuperPartitionExtractor.CopyAsync(image,partition,file,token);
                }
                token.ThrowIfCancellationRequested();Directory.Move(stage,destination);
                return new SuperExtraction(destination,selected.Count,total,names.ToArray());
            }
            finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
        },token);
    public static async Task<SuperComparison> CompareAsync(string stock,string rebuilt,uint slot,long maxBytes,CancellationToken token=default)
    {
        var before=await ReadImage(stock,slot,maxBytes,token);var after=await ReadImage(rebuilt,slot,maxBytes,token);
        var differences=before.Partitions.Keys.Union(after.Partitions.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(name=>new SuperDifference(name,before.Partitions.GetValueOrDefault(name),after.Partitions.GetValueOrDefault(name)))
            .Where(p=>p.Stock!=p.Rebuilt).ToArray();
        bool metadataMatches=ComparableMetadata(before.Metadata)==ComparableMetadata(after.Metadata);
        return new(2,slot,metadataMatches&&differences.Length==0,metadataMatches,before,after,differences);
    }
    private static Task<SuperImageDigest> ReadImage(string path,uint slot,long maxBytes,CancellationToken token)=>
        WithRawAsync(path,maxBytes,async (stream,kind)=>
        {
            var metadata=SuperMetadataReader.Read(stream,slot);
            if(metadata.Partitions.Count==0)throw new InvalidDataException("No dynamic partitions.");
            var partitions=new SortedDictionary<string,SuperPartitionDigest>(StringComparer.Ordinal);
            foreach(var partition in metadata.Partitions)
            {
                using var hash=SHA256.Create();
                await using var output=new CryptoStream(Stream.Null,hash,CryptoStreamMode.Write,true);
                await SuperPartitionExtractor.CopyAsync(stream,partition,output,token);
                await output.FlushFinalBlockAsync(token);
                partitions.Add(partition.Name,new(partition.SizeBytes,Convert.ToHexStringLower(hash.Hash!)));
            }
            return new SuperImageDigest(Path.GetFullPath(path),kind==ImageKind.Super?"raw":"sparse",metadata,partitions);
        },token);
    private static string ComparableMetadata(SuperMetadata metadata)=>JsonSerializer.Serialize(metadata with
    {BackupUsed=false,Geometry=metadata.Geometry with{BackupUsed=false}});
}
