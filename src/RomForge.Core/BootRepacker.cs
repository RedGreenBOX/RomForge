using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
namespace RomForge.Core;
public sealed record BootRepackRecipe(int SchemaVersion,string SourceSha256,string RamdiskSha256,string? Fragment,long MaxBytes,int MaxDecodedBytes)
{
    public static BootRepackRecipe ReadFile(string file)=>RecipeJson.Read<BootRepackRecipe>(file);
}
public sealed record BootExtractionResult(string Output,string Section,long Bytes,string Sha256);
public sealed record BootRepackResult(string Output,string Format,uint Version,string? Fragment,long Bytes,string Sha256,string Status,bool FlashEnabled);

/// <summary>Repack raw unsigned GKI v3/v4 boot or vendor_boot, preserving other sections.</summary>
public static class BootRepacker
{
    public static BootExtractionResult Extract(string source,string section,string output,long maxBytes,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(source);using var input=File.OpenRead(source);
        var info=BootImageReader.Read(input);BootSection selected;
        if(section.StartsWith("fragment:",StringComparison.Ordinal))
        {
            string name=section[9..];
            var f=info.VendorRamdisks.Single(x=>x.Name==name);
            var r=info.Sections.Single(x=>x.Name=="vendor_ramdisk");
            selected=new(section,r.Offset+f.Offset,f.Size);
        }
        else selected=info.Sections.Single(x=>x.Name==section);
        output=Path.GetFullPath(output);
        if(Path.Exists(output))throw new IOException("Output exists.");
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using var digest=SHA256.Create();
            using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.SequentialScan))
            {
                created=true;
                using(var sink=new CryptoStream(f,digest,CryptoStreamMode.Write,leaveOpen:true))
                {
                    BootImageReader.CopySection(input,selected,sink,maxBytes,token);
                    sink.FlushFinalBlock();
                }
                if(f.Length!=selected.Size)throw new InvalidDataException("Boot extraction length mismatch.");
                f.Flush(true);
            }
            string hash=Convert.ToHexStringLower(digest.Hash!);token.ThrowIfCancellationRequested();
            File.Move(stage,output,false);created=false;return new(output,section,selected.Size,hash);
        }
        finally{if(created)File.Delete(stage);}
    }
    public static BootRepackResult Repack(string source,string replacement,string output,BootRepackRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxBytes<=0||recipe.MaxBytes>2L*1024*1024*1024||
            recipe.MaxDecodedBytes<=0||recipe.MaxDecodedBytes>RamdiskEngine.Maximum)
            throw new InvalidDataException("Invalid boot recipe limits.");
        ImageWorkspace.Ordinary(source);ImageWorkspace.Ordinary(replacement);
        using var input=File.OpenRead(source);
        if(input.Length>recipe.MaxBytes||Hash(input,token)!=SuperBuildRecipe.Digest(recipe.SourceSha256))
            throw new InvalidDataException("Boot source size or hash mismatch.");
        var info=BootImageReader.Read(input);
        if(info.Sections.Any(s=>s.Name=="boot_signature"))throw new NotSupportedException("Signed boot images require a separate signing workflow.");
        if(input.Length>=64)
        {
            input.Position=input.Length-64;Span<byte> magic=stackalloc byte[4];input.ReadExactly(magic);
            if(magic.SequenceEqual("AVBf"u8))throw new NotSupportedException("AVB footer present; no signature removal.");
        }
        int headerSize=info.Format=="boot"?(info.Version==4?1584:1580):(info.Version==4?2128:2112);
        uint page=info.PageSize;
        long cursor=Align(headerSize,page);
        ZeroRange(input,headerSize,cursor-headerSize,token);
        foreach(var s in info.Sections)
        {
            if(s.Offset!=cursor)throw new InvalidDataException("Unexpected section layout.");
            cursor=checked(s.Offset+Align(s.Size,page));
            ZeroRange(input,s.Offset+s.Size,cursor-s.Offset-s.Size,token);
        }
        if(input.Length!=cursor)throw new NotSupportedException("Unexpected boot tail or incomplete final padding.");
        byte[] ramdisk;
        using(var r=File.OpenRead(replacement))ramdisk=RamdiskEngine.ReadBounded(r,RamdiskEngine.Maximum,token);
        if(Convert.ToHexStringLower(SHA256.HashData(ramdisk))!=SuperBuildRecipe.Digest(recipe.RamdiskSha256))
            throw new InvalidDataException("Replacement ramdisk hash mismatch.");
        var replacementArchive=RamdiskEngine.Decode(ramdisk,recipe.MaxDecodedBytes,token);
        string ramdiskName=info.Format=="boot"?"ramdisk":"vendor_ramdisk";
        var old=info.Sections.SingleOrDefault(s=>s.Name==ramdiskName)??throw new NotSupportedException("Existing ramdisk required.");
        byte[] header=new byte[headerSize];input.Position=0;input.ReadExactly(header);
        byte[]? table=null;byte[] payload=ramdisk;
        if(info.Format=="vendor_boot"&&info.Version==4)
        {
            if(string.IsNullOrEmpty(recipe.Fragment)||info.VendorRamdisks.Count==0||
                info.VendorRamdisks.Select(f=>f.Name).Distinct(StringComparer.Ordinal).Count()!=info.VendorRamdisks.Count)
                throw new InvalidDataException("Unique named vendor fragment required.");
            var match=info.VendorRamdisks.SingleOrDefault(f=>f.Name==recipe.Fragment)??throw new InvalidDataException("Fragment not found.");
            var sorted=info.VendorRamdisks.Select((f,i)=>(Fragment:f,Index:i)).OrderBy(x=>x.Fragment.Offset).ToArray();
            ulong end=0;
            foreach(var item in sorted)
            {
                if(item.Fragment.Offset!=end||item.Fragment.Size==0)throw new NotSupportedException("Noncontiguous or empty vendor fragments.");
                end+=item.Fragment.Size;
            }
            if(end!=(ulong)old.Size||old.Size>RamdiskEngine.Maximum)throw new NotSupportedException("Unsupported vendor ramdisk extent.");
            byte[] prior=ReadSection(input,new("fragment",old.Offset+match.Offset,match.Size),RamdiskEngine.Maximum,token);
            EnsureCodec(prior,replacementArchive.Compression,recipe.MaxDecodedBytes,token);
            long size=checked(old.Size-match.Size+ramdisk.Length);
            if(size>RamdiskEngine.Maximum)throw new InvalidDataException("Vendor ramdisk exceeds limit.");
            table=ReadSection(input,info.Sections.Single(s=>s.Name=="vendor_ramdisk_table"),16*1024*1024,token);
            using var combined=new MemoryStream((int)size);
            foreach(var item in sorted)
            {
                token.ThrowIfCancellationRequested();var f=item.Fragment;
                uint offset=(uint)combined.Length;
                if(f.Name==match.Name)combined.Write(ramdisk);
                else BootImageReader.CopySection(input,new("fragment",old.Offset+f.Offset,f.Size),combined,RamdiskEngine.Maximum,token);
                W32(table,item.Index*108,(uint)(combined.Length-offset));W32(table,item.Index*108+4,offset);
            }
            payload=combined.ToArray();
        }
        else
        {
            if(recipe.Fragment!=null)throw new InvalidDataException("Fragment only for vendor_boot v4.");
            EnsureCodec(ReadSection(input,old,RamdiskEngine.Maximum,token),replacementArchive.Compression,recipe.MaxDecodedBytes,token);
        }
        W32(header,info.Format=="boot"?12:24,(uint)payload.Length);
        long expected=Align(headerSize,page);
        foreach(var section in info.Sections)
            expected=checked(expected+Align(section.Name==ramdiskName?payload.Length:section.Size,page));
        if(expected>recipe.MaxBytes)throw new InvalidDataException("Repacked boot exceeds size limit.");
        output=Path.GetFullPath(output);
        if(Path.Exists(output))throw new IOException("Output exists.");
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                created=true;f.Write(header);Pad(f,page);
                foreach(var section in info.Sections)
                {
                    token.ThrowIfCancellationRequested();
                    if(section.Name==ramdiskName)f.Write(payload);
                    else if(section.Name=="vendor_ramdisk_table"&&table!=null)f.Write(table);
                    else BootImageReader.CopySection(input,section,f,recipe.MaxBytes,token);
                    Pad(f,page);
                }
                if(f.Length!=expected)throw new InvalidDataException("Output size mismatch.");
                var readback=BootImageReader.Read(f);
                if(readback.Format!=info.Format||readback.Version!=info.Version)throw new InvalidDataException("Output header mismatch.");
                var newRamdisk=readback.Sections.Single(s=>s.Name==ramdiskName);
                if(!ReadSection(f,newRamdisk,RamdiskEngine.Maximum,token).AsSpan().SequenceEqual(payload))
                    throw new InvalidDataException("Output ramdisk mismatch.");
                foreach(var section in info.Sections.Where(s=>s.Name!=ramdiskName&&s.Name!="vendor_ramdisk_table"))
                {
                    var actual=readback.Sections.Single(s=>s.Name==section.Name);
                    if(section.Size!=actual.Size||SectionHash(input,section,token)!=SectionHash(f,actual,token))
                        throw new InvalidDataException("Preserved section mismatch.");
                }
                if(table!=null&&!ReadSection(f,readback.Sections.Single(s=>s.Name=="vendor_ramdisk_table"),16*1024*1024,token).AsSpan().SequenceEqual(table))
                    throw new InvalidDataException("Vendor table mismatch.");
                f.Flush(true);
            }
            if(Hash(input,token)!=SuperBuildRecipe.Digest(recipe.SourceSha256))throw new InvalidDataException("Boot source changed.");
            string hash=PipelinePaths.Hash(stage,token);token.ThrowIfCancellationRequested();
            File.Move(stage,output,false);created=false;
            return new(output,info.Format,info.Version,recipe.Fragment,expected,hash,"EXPERIMENTAL_UNSIGNED_IMAGE",false);
        }
        finally{if(created)File.Delete(stage);}
    }
    private static void EnsureCodec(byte[] old,string expected,int max,CancellationToken token)
    {
        if(RamdiskEngine.Decode(old,max,token).Compression!=expected)
            throw new InvalidDataException("Ramdisk compression must remain unchanged.");
    }
    private static byte[] ReadSection(Stream input,BootSection section,int max,CancellationToken token)
    {
        using var f=new MemoryStream();BootImageReader.CopySection(input,section,f,max,token);return f.ToArray();
    }
    private static string SectionHash(Stream input,BootSection section,CancellationToken token)
    {
        using var h=SHA256.Create();using var sink=new CryptoStream(Stream.Null,h,CryptoStreamMode.Write);
        BootImageReader.CopySection(input,section,sink,long.MaxValue,token);sink.FlushFinalBlock();
        return Convert.ToHexStringLower(h.Hash!);
    }
    private static string Hash(Stream input,CancellationToken token)
    {
        input.Position=0;return PipelinePaths.HashStream(input,token);
    }
    private static void ZeroRange(Stream input,long offset,long size,CancellationToken token)
    {
        if(offset<0||size<0||offset>input.Length||size>input.Length-offset)throw new InvalidDataException("Truncated padding.");
        input.Position=offset;
        int capacity=(int)Math.Clamp(size,1,65536);
        byte[] b=ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            while(size>0)
            {
                token.ThrowIfCancellationRequested();int n=(int)Math.Min(size,capacity);input.ReadExactly(b.AsSpan(0,n));
                if(b.AsSpan(0,n).IndexOfAnyExcept((byte)0)>=0)throw new NotSupportedException("Nonzero boot padding.");size-=n;
            }
        }
        finally{ArrayPool<byte>.Shared.Return(b);}
    }
    private static void Pad(Stream output,uint page)
    {
        int n=(int)(Align(output.Position,page)-output.Position);if(n>0)output.Write(new byte[n]);
    }
    private static long Align(long n,uint page)=>checked((n+page-1)/page*page);
    private static void W32(byte[] bytes,int p,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(p),value);
}
