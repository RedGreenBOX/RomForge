using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record AvbPartitionVerification(string Partition,string Kind,string TrustedKeySha256,
    string SignatureStatus,string ContentStatus,string? TreeStatus,ulong ImageBytes,ulong RollbackIndex,
    bool FecVerified,bool ChainVerified,bool FlashEnabled);
public sealed record AvbTreeRecipe(int SchemaVersion,string SourceSha256,string Algorithm,string SaltHex,int BlockSize,long MaxImageBytes,long MaxTreeBytes)
{
    public static AvbTreeRecipe ReadFile(string path)=>RecipeJson.Read<AvbTreeRecipe>(path);
}
public sealed record AvbTreeResult(string Output,long ImageBytes,long TreeBytes,string RootDigest,string TreeSha256,bool FlashEnabled);

/// <summary>AVB/dm-verity v1 hash tree with top-first level storage. SHA-256/512, equal block sizes.</summary>
public static class AvbHashTree
{
    internal static HashAlgorithmName Algorithm(string name)=>name switch
    {"sha256"=>HashAlgorithmName.SHA256,"sha512"=>HashAlgorithmName.SHA512,_=>throw new NotSupportedException("Unsupported hash algorithm.")};
    internal static byte[] Hash(IncrementalHash hash,ReadOnlySpan<byte> salt,ReadOnlySpan<byte> data)
    {hash.AppendData(salt);hash.AppendData(data);return hash.GetHashAndReset();}
    internal static (byte[] Root,byte[] Tree) Build(Stream image,long bytes,int block,string algorithm,byte[] salt,long maxTreeBytes,CancellationToken token)
    {
        var alg=Algorithm(algorithm);int digest=algorithm=="sha256"?32:64;
        if(!image.CanSeek||!image.CanRead||bytes<=0||bytes>image.Length||block is <512 or >65536||
            (block&(block-1))!=0||bytes%block!=0||salt.Length>256||maxTreeBytes<0||maxTreeBytes>256L*1024*1024)
            throw new InvalidDataException("Unsupported hashtree geometry or memory budget.");
        long source=bytes,total=0;var sizes=new List<int>();
        while(source>block)
        {
            long hashes=checked(source/block*digest);
            long length=checked((hashes/block+(hashes%block==0?0:1))*block);
            total=checked(total+length);
            if(total>maxTreeBytes)throw new InvalidDataException("Hash tree exceeds memory budget.");
            sizes.Add(checked((int)length));source=length;
        }
        byte[] tree=new byte[checked((int)total)],buffer=new byte[block];
        using var hash=IncrementalHash.CreateHash(alg);
        image.Position=0;
        if(sizes.Count==0)
        {token.ThrowIfCancellationRequested();image.ReadExactly(buffer);return(Hash(hash,salt,buffer),tree);}
        int end=tree.Length,previous=0;source=bytes;
        for(int level=0;level<sizes.Count;level++)
        {
            int start=end-sizes[level],dest=start;
            for(long offset=0;offset<source;offset+=block)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(salt);
                if(level==0){image.ReadExactly(buffer);hash.AppendData(buffer);}
                else hash.AppendData(tree.AsSpan(checked(previous+(int)offset),block));
                if(!hash.TryGetHashAndReset(tree.AsSpan(dest,digest),out int written)||written!=digest)
                    throw new CryptographicException("Unexpected AVB digest length.");
                dest+=digest;
            }
            previous=start;end=start;source=sizes[level];
        }
        return(Hash(hash,salt,tree.AsSpan(0,block)),tree);
    }
    public static AvbTreeResult Generate(string source,string output,AvbTreeRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxImageBytes<=0||recipe.SaltHex.Length>512)
            throw new InvalidDataException("Invalid tree recipe.");
        source=Path.GetFullPath(source);output=PipelinePaths.NewDirectory(output);
        string expected=SuperBuildRecipe.Digest(recipe.SourceSha256);
        byte[] salt=Convert.FromHexString(recipe.SaltHex);
        ImageWorkspace.Ordinary(source);
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        long length=input.Length;
        if(length>recipe.MaxImageBytes)throw new InvalidDataException("Source exceeds limit.");
        if(PipelinePaths.HashStream(input,token)!=expected)throw new InvalidDataException("Source SHA-256 mismatch.");
        var (root,tree)=Build(input,length,recipe.BlockSize,recipe.Algorithm,salt,recipe.MaxTreeBytes,token);
        input.Position=0;
        if(PipelinePaths.HashStream(input,token)!=expected||input.Length!=length)throw new InvalidDataException("Source changed.");
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;f.Write(tree);f.Flush(true);}
            string digest=Convert.ToHexStringLower(SHA256.HashData(tree));token.ThrowIfCancellationRequested();
            File.Move(stage,output,false);created=false;
            return new(output,input.Length,tree.Length,Convert.ToHexStringLower(root),digest,false);
        }
        finally{if(created)File.Delete(stage);}
    }
}

