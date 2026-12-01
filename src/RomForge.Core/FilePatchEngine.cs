using System.Buffers;
using System.Security.Cryptography;
namespace RomForge.Core;
public sealed record BytePatch(long Offset,string ExpectedHex,string ReplacementHex);
public sealed record FilePatchResult(long Bytes,string BeforeSha256,string AfterSha256,int PatchCount);
/// <summary>Equal-length changes on a new ordinary file; no in-place changes, no ROM signing or flashing.</summary>
public static class FilePatchEngine
{
    public static FilePatchResult Apply(string source,string destination,string expectedSourceSha256,
        string expectedResultSha256,IReadOnlyList<BytePatch> patches,long maxBytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(maxBytes<0||patches.Count is <1 or >10000)throw new ArgumentException("Invalid patch limits.");
        byte[] Digest(string hex)
        {
            if(hex.Length!=64||!hex.All(Uri.IsHexDigit))throw new ArgumentException("Expected SHA-256.");
            return Convert.FromHexString(hex);
        }
        var before=Digest(expectedSourceSha256);var after=Digest(expectedResultSha256);
        var ordered=new List<(long Offset,byte[] Expected,byte[] Replacement)>();
        long patchBytes=0;
        foreach(var p in patches)
        {
            if(p.Offset<0||p.ExpectedHex.Length==0||p.ExpectedHex.Length!=p.ReplacementHex.Length||
                p.ExpectedHex.Length>2*1024*1024||p.ExpectedHex.Length%2!=0||
                (patchBytes+=p.ExpectedHex.Length/2)>16*1024*1024)
                throw new InvalidDataException("Invalid patch length or offset.");
            ordered.Add((p.Offset,Convert.FromHexString(p.ExpectedHex),Convert.FromHexString(p.ReplacementHex)));
        }
        ordered.Sort((a,b)=>a.Offset.CompareTo(b.Offset));
        source=Path.GetFullPath(source);destination=Path.GetFullPath(destination);
        if(Path.Exists(destination))throw new IOException("Destination already exists.");
        if((File.GetAttributes(source)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked source.");
        string temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;byte[]? rented=null;
        try
        {
            using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read);
            long size=input.Length;
            if(size>maxBytes)throw new InvalidDataException("Patch source exceeds limit.");
            long end=0;
            foreach(var p in ordered)
            {
                if(p.Offset<end||p.Offset>size||p.Expected.Length>size-p.Offset)
                    throw new InvalidDataException("Overlapping or out-of-bounds patch.");
                end=p.Offset+p.Expected.Length;
            }
            int capacity=(int)Math.Clamp(size,1,1024*1024);
            byte[] buffer=rented=ArrayPool<byte>.Shared.Rent(capacity);
            using var originalHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var resultHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                void Copy(long count)
                {
                    while(count>0)
                    {
                        token.ThrowIfCancellationRequested();
                        int n=(int)Math.Min(count,capacity);input.ReadExactly(buffer.AsSpan(0,n));
                        originalHash.AppendData(buffer,0,n);resultHash.AppendData(buffer,0,n);output.Write(buffer,0,n);count-=n;
                    }
                }
                foreach(var p in ordered)
                {
                    Copy(p.Offset-input.Position);token.ThrowIfCancellationRequested();
                    for(int offset=0;offset<p.Expected.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        int n=Math.Min(capacity,p.Expected.Length-offset);
                        input.ReadExactly(buffer.AsSpan(0,n));
                        if(!buffer.AsSpan(0,n).SequenceEqual(p.Expected.AsSpan(offset,n)))
                            throw new InvalidDataException("Patch precondition mismatch.");
                        originalHash.AppendData(buffer,0,n);offset+=n;
                    }
                    resultHash.AppendData(p.Replacement);output.Write(p.Replacement);
                }
                Copy(size-input.Position);
                if(input.ReadByte()!=-1||input.Length!=size)throw new InvalidDataException("Source changed.");
                if(!CryptographicOperations.FixedTimeEquals(originalHash.GetHashAndReset(),before)||
                    !CryptographicOperations.FixedTimeEquals(resultHash.GetHashAndReset(),after))
                    throw new InvalidDataException("Patch SHA-256 mismatch.");
                output.Flush(true);
            }
            token.ThrowIfCancellationRequested();File.Move(temporary,destination,false);created=false;
            return new(size,Convert.ToHexStringLower(before),Convert.ToHexStringLower(after),ordered.Count);
        }
        finally{if(rented!=null)ArrayPool<byte>.Shared.Return(rented);if(created)File.Delete(temporary);}
    }
}
