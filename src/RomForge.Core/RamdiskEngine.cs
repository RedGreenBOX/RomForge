using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
namespace RomForge.Core;
public sealed record RamdiskArchive(string Compression,IReadOnlyList<CpioEntry> Entries);
public sealed record RamdiskEntryInfo(string Path,uint Mode,uint Uid,uint Gid,uint Inode,uint Links,uint Mtime,int Bytes,string Sha256);
public sealed record RamdiskInventory(string Compression,int Entries,IReadOnlyList<RamdiskEntryInfo> Files);
public sealed record RamdiskTextEdit(string Path,AndroidTextRecipe Text);
public sealed record RamdiskEditRecipe(int SchemaVersion,string SourceSha256,int MaxDecodedBytes,IReadOnlyList<RamdiskTextEdit> Edits)
{
    public static RamdiskEditRecipe ReadFile(string file)=>RecipeJson.Read<RamdiskEditRecipe>(file);
}
public sealed record RamdiskRepackResult(string Output,string Compression,int Entries,int Edits,long Bytes,string Sha256,bool FlashEnabled);

public static class RamdiskEngine
{
    internal const int Maximum=256*1024*1024;
    internal static byte[] ReadBounded(Stream input,int limit,CancellationToken token)
    {
        if(limit<0||limit>Maximum)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if(input.CanSeek)
        {
            long length=input.Length-input.Position;
            if(length<0||length>limit)throw new InvalidDataException("Ramdisk size limit exceeded.");
            byte[] bytes=new byte[(int)length];
            for(int offset=0;offset<bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                int count=Math.Min(65536,bytes.Length-offset);
                input.ReadExactly(bytes.AsSpan(offset,count));offset+=count;
            }
            if(input.ReadByte()!=-1)throw new InvalidDataException("Ramdisk source length changed.");
            token.ThrowIfCancellationRequested();
            return bytes;
        }
        using var output=new MemoryStream();
        byte[] buffer=ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int n;
            while((n=input.Read(buffer,0,65536))!=0)
            {
                token.ThrowIfCancellationRequested();
                if(n>limit-output.Length)throw new InvalidDataException("Ramdisk size limit exceeded.");
                output.Write(buffer,0,n);
            }
            token.ThrowIfCancellationRequested();
            return output.ToArray();
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    public static RamdiskArchive Decode(byte[] bytes,int maxDecodedBytes,CancellationToken token=default)
    {
        if(bytes.Length>Maximum||maxDecodedBytes<=0||maxDecodedBytes>Maximum)throw new InvalidDataException("Invalid ramdisk limit.");
        if(bytes.AsSpan().StartsWith(new byte[]{0x1f,0x8b}))
        {
            using var input=new MemoryStream(bytes,false);using var gzip=new GZipStream(input,CompressionMode.Decompress);
            return new("gzip",CpioArchive.Read(ReadBounded(gzip,maxDecodedBytes,token),token));
        }
        if(Lz4LegacyFrame.IsLegacy(bytes))
            return new("lz4-legacy",CpioArchive.Read(Lz4LegacyFrame.Decode(bytes,maxDecodedBytes,token),token));
        if(bytes.AsSpan().StartsWith("070701"u8)||bytes.AsSpan().StartsWith("070702"u8))
        {
            if(bytes.Length>maxDecodedBytes)throw new InvalidDataException("CPIO exceeds limit.");
            return new("none",CpioArchive.Read(bytes,token));
        }
        throw new NotSupportedException("Only raw CPIO, gzip and legacy LZ4 ramdisk supported.");
    }
    public static RamdiskInventory Inspect(string source,int maxDecodedBytes,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(source);using var input=File.OpenRead(source);
        var decoded=Decode(ReadBounded(input,Maximum,token),maxDecodedBytes,token);
        return new(decoded.Compression,decoded.Entries.Count,decoded.Entries.Select(e=>new RamdiskEntryInfo(e.Path,e.Mode,e.Uid,e.Gid,
            e.Inode,e.Links,e.Mtime,e.Data.Length,Convert.ToHexStringLower(SHA256.HashData(e.Data)))).ToArray());
    }
    public static RamdiskRepackResult Repack(string source,string output,RamdiskEditRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.Edits==null||recipe.Edits.Count>1000)
            throw new InvalidDataException("Invalid ramdisk recipe.");
        ImageWorkspace.Ordinary(source);using var input=File.OpenRead(source);
        byte[] bytes=ReadBounded(input,Maximum,token);
        if(Convert.ToHexStringLower(SHA256.HashData(bytes))!=SuperBuildRecipe.Digest(recipe.SourceSha256))
            throw new InvalidDataException("Ramdisk source hash mismatch.");
        var decoded=Decode(bytes,recipe.MaxDecodedBytes,token);
        var entries=decoded.Entries.ToArray();
        var changes=recipe.Edits.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        string dest=Path.GetFullPath(output);
        if(Path.Exists(dest))throw new IOException("Output exists.");
        string parent=Directory.GetParent(dest)?.FullName??throw new IOException("Missing output parent.");
        string stage=Path.Combine(parent,".romforge-ramdisk-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            for(int i=0;i<entries.Length;i++)
            {
                token.ThrowIfCancellationRequested();var e=entries[i];string name=CpioArchive.Canonical(e.Path);
                if(!changes.Remove(name,out var edit))continue;
                if((e.Mode&0xf000)!=0x8000||e.Links!=1||
                    entries.Count(x=>x.Inode==e.Inode&&x.DevMajor==e.DevMajor&&x.DevMinor==e.DevMinor&&(x.Mode&0xf000)==0x8000)>1)
                    throw new NotSupportedException("Only unique regular files may be edited.");
                string basename=name.Split('/').Last();
                if(edit.Text.Kind=="build.prop"?basename!="build.prop":!basename.StartsWith("fstab",StringComparison.Ordinal))
                    throw new InvalidDataException("Text recipe does not match ramdisk file.");
                string before=Path.Combine(stage,"before"),after=Path.Combine(stage,"after");
                File.WriteAllBytes(before,e.Data);AndroidTextEditor.Apply(before,after,edit.Text,token);
                if(new FileInfo(after).Length>recipe.MaxDecodedBytes)throw new InvalidDataException("Edit exceeds limit.");
                entries[i]=e with{Data=File.ReadAllBytes(after)};
                File.Delete(before);File.Delete(after);
            }
            if(changes.Count!=0)throw new InvalidDataException("Ramdisk edit path not found.");
            byte[] raw=CpioArchive.Write(entries,recipe.MaxDecodedBytes,token);
            string result=Path.Combine(stage,"ramdisk");
            using(var f=new FileStream(result,FileMode.CreateNew,FileAccess.Write))
            {
                if(decoded.Compression=="gzip")
                {
                    using var gzip=new GZipStream(f,CompressionLevel.Optimal,true);
                    for(int offset=0;offset<raw.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        int count=Math.Min(1024*1024,raw.Length-offset);
                        gzip.Write(raw,offset,count);offset+=count;
                    }
                }
                else if(decoded.Compression=="lz4-legacy")Lz4LegacyFrame.Encode(raw,f,token);
                else f.Write(raw);
            }
            byte[] encoded;
            using(var f=File.OpenRead(result))encoded=ReadBounded(f,Maximum,token);
            var reread=Decode(encoded,recipe.MaxDecodedBytes,token);
            if(!CpioArchive.Write(reread.Entries,recipe.MaxDecodedBytes,token).AsSpan().SequenceEqual(raw))
                throw new InvalidDataException("Ramdisk readback mismatch.");
            token.ThrowIfCancellationRequested();File.Move(result,dest,false);
            return new(dest,decoded.Compression,entries.Length,recipe.Edits.Count,encoded.Length,
                Convert.ToHexStringLower(SHA256.HashData(encoded)),false);
        }
        finally{Directory.Delete(stage,true);}
    }
}
