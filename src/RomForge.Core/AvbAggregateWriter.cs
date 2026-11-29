using System.Buffers.Binary;
using System.Security.Cryptography;
namespace RomForge.Core;

public sealed record AvbDescriptorSource(string Partition,string Image,string Sha256,long MaxBytes);
public sealed record AvbAggregateResult(string Output,string Sha256,string PublicKeySha256,int Descriptors,
    IReadOnlyList<AvbPartitionVerification> Verification,bool FlashEnabled);

/// <summary>Combine verified hash/hashtree descriptors, without rewriting their protected ranges.</summary>
public static class AvbAggregateWriter
{
    public static AvbAggregateResult Build(IReadOnlyList<AvbDescriptorSource> sources,string output,string keyPem,
        string keySha256,string signatureHash,ulong rollbackIndex,CancellationToken token=default)
    {
        if(sources==null||sources.Count is <1 or >64)throw new InvalidDataException("Invalid AVB descriptor count.");
        string pin=SuperBuildRecipe.Digest(keySha256);
        output=PipelinePaths.NewDirectory(output);
        using var rsa=AvbWriter.ReadKey(keyPem);
        byte[] key=AvbWriter.EncodePublicKey(rsa);
        if(Convert.ToHexStringLower(SHA256.HashData(key))!=pin)throw new CryptographicException("Aggregate signing key mismatch.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        using var descriptors=new MemoryStream();
        foreach(var source in sources)
        {
            token.ThrowIfCancellationRequested();
            if(!names.Add(source.Partition)||PipelinePaths.Hash(source.Image,token)!=SuperBuildRecipe.Digest(source.Sha256))
                throw new InvalidDataException("Duplicate descriptor or source digest mismatch.");
            _=AvbVerifier.Verify(source.Image,source.Partition,source.Image,pin,source.MaxBytes,token);
            using var file=File.OpenRead(source.Image);
            var inventory=AvbInspector.Read(file);
            if(inventory.OriginalBytes==null||inventory.Descriptors.Count!=1||
                inventory.Descriptors[0].Partition!=source.Partition||inventory.Descriptors[0].Tag is not (1 or 2))
                throw new InvalidDataException("Expected one verified footer descriptor.");
            byte[] header=new byte[256];file.Position=(long)inventory.Offset;file.ReadExactly(header);
            ulong aux=U64(header,20),offset=U64(header,96),size=U64(header,104);
            if(size<16||size>4096||offset>aux||size>aux-offset||descriptors.Length+(long)size>256*1024)
                throw new InvalidDataException("Aggregate descriptor bounds.");
            file.Position=checked((long)(inventory.Offset+256+U64(header,12)+offset));
            byte[] data=new byte[(int)size];file.ReadExactly(data);
            if(U64(data,8)!=(ulong)data.Length-16)throw new InvalidDataException("Unexpected descriptor size.");
            descriptors.Write(data);
        }
        byte[] vbmeta=AvbWriter.BuildVbmeta(rsa,key,descriptors.ToArray(),AvbHashTree.Algorithm(signatureHash),rollbackIndex);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var file=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;file.Write(vbmeta);file.Flush(true);}
            var results=new List<AvbPartitionVerification>();
            foreach(var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var result=AvbVerifier.Verify(stage,source.Partition,source.Image,pin,source.MaxBytes,token);
                if(result.RollbackIndex!=rollbackIndex||PipelinePaths.Hash(source.Image,token)!=SuperBuildRecipe.Digest(source.Sha256))
                    throw new InvalidDataException("Aggregate verification source changed.");
                results.Add(result);
            }
            string sha=PipelinePaths.Hash(stage,token);
            token.ThrowIfCancellationRequested();File.Move(stage,output,false);created=false;
            return new(output,sha,pin,sources.Count,results.AsReadOnly(),false);
        }
        finally{if(created)File.Delete(stage);}
    }
    private static ulong U64(ReadOnlySpan<byte> bytes,int offset)=>BinaryPrimitives.ReadUInt64BigEndian(bytes[offset..]);
}
