using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record AvbSigningRecipe(int SchemaVersion,string Mode,string Partition,string SourceSha256,
    string PublicKeySha256,string HashAlgorithm,string SignatureHashAlgorithm,string SaltHex,
    ulong RollbackIndex,long MaxImageBytes,long PartitionBytes,long MaxTreeBytes)
{
    public static AvbSigningRecipe ReadFile(string path)=>RecipeJson.Read<AvbSigningRecipe>(path);
}
public sealed record AvbSigningResult(string Output,string Mode,string Partition,long OriginalBytes,long OutputBytes,
    ulong VbmetaOffset,int VbmetaBytes,long TreeBytes,string OutputSha256,string PublicKeySha256,
    AvbPartitionVerification Verification,bool FlashEnabled);

/// <summary>Explicit experimental signing with a caller-owned RSA key; no OEM trust or device operations.</summary>
public static class AvbWriter
{
    private const int Block=4096;
    private const int KeyLimit=65536;
    private static readonly UTF8Encoding Utf8=new(false,true);

    public static string PublicKeyDigest(string pem)
    {
        using var rsa=ReadKey(pem);
        return Convert.ToHexStringLower(SHA256.HashData(EncodePublicKey(rsa)));
    }

    public static AvbSigningResult Build(string source,string output,string privateKeyPem,AvbSigningRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.Mode is not ("vbmeta-hash" or "hash-footer" or "hashtree-footer")||
            recipe.Partition.Length is <1 or >128||!recipe.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
            recipe.MaxImageBytes<=0||recipe.SaltHex.Length>512||recipe.MaxTreeBytes<0||recipe.MaxTreeBytes>256L*1024*1024)
            throw new InvalidDataException("Invalid AVB signing recipe.");
        bool footer=recipe.Mode!="vbmeta-hash",tree=recipe.Mode=="hashtree-footer";
        if(footer?(recipe.PartitionBytes<=0||recipe.PartitionBytes%Block!=0):recipe.PartitionBytes!=0)
            throw new InvalidDataException("Footer mode requires an explicit aligned partition size; standalone mode requires zero.");
        var alg=AvbHashTree.Algorithm(recipe.HashAlgorithm);
        var signingAlg=AvbHashTree.Algorithm(recipe.SignatureHashAlgorithm);
        byte[] salt=Convert.FromHexString(recipe.SaltHex);
        string expected=SuperBuildRecipe.Digest(recipe.SourceSha256),pin=SuperBuildRecipe.Digest(recipe.PublicKeySha256);
        source=Path.GetFullPath(source);output=PipelinePaths.NewDirectory(output);
        ImageWorkspace.Ordinary(source);
        using var rsa=ReadKey(privateKeyPem);
        byte[] key=EncodePublicKey(rsa);
        if(Convert.ToHexStringLower(SHA256.HashData(key))!=pin)
            throw new CryptographicException("Signing key does not match the explicit public key pin.");
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            // Copy to a private new file for footer mode, verify exact source evidence.
            long original;
            using(var input=File.OpenRead(source))
            {
                original=input.Length;
                if(original<=0||original>recipe.MaxImageBytes||footer&&original>recipe.PartitionBytes-Block||
                    tree&&original%Block!=0)
                    throw new InvalidDataException("Invalid input size or footer/tree capacity.");
                RejectExistingAvbOrSparse(input);
            }
            byte[] descriptor,treeData=Array.Empty<byte>();long vbmetaOffset=0;
            if(footer)
            {
                // Reserve the staged path before copying; never overwrite an existing file.
                using(var input=File.OpenRead(source))
                using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                {
                    created=true;CopyPinned(input,f,original,expected,token);RejectExistingAvbOrSparse(f);
                    if(tree)
                    {
                        var (root,generated)=AvbHashTree.Build(f,original,Block,recipe.HashAlgorithm,salt,recipe.MaxTreeBytes,token);
                        treeData=generated;
                        descriptor=HashtreeDescriptor(recipe,original,treeData.Length,salt,root);
                    }
                    else descriptor=HashDescriptor(recipe,original,salt,HashPartition(f,original,alg,salt,token));
                }
            }
            else
            {
                using var input=File.OpenRead(source);
                RejectExistingAvbOrSparse(input);
                if(input.Length!=original)throw new InvalidDataException("Source length changed.");
                using var rawHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var protectedHash=IncrementalHash.CreateHash(alg);protectedHash.AppendData(salt);
                byte[] buffer=new byte[1024*1024];long left=original;input.Position=0;
                while(left>0)
                {
                    token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0,n));rawHash.AppendData(buffer,0,n);protectedHash.AppendData(buffer,0,n);left-=n;
                }
                if(input.ReadByte()!=-1||Convert.ToHexStringLower(rawHash.GetHashAndReset())!=expected)
                    throw new InvalidDataException("Source hash mismatch.");
                descriptor=HashDescriptor(recipe,original,salt,protectedHash.GetHashAndReset());
            }
            token.ThrowIfCancellationRequested();
            byte[] vbmeta=BuildVbmeta(rsa,key,descriptor,signingAlg,recipe.RollbackIndex);
            if(footer)
            {
                vbmetaOffset=Align(checked(original+treeData.LongLength),Block);
                long end=checked(vbmetaOffset+Align(vbmeta.Length,Block));
                if(end>recipe.PartitionBytes-Block)throw new InvalidDataException("Partition budget cannot fit AVB metadata/footer.");
                using var f=new FileStream(stage,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                if(f.Length!=original)throw new InvalidDataException("Staged image length changed.");
                if(treeData.Length!=0){f.Position=original;f.Write(treeData);}
                f.Position=vbmetaOffset;f.Write(vbmeta);
                f.SetLength(recipe.PartitionBytes);
                byte[] tail=new byte[64];"AVBf"u8.CopyTo(tail);W32(tail,4,1);
                W64(tail,12,(ulong)original);W64(tail,20,(ulong)vbmetaOffset);W64(tail,28,(ulong)vbmeta.Length);
                f.Position=recipe.PartitionBytes-64;f.Write(tail);f.Flush(true);
            }
            else
            {
                using var f=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                created=true;f.Write(vbmeta);f.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            var verified=AvbVerifier.Verify(stage,recipe.Partition,footer?stage:source,pin,
                footer?recipe.PartitionBytes:recipe.MaxImageBytes,token);
            if(verified.ImageBytes!=(ulong)original||verified.RollbackIndex!=recipe.RollbackIndex)
                throw new InvalidDataException("AVB readback mismatch.");
            if(PipelinePaths.Hash(source,token)!=expected)throw new InvalidDataException("Original source changed.");
            long length=new FileInfo(stage).Length;string sha=PipelinePaths.Hash(stage,token);
            token.ThrowIfCancellationRequested();File.Move(stage,output,false);created=false;
            return new(output,recipe.Mode,recipe.Partition,original,length,(ulong)vbmetaOffset,vbmeta.Length,treeData.LongLength,sha,pin,verified,false);
        }
        finally{if(created)File.Delete(stage);}
    }

    internal static RSA ReadKey(string path)
    {
        ImageWorkspace.Ordinary(path);
        using var f=File.OpenRead(path);
        if(f.Length is <1 or >KeyLimit)throw new InvalidDataException("PEM key size outside limit.");
        byte[] bytes=new byte[(int)f.Length];f.ReadExactly(bytes);
        if(f.ReadByte()!=-1){CryptographicOperations.ZeroMemory(bytes);throw new InvalidDataException("Key file changed.");}
        char[]? chars=null;var rsa=RSA.Create();
        try
        {
            chars=Utf8.GetChars(bytes);rsa.ImportFromPem(chars);
            if(rsa.KeySize is not (2048 or 4096 or 8192))throw new NotSupportedException("Unsupported RSA key size.");
            return rsa;
        }
        catch{rsa.Dispose();throw;}
        finally{CryptographicOperations.ZeroMemory(bytes);if(chars!=null)Array.Clear(chars);}
    }
    internal static byte[] EncodePublicKey(RSA rsa)
    {
        var p=rsa.ExportParameters(false);
        byte[] modulus=p.Modulus??throw new CryptographicException("Missing RSA modulus.");
        if(modulus.Length!=rsa.KeySize/8||p.Exponent==null||!p.Exponent.AsSpan().SequenceEqual(new byte[]{1,0,1})||
            (modulus[0]&128)==0||(modulus[^1]&1)==0)
            throw new NotSupportedException("AVB requires a full-size RSA modulus and exponent 65537.");
        uint low=BinaryPrimitives.ReadUInt32BigEndian(modulus.AsSpan(modulus.Length-4));
        uint inverse=1;
        unchecked{for(int i=0;i<5;i++)inverse*=2-low*inverse;}
        var n=new BigInteger(modulus,isUnsigned:true,isBigEndian:true);
        byte[] rr=BigInteger.ModPow(2,2*rsa.KeySize,n).ToByteArray(isUnsigned:true,isBigEndian:true);
        if(rr.Length>modulus.Length)throw new InvalidDataException("RSA Montgomery coefficient size.");
        byte[] key=new byte[8+2*modulus.Length];
        W32(key,0,(uint)rsa.KeySize);W32(key,4,unchecked(0u-inverse));
        modulus.CopyTo(key,8);rr.CopyTo(key,key.Length-rr.Length);
        return key;
    }
    internal static byte[] BuildVbmeta(RSA rsa,byte[] key,byte[] descriptor,HashAlgorithmName alg,ulong rollback)
    {
        int hashBytes=alg==HashAlgorithmName.SHA256?32:64,signatureBytes=rsa.KeySize/8;
        uint algorithm=(uint)(rsa.KeySize switch{2048=>1,4096=>2,8192=>3,_=>throw new NotSupportedException()});
        if(hashBytes==64)algorithm+=3;
        int authBytes=checked((int)Align(hashBytes+signatureBytes,64));
        int auxBytes=checked((int)Align(descriptor.Length+key.Length,64));
        byte[] header=new byte[256],aux=new byte[auxBytes],auth=new byte[authBytes];
        "AVB0"u8.CopyTo(header);W32(header,4,1);W32(header,8,0);
        W64(header,12,(ulong)authBytes);W64(header,20,(ulong)auxBytes);W32(header,28,algorithm);
        W64(header,40,(ulong)hashBytes);W64(header,48,(ulong)hashBytes);W64(header,56,(ulong)signatureBytes);
        W64(header,64,(ulong)descriptor.Length);W64(header,72,(ulong)key.Length);
        W64(header,104,(ulong)descriptor.Length);W64(header,112,rollback);
        "RomForge experimental"u8.CopyTo(header.AsSpan(128));
        descriptor.CopyTo(aux,0);key.CopyTo(aux,descriptor.Length);
        using var hash=IncrementalHash.CreateHash(alg);hash.AppendData(header);hash.AppendData(aux);
        byte[] digest=hash.GetHashAndReset(),signature=rsa.SignHash(digest,alg,RSASignaturePadding.Pkcs1);
        if(signature.Length!=signatureBytes||!rsa.VerifyHash(digest,signature,alg,RSASignaturePadding.Pkcs1))
            throw new CryptographicException("RSA signing failed.");
        digest.CopyTo(auth,0);signature.CopyTo(auth,hashBytes);
        byte[] result=new byte[256+authBytes+auxBytes];header.CopyTo(result,0);auth.CopyTo(result,256);aux.CopyTo(result,256+authBytes);
        return result;
    }
    private static byte[] HashDescriptor(AvbSigningRecipe r,long size,byte[] salt,byte[] digest)
    {
        byte[] name=Encoding.ASCII.GetBytes(r.Partition);
        byte[] d=new byte[checked((int)Align(132+name.Length+salt.Length+digest.Length,8))];
        W64(d,0,2);W64(d,8,(ulong)d.Length-16);W64(d,16,(ulong)size);
        Encoding.ASCII.GetBytes(r.HashAlgorithm).CopyTo(d,24);
        W32(d,56,(uint)name.Length);W32(d,60,(uint)salt.Length);W32(d,64,(uint)digest.Length);
        name.CopyTo(d,132);salt.CopyTo(d,132+name.Length);digest.CopyTo(d,132+name.Length+salt.Length);
        return d;
    }
    private static byte[] HashtreeDescriptor(AvbSigningRecipe r,long size,int treeBytes,byte[] salt,byte[] digest)
    {
        byte[] name=Encoding.ASCII.GetBytes(r.Partition);
        byte[] d=new byte[checked((int)Align(180+name.Length+salt.Length+digest.Length,8))];
        W64(d,0,1);W64(d,8,(ulong)d.Length-16);W32(d,16,1);W64(d,20,(ulong)size);
        W64(d,28,(ulong)size);W64(d,36,(ulong)treeBytes);W32(d,44,Block);W32(d,48,Block);
        // FEC fields remain zero; no persistent digest and no verification-disable flags.
        Encoding.ASCII.GetBytes(r.HashAlgorithm).CopyTo(d,72);
        W32(d,104,(uint)name.Length);W32(d,108,(uint)salt.Length);W32(d,112,(uint)digest.Length);
        name.CopyTo(d,180);salt.CopyTo(d,180+name.Length);digest.CopyTo(d,180+name.Length+salt.Length);
        return d;
    }
    private static byte[] HashPartition(Stream f,long size,HashAlgorithmName alg,byte[] salt,CancellationToken token)
    {
        f.Position=0;using var hash=IncrementalHash.CreateHash(alg);hash.AppendData(salt);
        byte[] b=new byte[1024*1024];long left=size;
        while(left>0)
        {token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,b.Length);f.ReadExactly(b.AsSpan(0,n));hash.AppendData(b,0,n);left-=n;}
        return hash.GetHashAndReset();
    }
    private static void CopyPinned(Stream input,Stream output,long size,string expected,CancellationToken token)
    {
        if(input.Length!=size)throw new InvalidDataException("Source size changed.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] b=new byte[1024*1024];long left=size;
        while(left>0)
        {token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,b.Length);input.ReadExactly(b.AsSpan(0,n));hash.AppendData(b,0,n);output.Write(b,0,n);left-=n;}
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=expected)throw new InvalidDataException("Source hash mismatch.");
    }
    private static void RejectExistingAvbOrSparse(Stream f)
    {
        Span<byte> magic=stackalloc byte[4];f.Position=0;
        if(f.Length>=4)
        {
            f.ReadExactly(magic);
            if(magic.SequenceEqual("AVB0"u8)||BinaryPrimitives.ReadUInt32LittleEndian(magic)==0xed26ff3a)
                throw new NotSupportedException("Raw non-VBMeta partition input required.");
        }
        if(f.Length>=64)
        {
            f.Position=f.Length-64;f.ReadExactly(magic);
            if(magic.SequenceEqual("AVBf"u8))throw new NotSupportedException("Existing AVB footer: explicit separate unsigned rebuild required.");
        }
        f.Position=0;
    }
    private static long Align(long n,int a)=>checked(n+(a-n%a)%a);
    private static void W32(byte[] b,int p,uint n)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p),n);
    private static void W64(byte[] b,int p,ulong n)=>BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(p),n);
}
