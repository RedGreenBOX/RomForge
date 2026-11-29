using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record SuperReplacement(string Partition,string RawImage,string Sha256);
public sealed record SuperReplacementResult(string Partition,ulong Bytes,string Sha256,IReadOnlyList<uint> AffectedSlots);
public sealed record FixedSuperResult(string Output,long Bytes,string SourceSha256,string OutputSha256,
    string Status,bool FlashEnabled,IReadOnlyList<SuperReplacementResult> Replacements);

/// <summary>Experimental fixed-layout repack. Does not allocate extents, alter metadata or sign images.</summary>
public static class FixedSuperBuilder
{
    public static async Task<FixedSuperResult> BuildAsync(string source,string output,uint slot,long maxBytes,
        string expectedSourceSha256,IReadOnlyList<SuperReplacement> replacements,CancellationToken token=default)
    {
        if(maxBytes<=0||replacements.Count is <1 or >128)throw new ArgumentException("Invalid build limits.");
        source=Path.GetFullPath(source);output=Path.GetFullPath(output);
        if(Path.Exists(output))throw new IOException("Destination already exists.");
        byte[] expectedSource=Digest(expectedSourceSha256);
        RejectLink(source);
        await using var input=File.OpenRead(source);
        long length=input.Length;
        if(length<=0||length>maxBytes)throw new InvalidDataException("Super output size limit exceeded.");
        var geometry=SuperGeometryReader.Read(input);
        if(geometry.BackupUsed||geometry.MetadataSlotCount>8||geometry.MetadataMaxSize>16*1024*1024||slot>=geometry.MetadataSlotCount)
            throw new NotSupportedException("Unsupported or degraded super geometry.");
        // Require both geometry copies and both metadata copies to be identical. This is
        // intentionally stricter than liblp recovery; a damaged/in-progress image is not rebuilt.
        byte[] ga=new byte[52],gb=new byte[52];
        input.Position=4096;input.ReadExactly(ga);input.Position=8192;input.ReadExactly(gb);
        if(!ga.AsSpan().SequenceEqual(gb))throw new InvalidDataException("Geometry copies differ.");
        var slots=new List<SuperMetadata>();
        for(uint i=0;i<geometry.MetadataSlotCount;i++)
        {
            token.ThrowIfCancellationRequested();
            var m=SuperMetadataReader.Read(input,i);
            if(m.BackupUsed||m.Devices.Count!=1||m.Devices[0].SizeBytes!=(ulong)length||
                (m.Devices[0].Flags!=0)||m.Groups.Any(g=>g.Flags!=0))
                throw new NotSupportedException("Only healthy, single-device full RAW super with unflagged groups/devices.");
            if(!SuperBudgetPlanner.Analyze(m,new Dictionary<string,ulong>(),0).AggregateFits)
                throw new InvalidDataException("Invalid existing super budget.");
            long primary=12288L+(long)i*geometry.MetadataMaxSize;
            long backup=primary+(long)geometry.MetadataSlotCount*geometry.MetadataMaxSize;
            byte[] a=new byte[geometry.MetadataMaxSize],b=new byte[geometry.MetadataMaxSize];
            input.Position=primary;input.ReadExactly(a);input.Position=backup;input.ReadExactly(b);
            if(!a.AsSpan().SequenceEqual(b))throw new InvalidDataException("Metadata copies differ in slot "+i);
            slots.Add(m);
        }
        var selected=slots[(int)slot];
        var requested=new HashSet<string>(StringComparer.Ordinal);
        var jobs=new List<(SuperReplacement Replacement,SuperPartition Partition,byte[] Hash,uint[] Slots)>();
        foreach(var replacement in replacements)
        {
            token.ThrowIfCancellationRequested();
            // Restrict this first implementation to explicitly recognized OS partition names.
            if(!Regex.IsMatch(replacement.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",
                RegexOptions.CultureInvariant)||!requested.Add(replacement.Partition))
                throw new InvalidDataException("Unsupported or duplicate replacement partition.");
            var p=selected.Partitions.SingleOrDefault(x=>x.Name==replacement.Partition)
                ??throw new InvalidDataException("Partition absent: "+replacement.Partition);
            if(p.SizeBytes==0||p.Extents.Any(e=>e.Type!=0||e.DeviceIndex!=0||e.Sectors==0))
                throw new NotSupportedException("Replacement requires nonempty linear extents.");
            var affected=new List<uint>();
            foreach(var m in slots)
            foreach(var other in m.Partitions)
            {
                bool overlaps=other.Extents.Where(e=>e.Type==0).Any(e=>p.Extents.Any(f=>
                    e.Sectors>0&&e.TargetSector<f.TargetSector+f.Sectors&&f.TargetSector<e.TargetSector+e.Sectors));
                if(!overlaps)continue;
                if(other.Name!=p.Name||other.SizeBytes!=p.SizeBytes||!other.Extents.SequenceEqual(p.Extents))
                    throw new InvalidDataException("Conflicting cross-slot mapping: "+other.Name);
                affected.Add(m.Slot);
            }
            RejectLink(replacement.RawImage);
            jobs.Add((replacement,p,Digest(replacement.Sha256),affected.Distinct().Order().ToArray()));
        }
        string temp=output+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            byte[] buffer=new byte[1024*1024];
            var results=new List<SuperReplacementResult>();
            string outputHash;
            await using(var staging=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous))
            {
                created=true;
                using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    input.Position=0;long remaining=length;
                    while(remaining>0)
                    {
                        token.ThrowIfCancellationRequested();int n=(int)Math.Min(remaining,buffer.Length);
                        await input.ReadExactlyAsync(buffer.AsMemory(0,n),token);
                        hash.AppendData(buffer,0,n);await staging.WriteAsync(buffer.AsMemory(0,n),token);remaining-=n;
                    }
                    if(input.Length!=length||!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),expectedSource))
                        throw new InvalidDataException("Source super SHA-256 mismatch.");
                }
                foreach(var job in jobs)
                {
                    await using var replacement=File.OpenRead(job.Replacement.RawImage);
                    if((ulong)replacement.Length!=job.Partition.SizeBytes)
                        throw new InvalidDataException("Replacement must exactly match logical partition size.");
                    byte[] prefix=new byte[4];await replacement.ReadExactlyAsync(prefix,token);
                    if(prefix.AsSpan().SequenceEqual(new byte[]{0x3a,0xff,0x26,0xed}))
                        throw new InvalidDataException("Sparse replacement must be expanded first.");
                    replacement.Position=0;
                    using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    foreach(var e in job.Partition.Extents)
                    {
                        staging.Position=checked((long)(e.TargetSector*512));
                        ulong remaining=e.Sectors*512;
                        while(remaining>0)
                        {
                            token.ThrowIfCancellationRequested();int n=(int)Math.Min(remaining,(ulong)buffer.Length);
                            await replacement.ReadExactlyAsync(buffer.AsMemory(0,n),token);
                            h.AppendData(buffer,0,n);await staging.WriteAsync(buffer.AsMemory(0,n),token);remaining-=(uint)n;
                        }
                    }
                    if((ulong)replacement.Length!=job.Partition.SizeBytes||!CryptographicOperations.FixedTimeEquals(h.GetHashAndReset(),job.Hash))
                        throw new InvalidDataException("Replacement SHA-256 mismatch.");
                    using var readHash=SHA256.Create();
                    await using(var sink=new CryptoStream(Stream.Null,readHash,CryptoStreamMode.Write,leaveOpen:true))
                    {
                        await SuperPartitionExtractor.CopyAsync(staging,job.Partition,sink,token);
                        await sink.FlushFinalBlockAsync(token);
                    }
                    if(!CryptographicOperations.FixedTimeEquals(readHash.Hash!,job.Hash))throw new InvalidDataException("Replacement read-back mismatch.");
                    results.Add(new(job.Partition.Name,job.Partition.SizeBytes,Convert.ToHexStringLower(job.Hash),job.Slots));
                }
                // Exact metadata-region comparison, then reparse every output slot.
                long pos=0;byte[] compare=new byte[buffer.Length];
                input.Position=0;staging.Position=0;
                while(pos<geometry.MetadataRegionEnd)
                {
                    token.ThrowIfCancellationRequested();int n=(int)Math.Min(geometry.MetadataRegionEnd-pos,buffer.Length);
                    await input.ReadExactlyAsync(buffer.AsMemory(0,n),token);await staging.ReadExactlyAsync(compare.AsMemory(0,n),token);
                    if(!buffer.AsSpan(0,n).SequenceEqual(compare.AsSpan(0,n)))throw new InvalidDataException("Metadata changed.");
                    pos+=n;
                }
                foreach(var m in slots)if(SuperMetadataReader.Read(staging,m.Slot).BackupUsed)throw new InvalidDataException("Output metadata degraded.");
                if(staging.Length!=length)throw new InvalidDataException("Output length changed.");
                staging.Position=0;outputHash=Convert.ToHexStringLower(await SHA256.HashDataAsync(staging,token));
                staging.Flush(true);
            }
            token.ThrowIfCancellationRequested();File.Move(temp,output,false);created=false;
            return new(output,length,Convert.ToHexStringLower(expectedSource),outputHash,"EXPERIMENTAL_IMAGE",false,results.AsReadOnly());
        }
        finally{if(created)File.Delete(temp);}
    }
    private static byte[] Digest(string hex)
    {
        if(hex.Length!=64||!hex.All(Uri.IsHexDigit))throw new ArgumentException("Expected SHA-256 hex.");
        return Convert.FromHexString(hex);
    }
    private static void RejectLink(string file)
    {
        if((File.GetAttributes(file)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new InvalidDataException("Expected ordinary source file.");
    }
}
