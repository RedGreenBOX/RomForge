using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

public sealed partial class ErofsFlatReader
{
    // Whole-file fragment: high bit of the aligned map header identifies
    // a byte range in the superblock's special packed inode.
    private bool TryCopyWholeFragment(ErofsInode inode,Stream output,CancellationToken token)
    {
        if((info.IncompatibleFeatures&0x20)==0)return false;
        ulong offset=checked((inode.InodeOffset+(uint)inode.InodeBytes+XattrBytes(inode)+7)&~7ul);
        Span<byte> map=stackalloc byte[8];ReadAt(image,offset,map,info.FileSystemBytes);
        ulong encoded=U64(map,0);
        if((encoded&(1ul<<63))==0)return false;
        ulong start=encoded&~(1ul<<63);
        Span<byte> sb=stackalloc byte[128];ReadAt(image,1024,sb,info.FileSystemBytes);
        ulong packedNid=U64(sb,96);
        if(packedNid==0||packedNid==inode.Nid)throw new InvalidDataException("Invalid packed inode reference.");
        var packed=ReadInode(packedNid);
        if((packed.Mode&0xf000)!=0x8000||packed.DataLayout is not (0 or 2))
            throw new NotSupportedException("Only flat packed inode fragments supported.");
        if(start>packed.Size||inode.Size>packed.Size-start)throw new InvalidDataException("Fragment outside packed inode.");
        ValidateFlatRange(packed);
        byte[] buffer=new byte[info.BlockSize];
        ulong left=inode.Size;
        while(left>0)
        {
            token.ThrowIfCancellationRequested();
            int n=(int)Math.Min(left,info.BlockSize-start%info.BlockSize);
            ReadFlat(packed,start,buffer.AsSpan(0,n));output.Write(buffer,0,n);
            start+=(uint)n;left-=(uint)n;
        }
        return true;
    }
}
