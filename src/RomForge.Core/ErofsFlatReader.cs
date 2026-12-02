using System.Buffers;
using System.Text;
using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

public sealed record ErofsInode(ulong Nid,ushort Mode,uint Uid,uint Gid,ulong Size,int DataLayout,
    ushort XattrCount,uint StartBlock,ulong InodeOffset,int InodeBytes);
public sealed record ErofsDirectoryEntry(string Name,ulong Nid,byte Type,ErofsInode Inode);

/// <summary>Single-device legacy EROFS inode and flat file reader. Caller owns stable stream; not thread-safe.</summary>
public sealed partial class ErofsFlatReader
{
    private readonly Stream image;
    private readonly FileSystemInfo info;
    private readonly uint directoryBlock;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    public ulong RootNid=>info.RootNid!.Value;
    private readonly MetadataCache<ulong,ErofsInode>? inodeCache;
    // At most sixteen complete, validated compressed files of 256 KiB each.
    // Only stable-image readers that explicitly enable caching use this cache.
    private const int MaxCachedCompressedBytes=256*1024;
    private readonly MetadataCache<ulong,byte[]>? compressedCache;
    public ErofsFlatReader(Stream image,bool cacheMetadata=false):this(image,FileSystemInspector.Read(image),cacheMetadata){}
    internal ErofsFlatReader(Stream image,FileSystemInfo inspected,bool cacheMetadata)
    {
        this.image=image;info=inspected;
        if(info.Format!="EROFS")throw new InvalidDataException("Expected EROFS.");
        if(info.ExtraDevices!=0||(info.IncompatibleFeatures&~0x7fu)!=0)
            throw new NotSupportedException("Multi-device, 48-bit, metabox or unknown EROFS features.");
        Span<byte> sb=stackalloc byte[128];ReadAt(image,1024,sb,info.FileSystemBytes);
        if(sb[90]!=0)throw new NotSupportedException("Separate directory block size is unsupported.");
        directoryBlock=info.BlockSize;
        if(cacheMetadata){inodeCache=new(4096);compressedCache=new(16);}
    }
    public ErofsInode ReadInode(ulong nid)
    {
        if(inodeCache!=null&&inodeCache.TryGet(nid,out var cached))return cached;
        ulong start=(ulong)info.MetadataBlock!.Value*info.BlockSize;
        if(nid>(info.FileSystemBytes-start)/32)throw new InvalidDataException("Invalid inode NID.");
        ulong pos=start+nid*32;
        Span<byte> b=stackalloc byte[64];ReadAt(image,pos,b[..32],info.FileSystemBytes);
        ushort format=U16(b,0),mode=U16(b,4);
        if((format&~0x1f)!=0||((format>>1)&7)>4)throw new NotSupportedException("Unsupported inode format.");
        bool extended=(format&1)!=0;
        if(extended)ReadAt(image,checked(pos+32),b[32..],info.FileSystemBytes);
        var inode=new ErofsInode(nid,mode,extended?U32(b,24):U16(b,24),extended?U32(b,28):U16(b,26),
            extended?U64(b,8):U32(b,8),(format>>1)&7,U16(b,2),U32(b,16),pos,extended?64:32);
        inodeCache?.Add(nid,inode);
        return inode;
    }
    public void CopyRegularFile(ulong nid,Stream output,long maxBytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var inode=ReadInode(nid);
        if((inode.Mode&0xf000)!=0x8000||!output.CanWrite||ReferenceEquals(output,image)||maxBytes<0)
            throw new ArgumentException("Regular file and separate output required.");
        if(inode.Size>(ulong)maxBytes)throw new InvalidDataException("File output limit exceeded.");
        if(inode.DataLayout is 1 or 3)
        {
            if(compressedCache==null||inode.Size>MaxCachedCompressedBytes)
            {
                CopyLegacyCompressed(inode,output,token);
                return;
            }
            if(!compressedCache.TryGet(nid,out var bytes))
            {
                bytes=new byte[(int)inode.Size];
                using var decodedFile=new MemoryStream(bytes,true);
                CopyLegacyCompressed(inode,decodedFile,token);
                if(decodedFile.Position!=bytes.Length)throw new InvalidDataException("Compressed file size mismatch.");
                token.ThrowIfCancellationRequested();
                compressedCache.Add(nid,bytes);
            }
            token.ThrowIfCancellationRequested();
            output.Write(bytes);
            token.ThrowIfCancellationRequested();
            return;
        }
        if(inode.DataLayout is not (0 or 2))throw new NotSupportedException("Unsupported data layout.");
        ValidateFlatRange(inode);
        const int bufferSize=256*1024;
        byte[] buffer=ArrayPool<byte>.Shared.Rent((int)Math.Min((ulong)bufferSize,Math.Max(1ul,inode.Size)));
        try
        {
            ulong position=0;
            while(position<inode.Size)
            {
                token.ThrowIfCancellationRequested();
                int count=(int)Math.Min((ulong)Math.Min(bufferSize,buffer.Length),inode.Size-position);
                ReadFlat(inode,position,buffer.AsSpan(0,count));output.Write(buffer,0,count);position+=(uint)count;
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    public IReadOnlyList<ErofsDirectoryEntry> ListDirectory(ulong nid,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var inode=ReadInode(nid);
        if((inode.Mode&0xf000)!=0x4000)throw new InvalidDataException("Not a directory inode.");
        if(inode.Size>64*1024*1024)throw new InvalidDataException("Directory scan limit exceeded.");
        if(inode.DataLayout is not (0 or 2))throw new NotSupportedException("Unsupported directory layout.");
        ValidateFlatRange(inode);
        var result=new List<ErofsDirectoryEntry>();var seen=new HashSet<string>(StringComparer.Ordinal);
        byte[] data=new byte[directoryBlock];ulong position=0;
        while(position<inode.Size)
        {
            token.ThrowIfCancellationRequested();
            int count=(int)Math.Min((ulong)data.Length,inode.Size-position);
            ReadFlat(inode,position,data.AsSpan(0,count));position+=(uint)count;
            if(count<12)throw new InvalidDataException("Truncated directory entry.");
            int first=U16(data,8);
            if(first<12||first>=count||first%12!=0)throw new InvalidDataException("Invalid directory table.");
            for(int i=0;i<first;i+=12)
            {
                token.ThrowIfCancellationRequested();
                int start=U16(data,i+8);
                int end=i+12<first?U16(data,i+20):count;
                if(start<first||end<=start||end>count)throw new InvalidDataException("Invalid directory name range.");
                var bytes=data.AsSpan(start,end-start);
                if(i+12==first){int zero=bytes.IndexOf((byte)0);if(zero>=0)bytes=bytes[..zero];}
                if(bytes.Length is <1 or >255||bytes.Contains((byte)0)||bytes.Contains((byte)'/'))
                    throw new InvalidDataException("Invalid directory name.");
                string name;
                try{name=StrictUtf8.GetString(bytes);}
                catch(DecoderFallbackException error){throw new InvalidDataException("Invalid UTF-8 EROFS directory name.",error);}
                if(!seen.Add(name))throw new InvalidDataException("Duplicate directory entry.");
                if(name is "." or "..")continue;
                if(result.Count>=100_000)throw new InvalidDataException("Directory entry limit exceeded.");
                ulong child=U64(data,i);byte type=data[i+10];
                result.Add(new(name,child,type,ReadInode(child)));
            }
        }
        return result.AsReadOnly();
    }
    public byte[] ReadSymbolicLink(ulong nid)
    {
        var inode=ReadInode(nid);
        if((inode.Mode&0xf000)!=0xa000||inode.Size==0||inode.Size>4096)
            throw new InvalidDataException("Invalid symbolic link.");
        ValidateFlatRange(inode);
        var target=new byte[(int)inode.Size];
        ReadFlat(inode,0,target);
        if(target.Contains((byte)0))throw new InvalidDataException("NUL in symbolic link.");
        return target;
    }
    // Validate the entire physical mapping before writing any file data.
    private void ValidateFlatRange(ErofsInode inode)
    {
        if(inode.DataLayout is not (0 or 2))throw new NotSupportedException("Unsupported flat data layout.");
        ulong full=inode.DataLayout==2?inode.Size/info.BlockSize*info.BlockSize:inode.Size;
        if(full!=0)
        {
            if(inode.StartBlock==uint.MaxValue)throw new NotSupportedException("Flat hole not implemented.");
            ulong start=(ulong)inode.StartBlock*info.BlockSize;
            if(start>info.FileSystemBytes||full>info.FileSystemBytes-start)
                throw new InvalidDataException("Flat EROFS data outside image.");
        }
        ulong tailBytes=inode.Size-full;
        if(tailBytes!=0)
        {
            ulong metadataBytes=(uint)inode.InodeBytes+XattrBytes(inode);
            if(inode.InodeOffset>info.FileSystemBytes||metadataBytes>info.FileSystemBytes-inode.InodeOffset)
                throw new InvalidDataException("EROFS inline metadata outside image.");
            ulong tail=inode.InodeOffset+metadataBytes;
            if(tailBytes>info.FileSystemBytes-tail||tailBytes>info.BlockSize-tail%info.BlockSize)
                throw new InvalidDataException("Inline EROFS tail outside metadata block.");
        }
    }
    private void ReadFlat(ErofsInode inode,ulong position,Span<byte> data)
    {
        if(inode.DataLayout is not (0 or 2))throw new NotSupportedException("Compressed or chunked inode data is not implemented.");
        if(position>inode.Size||(ulong)data.Length>inode.Size-position)throw new InvalidDataException("Invalid file range.");
        ulong full=inode.DataLayout==2?inode.Size/info.BlockSize*info.BlockSize:inode.Size;
        if(position<full)
        {
            if(inode.StartBlock==uint.MaxValue)throw new NotSupportedException("Flat hole not implemented.");
            int count=(int)Math.Min((ulong)data.Length,full-position);
            ulong offset=checked((ulong)inode.StartBlock*info.BlockSize+position);
            ReadAt(image,offset,data[..count],info.FileSystemBytes);
            position+=(uint)count;data=data[count..];
        }
        if(!data.IsEmpty)
        {
            ulong xattrs=inode.XattrCount==0?0ul:12ul+4ul*((ulong)inode.XattrCount-1);
            ulong tail=checked(inode.InodeOffset+(uint)inode.InodeBytes+xattrs);
            ulong offset=checked(tail+position-full);
            if(offset/info.BlockSize!=tail/info.BlockSize||(ulong)data.Length>info.BlockSize-offset%info.BlockSize)
                throw new InvalidDataException("Inline tail crosses metadata block.");
            ReadAt(image,offset,data,info.FileSystemBytes);
        }
    }
}
