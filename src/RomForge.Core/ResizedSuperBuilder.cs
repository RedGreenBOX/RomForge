using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record ResizedSuperResult(string Output,long Bytes,string Sha256,string Status,bool FlashEnabled,
    SuperAllocation Allocation,IReadOnlyDictionary<string,string> PartitionHashes);

/// <summary>Experimental full reallocation of an existing RAW Super with identical metadata slots.</summary>
public static class ResizedSuperBuilder
{
    public static async Task<ResizedSuperResult> BuildAsync(string source,string output,SuperBuildRecipe recipe,CancellationToken token=default)
    {
        source=Path.GetFullPath(source);output=Path.GetFullPath(output);
        if(Path.Exists(output))throw new IOException("Output already exists.");
        if(recipe.MaxBytes<=0||recipe.Replacements.Count is <1 or >128)throw new ArgumentException("Invalid build limits.");
        Ordinary(source);
        await using var input=File.OpenRead(source);
        long length=input.Length;
        if(length<=0||length>recipe.MaxBytes)throw new InvalidDataException("Source size exceeds limit.");
        var geo=SuperGeometryReader.Read(input);
        if(geo.BackupUsed||geo.MetadataSlotCount>8||geo.MetadataMaxSize>16*1024*1024||recipe.Slot>=geo.MetadataSlotCount)
            throw new NotSupportedException("Unsupported geometry.");
        byte[] prefix=new byte[12288];input.Position=0;input.ReadExactly(prefix);
        if(!prefix.AsSpan(4096,52).SequenceEqual(prefix.AsSpan(8192,52)))
            throw new InvalidDataException("Geometry copies differ.");
        var template=SuperMetadataReader.Read(input,recipe.Slot);
        if(template.BackupUsed||template.Devices.Count!=1||template.Devices[0].SizeBytes!=(ulong)length)
            throw new NotSupportedException("Healthy full single-device RAW super required.");
        // For now all slots must describe exactly the same layout. Do not overwrite a
        // distinct inactive-slot layout or pretend to preserve live snapshot state.
        byte[] reference=new byte[geo.MetadataMaxSize],copy=new byte[geo.MetadataMaxSize];
        input.Position=12288L+(long)recipe.Slot*geo.MetadataMaxSize;input.ReadExactly(reference);
        for(uint i=0;i<geo.MetadataSlotCount;i++)
        {
            token.ThrowIfCancellationRequested();
            var m=SuperMetadataReader.Read(input,i);
            if(m.BackupUsed)throw new InvalidDataException("Degraded metadata slot.");
            foreach(long offset in new[]{12288L+(long)i*geo.MetadataMaxSize,12288L+(long)(geo.MetadataSlotCount+i)*geo.MetadataMaxSize})
            {
                input.Position=offset;input.ReadExactly(copy);
                if(!copy.AsSpan().SequenceEqual(reference))throw new NotSupportedException("Distinct metadata slot layouts are not supported.");
            }
        }
        if(!SuperBudgetPlanner.Analyze(template,new Dictionary<string,ulong>(),0).AggregateFits)
            throw new InvalidDataException("Source super capacity invalid.");
        input.Position=0;
        string actual=Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token));
        if(actual!=SuperBuildRecipe.Digest(recipe.SourceSha256))throw new InvalidDataException("Source SHA-256 mismatch.");
        var replacements=new Dictionary<string,SuperReplacement>(StringComparer.Ordinal);
        var sizes=new Dictionary<string,ulong>(StringComparer.Ordinal);
        Span<byte> magic=stackalloc byte[4];
        foreach(var r in recipe.Replacements)
        {
            if(!Regex.IsMatch(r.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",RegexOptions.CultureInvariant)||
                !replacements.TryAdd(r.Partition,r))throw new InvalidDataException("Unsupported or duplicate replacement.");
            Ordinary(r.RawImage);
            using var f=File.OpenRead(r.RawImage);
            if(f.Length<512)throw new InvalidDataException("Empty or truncated replacement.");
            f.ReadExactly(magic);
            if(magic.SequenceEqual(new byte[]{0x3a,0xff,0x26,0xed}))throw new InvalidDataException("Expand sparse replacement first.");
            sizes.Add(r.Partition,(ulong)f.Length);
            _=SuperBuildRecipe.Digest(r.Sha256);
        }
        var allocation=SuperExtentAllocator.Allocate(template,sizes,recipe.ReserveBytes);
        byte[] metadata=SuperMetadataWriter.Encode(allocation.Metadata);
        var previous=template.Partitions.ToDictionary(p=>p.Name,StringComparer.Ordinal);
        var hashes=new SortedDictionary<string,string>(StringComparer.Ordinal);
        string temp=output+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;string finalHash;
        try
        {
            await using(var staging=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous))
            {
                created=true;staging.SetLength(length);
                await staging.WriteAsync(prefix,token);
                for(uint i=0;i<geo.MetadataSlotCount*2;i++)
                {
                    staging.Position=12288L+(long)i*geo.MetadataMaxSize;
                    await staging.WriteAsync(metadata,token);
                }
                byte[] buf=new byte[1024*1024];
                foreach(var p in allocation.Metadata.Partitions)
                {
                    token.ThrowIfCancellationRequested();
                    if(p.SizeBytes==0){hashes.Add(p.Name,Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>())));continue;}
                    staging.Position=checked((long)(p.Extents.Single().TargetSector*512));
                    using var hash=SHA256.Create();
                    await using(var sink=new CryptoStream(staging,hash,CryptoStreamMode.Write,leaveOpen:true))
                    {
                        if(replacements.TryGetValue(p.Name,out var replacement))
                        {
                            await using var f=File.OpenRead(replacement.RawImage);
                            if((ulong)f.Length!=p.SizeBytes)throw new InvalidDataException("Replacement changed size.");
                            ulong left=p.SizeBytes;
                            while(left>0)
                            {
                                token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,(ulong)buf.Length);
                                await f.ReadExactlyAsync(buf.AsMemory(0,n),token);
                                await sink.WriteAsync(buf.AsMemory(0,n),token);left-=(uint)n;
                            }
                            if(f.ReadByte()!=-1)throw new InvalidDataException("Replacement grew.");
                        }
                        else await SuperPartitionExtractor.CopyAsync(input,previous[p.Name],sink,token);
                        await sink.FlushFinalBlockAsync(token);
                    }
                    string digest=Convert.ToHexStringLower(hash.Hash!);
                    if(replacements.TryGetValue(p.Name,out var expected)&&digest!=SuperBuildRecipe.Digest(expected.Sha256))
                        throw new InvalidDataException("Replacement SHA-256 mismatch: "+p.Name);
                    using var verify=SHA256.Create();
                    await using(var readback=new CryptoStream(Stream.Null,verify,CryptoStreamMode.Write,leaveOpen:true))
                    {
                        await SuperPartitionExtractor.CopyAsync(staging,p,readback,token);
                        await readback.FlushFinalBlockAsync(token);
                    }
                    if(!CryptographicOperations.FixedTimeEquals(hash.Hash!,verify.Hash!))
                        throw new InvalidDataException("Output partition readback mismatch.");
                    hashes.Add(p.Name,digest);
                }
                for(uint i=0;i<geo.MetadataSlotCount;i++)
                {
                    var parsed=SuperMetadataReader.Read(staging,i);
                    if(parsed.BackupUsed||!SuperMetadataWriter.Encode(parsed).AsSpan().SequenceEqual(metadata))
                        throw new InvalidDataException("Output metadata differs.");
                }
                input.Position=0;
                if(Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token))!=actual||input.Length!=length)
                    throw new InvalidDataException("Source changed during build.");
                staging.Position=0;finalHash=Convert.ToHexStringLower(await SHA256.HashDataAsync(staging,token));
                staging.Flush(true);
            }
            token.ThrowIfCancellationRequested();File.Move(temp,output,false);created=false;
            return new(output,length,finalHash,"EXPERIMENTAL_IMAGE",false,allocation,hashes);
        }
        finally{if(created)File.Delete(temp);}
    }
    private static void Ordinary(string path)
    {
        if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new InvalidDataException("Expected ordinary input file.");
    }
}