/// <summary>Offline verification against an explicitly pinned AVB public key, not device trust.</summary>
public static class AvbVerifier
{
    public static AvbPartitionVerification Verify(string vbmeta,string partition,string rawImage,string keySha256,long maxBytes,CancellationToken token=default)
    {
        if(maxBytes<=0||partition.Length is <1 or >128||!partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_'))
            throw new ArgumentException("Invalid verification request.");
        string trusted=SuperBuildRecipe.Digest(keySha256);
        ImageWorkspace.Ordinary(vbmeta);ImageWorkspace.Ordinary(rawImage);
        using var metadata=File.OpenRead(vbmeta);using var image=File.OpenRead(rawImage);
        if(image.Length>maxBytes)throw new InvalidDataException("Partition exceeds verification budget.");
        var inventory=AvbInspector.Read(metadata,token);
        if(inventory.Algorithm is <1 or >6||inventory.DigestStatus!="embedded-digest-matches")
            throw new InvalidDataException("Signed AVB metadata with matching digest required.");
        if(inventory.Flags!=0)throw new NotSupportedException("Nonzero VBMeta flags not supported in this verifier.");
        byte[] header=new byte[256];metadata.Position=checked((long)inventory.Offset);metadata.ReadExactly(header);
        byte[] auth=new byte[checked((int)U64(header,12))],aux=new byte[checked((int)U64(header,20))];
        metadata.ReadExactly(auth);metadata.ReadExactly(aux);
        var key=Field(aux,U64(header,64),U64(header,72));
        string actual=Convert.ToHexStringLower(SHA256.HashData(key));
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual),Convert.FromHexString(trusted)))
            throw new CryptographicException("AVB public key does not match trusted pin.");
        int bits=inventory.Algorithm switch{1 or 4=>2048,2 or 5=>4096,_=>8192};
        int modulusBytes=bits/8;
        if(key.Length!=8+2*modulusBytes||U32(key,0)!=(uint)bits||(key[8]&128)==0||(key[7+modulusBytes]&1)==0)
            throw new InvalidDataException("Invalid AVB RSA key.");
        using var rsa=RSA.Create();
        rsa.ImportParameters(new RSAParameters{Modulus=key.Slice(8,modulusBytes).ToArray(),Exponent=new byte[]{1,0,1}});
        var alg=inventory.Algorithm<=3?HashAlgorithmName.SHA256:HashAlgorithmName.SHA512;
        using var hash=IncrementalHash.CreateHash(alg);
        hash.AppendData(header);hash.AppendData(aux);byte[] digest=hash.GetHashAndReset();
        if(!CryptographicOperations.FixedTimeEquals(digest,Field(auth,U64(header,32),U64(header,40)))||
            !rsa.VerifyHash(digest,Field(auth,U64(header,48),U64(header,56)),alg,RSASignaturePadding.Pkcs1))
            throw new CryptographicException("AVB RSA signature verification failed.");
        var descriptors=Field(aux,U64(header,96),U64(header,104));
        int selectedOffset=-1,selectedLength=0;
        for(int pos=0;pos<descriptors.Length;)
        {
            token.ThrowIfCancellationRequested();
            if(descriptors.Length-pos<16)throw new InvalidDataException("Truncated descriptor.");
            var entry=descriptors[pos..];ulong tag=U64(entry,0),following=U64(entry,8);
            if(following%8!=0||following>(ulong)(entry.Length-16))throw new InvalidDataException("Descriptor bounds.");
            int length=16+(int)following;entry=entry[..length];pos+=length;
            if(tag is not (1 or 2))continue;
            int fixedSize=tag==1?180:132,nameOffset=tag==1?104:56;
            if(length<fixedSize)throw new InvalidDataException("Truncated partition descriptor.");
            uint nameBytes=U32(entry,nameOffset),saltBytes=U32(entry,nameOffset+4),digestBytes=U32(entry,nameOffset+8);
            if(nameBytes==0||nameBytes>128||saltBytes>256||(ulong)nameBytes+saltBytes+digestBytes>(ulong)(length-fixedSize))
                throw new InvalidDataException("Invalid partition descriptor fields.");
            string name=AvbInspector.PartitionName(entry.Slice(fixedSize,(int)nameBytes));
            if(name!=partition)continue;
            if(selectedOffset>=0)throw new InvalidDataException("Ambiguous matching descriptor.");
            selectedOffset=pos-length;selectedLength=length;
        }
        if(selectedOffset<0)throw new FileNotFoundException("Partition descriptor not found.");
        var selected=descriptors.Slice(selectedOffset,selectedLength);
        bool tree=U64(selected,0)==1;int start=tree?180:132,fields=tree?104:56;
        ulong size=U64(selected,tree?20:16);
        if(size==0||size>(ulong)image.Length||size>(ulong)maxBytes)throw new InvalidDataException("Invalid protected image size.");
        uint flags=U32(selected,tree?116:68);
        if((flags&~1u)!=0)throw new NotSupportedException("Persistent digest, alternate verification flags or unknown flags.");
        string algorithm=AsciiField(selected.Slice(tree?72:24,32));
        var contentAlgorithm=AvbHashTree.Algorithm(algorithm);
        int n=checked((int)U32(selected,fields)),s=checked((int)U32(selected,fields+4)),d=checked((int)U32(selected,fields+8));
        byte[] salt=selected.Slice(start+n,s).ToArray(),expected=selected.Slice(start+n+s,d).ToArray();
        if(d!=(algorithm=="sha256"?32:64))throw new NotSupportedException("Missing or unsupported embedded digest.");
        string? treeStatus=null;
        if(!tree)
        {
            using var content=IncrementalHash.CreateHash(contentAlgorithm);content.AppendData(salt);
            byte[] buffer=new byte[1024*1024];long left=(long)size;image.Position=0;
            while(left>0){token.ThrowIfCancellationRequested();int count=(int)Math.Min(left,buffer.Length);image.ReadExactly(buffer.AsSpan(0,count));content.AppendData(buffer,0,count);left-=count;}
            if(!CryptographicOperations.FixedTimeEquals(content.GetHashAndReset(),expected))throw new CryptographicException("Partition hash mismatch.");
        }
        else
        {
            uint dataBlock=U32(selected,44),hashBlock=U32(selected,48);
            ulong offset=U64(selected,28),length=U64(selected,36);
            if(U32(selected,16)!=1||dataBlock!=hashBlock||dataBlock is <512 or >65536||offset<size||offset>(ulong)image.Length||length>(ulong)image.Length-offset)
                throw new NotSupportedException("Unsupported hashtree geometry.");
            var (root,generated)=AvbHashTree.Build(image,(long)size,checked((int)dataBlock),algorithm,salt,256L*1024*1024,token);
            if(!CryptographicOperations.FixedTimeEquals(root,expected)||length!=(ulong)generated.Length)
                throw new CryptographicException("Hashtree root or size mismatch.");
            image.Position=(long)offset;byte[] buffer=new byte[1024*1024];
            for(int pos=0;pos<generated.Length;)
            {
                token.ThrowIfCancellationRequested();int count=Math.Min(buffer.Length,generated.Length-pos);
                image.ReadExactly(buffer.AsSpan(0,count));
                if(!buffer.AsSpan(0,count).SequenceEqual(generated.AsSpan(pos,count)))throw new CryptographicException("Stored hashtree mismatch.");
                pos+=count;
            }
            treeStatus="tree-bytes-match";
        }
        return new(partition,tree?"hashtree":"hash",trusted,"rsa-signature-matches-pinned-key","digest-matches",treeStatus,size,inventory.RollbackIndex,false,false,false);
    }
    private static string AsciiField(ReadOnlySpan<byte> b)
    {int zero=b.IndexOf((byte)0);return Encoding.ASCII.GetString(zero<0?b:b[..zero]);}
    private static ReadOnlySpan<byte> Field(byte[] b,ulong offset,ulong length)
    {if(offset>(ulong)b.Length||length>(ulong)b.Length-offset)throw new InvalidDataException("Invalid AVB field.");return b.AsSpan((int)offset,(int)length);}
    private static uint U32(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt32BigEndian(b[p..]);
    private static ulong U64(ReadOnlySpan<byte> b,int p)=>BinaryPrimitives.ReadUInt64BigEndian(b[p..]);
}
