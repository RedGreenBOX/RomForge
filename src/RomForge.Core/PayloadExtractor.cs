using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;
namespace RomForge.Core;

public sealed record PayloadExtractionResult(string Partition,long Bytes,string Sha256,int Operations);

public static partial class PayloadReader
{
    private readonly record struct Extent(ulong Start,ulong Count);
    private sealed record Operation(ulong Type,ulong Offset,ulong Length,byte[]? Hash,List<Extent> Extents);
    private sealed record Partition(string Name,ulong Size,byte[] Hash,List<Operation> Operations,bool OldInfo);
    private const int MaxBlob=64*1024*1024;
    // Strict full OTA subset; verified content hashes, not OEM signature authentication.
    // The caller owns the seekable stable input. Failed outputs must be discarded.
    public static PayloadExtractionResult Extract(Stream input,Stream output,string partition,long maxOutputBytes,
        CancellationToken token=default)
    {
        if(ReferenceEquals(input,output)||!output.CanRead||!output.CanWrite||!output.CanSeek||
            output.Position!=0||output.Length!=0||maxOutputBytes<0)
            throw new ArgumentException("Empty, seekable read/write output required.");
        token.ThrowIfCancellationRequested();
        var (version,dataOffset,manifest)=ReadMetadata(input,64*1024*1024,token);
        var inventory=ParseInventory(version,dataOffset,manifest,token);
        if(inventory.MinorVersion!=0||inventory.PartialUpdate)
            throw new NotSupportedException("Only full non-partial OTA payloads are supported.");
        if(inventory.BlockSize>1024*1024) throw new InvalidDataException("Unsupported block size.");
        var r=new Wire(manifest);Partition? selected=null;
        ulong? signaturesOffset=null,signaturesSize=null;
        while(r.Next(out int f,out int w))
        {
            token.ThrowIfCancellationRequested();
            if(f==4&&w==0){if(signaturesOffset.HasValue)throw new InvalidDataException("Duplicate signature offset.");signaturesOffset=r.Varint();}
            else if(f==5&&w==0){if(signaturesSize.HasValue)throw new InvalidDataException("Duplicate signature size.");signaturesSize=r.Varint();}
            else if(f==13&&w==2)
            {
                var bytes=r.Bytes();var nameReader=new Wire(bytes);string? name=null;
                while(nameReader.Next(out int pf,out int pw))
                {
                    token.ThrowIfCancellationRequested();
                    if(pf==1&&pw==2)name=PartitionName(nameReader.Bytes());
                    else nameReader.Skip(pw);
                }
                if(name==partition) selected=ParsePartition(bytes,token);
            }
            else r.Skip(w);
        }
        var part=selected??throw new InvalidDataException("Requested partition not found.");
        ulong dataLimit=(ulong)(input.Length-inventory.DataOffset);
        if(signaturesOffset.HasValue!=signaturesSize.HasValue) throw new InvalidDataException("Incomplete signature range.");
        if(signaturesOffset is ulong so && signaturesSize is ulong ss)
        {
            if(so>dataLimit||ss>dataLimit-so)throw new InvalidDataException("Invalid signature range.");
            dataLimit=so;
        }
        if(part.OldInfo||part.Size==0||part.Size>(ulong)maxOutputBytes||part.Size%inventory.BlockSize!=0)
            throw new InvalidDataException("Invalid or unsupported target partition size/base.");
        // Require nonoverlapping, complete block coverage. Generated verity/FEC gaps are
        // deliberately unsupported rather than returning a plausible but invalid image.
        var ranges=new List<(ulong Start,ulong End)>();
        ulong blockCount=part.Size/inventory.BlockSize;
        foreach(var op in part.Operations)
        {
            token.ThrowIfCancellationRequested();
            if(op.Type is not (0 or 1 or 6 or 8))throw new NotSupportedException($"Unsupported OTA operation {op.Type}.");
            if(op.Type==6)
            {if(op.Length!=0||op.Hash is {Length:>0})throw new InvalidDataException("ZERO contains data.");}
            else if(op.Length==0||op.Length>MaxBlob||op.Offset>dataLimit||op.Length>dataLimit-op.Offset||op.Hash?.Length!=32)
                throw new InvalidDataException("Invalid operation data range or missing SHA-256.");
            ulong total=0;
            foreach(var e in op.Extents)
            {
                token.ThrowIfCancellationRequested();
                if(e.Count==0||e.Start>=blockCount||e.Count>blockCount-e.Start||e.Count>blockCount-total)
                    throw new InvalidDataException("Invalid destination extent.");
                total+=e.Count;ranges.Add((e.Start,e.Start+e.Count));
            }
            if(total==0)throw new InvalidDataException("Missing destination extents.");
            if(op.Type==0 && (op.Length>total*inventory.BlockSize||total*inventory.BlockSize-op.Length>=inventory.BlockSize))
                throw new InvalidDataException("RAW operation length mismatch.");
        }
        ulong cursor=0;
        foreach(var range in ranges.OrderBy(x=>x.Start))
        {token.ThrowIfCancellationRequested();if(range.Start!=cursor)throw new InvalidDataException("Overlapping or uncovered destination blocks.");cursor=range.End;}
        if(cursor!=blockCount)throw new InvalidDataException("Incomplete destination coverage.");
        token.ThrowIfCancellationRequested();
        output.SetLength((long)part.Size);
        const int bufferSize=1024*1024;
        var buffer=ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
        foreach(var op in part.Operations)
        {
            token.ThrowIfCancellationRequested();
            if(op.Type==6) continue; // Newly extended empty file/stream has zeroed contents.
            input.Position=checked(inventory.DataOffset+(long)op.Offset);
            if(op.Type==0)
            {
                // Raw operations need no decompressor or full blob allocation.
                // Verify the exact unpadded source bytes; caller discards output on failure.
                using var rawHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                ulong remainingRaw=op.Length;
                foreach(var extent in op.Extents)
                {
                    output.Position=checked((long)(extent.Start*inventory.BlockSize));
                    ulong remaining=extent.Count*inventory.BlockSize;
                    while(remaining>0)
                    {
                        token.ThrowIfCancellationRequested();
                        int n=(int)Math.Min((ulong)bufferSize,remaining);
                        int read=(int)Math.Min((ulong)n,remainingRaw);
                        if(read>0)
                        {
                            input.ReadExactly(buffer.AsSpan(0,read));
                            rawHash.AppendData(buffer,0,read);remainingRaw-=(uint)read;
                        }
                        if(read<n)buffer.AsSpan(read,n-read).Clear();
                        output.Write(buffer,0,n);remaining-=(uint)n;
                    }
                }
                if(remainingRaw!=0||!CryptographicOperations.FixedTimeEquals(rawHash.GetHashAndReset(),op.Hash!))
                    throw new InvalidDataException("Operation SHA-256 mismatch.");
                continue;
            }
            // Verify compressed bytes before decoding through a bounded window.
            // Input must remain stable throughout both passes.
            using var compressed=new BoundedInputStream(input,input.Position,(long)op.Length,token);
            using var blobHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long left=(long)op.Length;
            while(left>0)
            {
                token.ThrowIfCancellationRequested();
                int n=(int)Math.Min(bufferSize,left);
                compressed.ReadExactly(buffer.AsSpan(0,n));
                blobHash.AppendData(buffer,0,n);left-=n;
            }
            if(!CryptographicOperations.FixedTimeEquals(blobHash.GetHashAndReset(),op.Hash!))
                throw new InvalidDataException("Operation SHA-256 mismatch.");
            compressed.Position=0;
            using Stream decoded=op.Type switch
            {
                1=>BZip2Stream.Create(compressed,SharpCompress.Compressors.CompressionMode.Decompress,false),
                8=>new XZStream(compressed),
                _=>throw new NotSupportedException()
            };
            ulong padding=0;bool eof=false;
            foreach(var e in op.Extents)
            {
                output.Position=checked((long)(e.Start*inventory.BlockSize));
                ulong remaining=e.Count*inventory.BlockSize;
                while(remaining>0)
                {
                    token.ThrowIfCancellationRequested();
                    int n=(int)Math.Min((ulong)bufferSize,remaining);
                    int read=eof?0:decoded.ReadAtLeast(buffer.AsSpan(0,n),n,false);
                    if(read<n)
                    {
                        eof=true;padding+=(uint)(n-read);
                        if(padding>=inventory.BlockSize)throw new InvalidDataException("Decoded operation too short.");
                        buffer.AsSpan(read,n-read).Clear();
                    }
                    output.Write(buffer,0,n);remaining-=(uint)n;
                }
            }
            if(!eof&&decoded.ReadByte()!=-1)throw new InvalidDataException("Decoded operation too large.");
        }
        output.Position=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count;
        long remainingOutput=(long)part.Size;
        while(remainingOutput>0)
        {
            token.ThrowIfCancellationRequested();
            count=(int)Math.Min(bufferSize,remainingOutput);
            output.ReadExactly(buffer.AsSpan(0,count));
            hash.AppendData(buffer,0,count);remainingOutput-=count;
        }
        if(output.Length!=(long)part.Size)throw new InvalidDataException("Partition output size changed.");
        token.ThrowIfCancellationRequested();
        var digest=hash.GetHashAndReset();
        if(!CryptographicOperations.FixedTimeEquals(digest,part.Hash))throw new InvalidDataException("Partition SHA-256 mismatch.");
        return new(part.Name,(long)part.Size,Convert.ToHexString(digest),part.Operations.Count);
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    public static PayloadExtractionResult ExtractFile(string source,string destination,string partition,long maxOutputBytes,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();ImageWorkspace.Ordinary(source);
        destination=PipelinePaths.NewDirectory(destination);
        string temp=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            PayloadExtractionResult result;
            using(var input=File.OpenRead(source))
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {created=true;result=Extract(input,output,partition,maxOutputBytes,token);output.Flush(true);}
            token.ThrowIfCancellationRequested();File.Move(temp,destination,false);created=false;return result;
        }
        finally{if(created)File.Delete(temp);}
    }
    private static Partition ParsePartition(ReadOnlySpan<byte> bytes,CancellationToken token)
    {
        var r=new Wire(bytes);string? name=null;ulong? size=null;byte[]? hash=null;bool old=false;
        var ops=new List<Operation>();int extentCount=0;bool seenInfo=false;
        while(r.Next(out int f,out int w))
        {
            token.ThrowIfCancellationRequested();
            if(f==1&&w==2){if(name!=null)throw new InvalidDataException("Duplicate partition name.");name=PartitionName(r.Bytes());}
            else if(f==6&&w==2){old=true;r.Bytes();}
            else if(f==7&&w==2)
            {
                if(seenInfo)throw new InvalidDataException("Duplicate partition info.");seenInfo=true;
                var i=new Wire(r.Bytes());
                while(i.Next(out int fi,out int wi))
                {token.ThrowIfCancellationRequested();if(fi==1&&wi==0){if(size.HasValue)throw new InvalidDataException("Duplicate partition size.");size=i.Varint();}else if(fi==2&&wi==2){if(hash!=null)throw new InvalidDataException("Duplicate partition hash.");hash=ReadDigest(ref i);}else i.Skip(wi);}
            }
            else if(f==8&&w==2)
            {
                if(ops.Count>=262144)throw new InvalidDataException("Payload operation count limit exceeded.");
                ops.Add(ParseOperation(r.Bytes(),token,ref extentCount));
            }
            else r.Skip(w);
        }
        if(name==null||size==null||hash?.Length!=32||ops.Count==0)throw new InvalidDataException("Incomplete partition information.");
        return new(name,size.Value,hash,ops,old);
    }
    private static Operation ParseOperation(ReadOnlySpan<byte> bytes,CancellationToken token,ref int extentCount)
    {
        var r=new Wire(bytes);ulong? type=null;ulong offset=0,length=0;bool seenOffset=false,seenLength=false;byte[]? hash=null;var extents=new List<Extent>();
        while(r.Next(out int f,out int w))
        {
            token.ThrowIfCancellationRequested();
            if(f==1&&w==0){if(type.HasValue)throw new InvalidDataException("Duplicate operation type.");type=r.Varint();}
            else if(f==2&&w==0){if(seenOffset)throw new InvalidDataException("Duplicate operation offset.");seenOffset=true;offset=r.Varint();}
            else if(f==3&&w==0){if(seenLength)throw new InvalidDataException("Duplicate operation length.");seenLength=true;length=r.Varint();}
            else if(f==6&&w==2)
            {
                var e=new Wire(r.Bytes());ulong? start=null,count=null;
                while(e.Next(out int ef,out int ew))
                {token.ThrowIfCancellationRequested();if(ef==1&&ew==0){if(start.HasValue)throw new InvalidDataException("Duplicate extent start.");start=e.Varint();}else if(ef==2&&ew==0){if(count.HasValue)throw new InvalidDataException("Duplicate extent count.");count=e.Varint();}else e.Skip(ew);}
                if(start==null||count==null)throw new InvalidDataException("Incomplete extent.");
                if(extentCount>=1_000_000)throw new InvalidDataException("Payload extent count limit exceeded.");
                extentCount++;extents.Add(new(start.Value,count.Value));
            }
            else if(f==8&&w==2){if(hash!=null)throw new InvalidDataException("Duplicate operation hash.");hash=ReadDigest(ref r);}
            else if(f is 4 or 5 or 9)throw new NotSupportedException("Source-dependent operations are not supported.");
            else r.Skip(w);
        }
        return new(type??throw new InvalidDataException("Missing operation type."),offset,length,hash,extents);
    }
}
