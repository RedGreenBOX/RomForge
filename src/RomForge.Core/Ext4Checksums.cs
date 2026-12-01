using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>EXT4 CRC32C (Castagnoli) running state, without final complement.
/// Supported checksum structures for classic EXT4 metadata.</summary>
public static class Ext4Checksums
{
    private static readonly uint[] Table=CreateTable();
    private static uint[] CreateTable()
    {
        var table=new uint[256];
        for(uint i=0;i<256;i++)
        {
            uint v=i;
            for(int j=0;j<8;j++)v=(v>>1)^((v&1)!=0?0x82f63b78u:0);
            table[i]=v;
        }
        return table;
    }
    public static uint Update(uint state,ReadOnlySpan<byte> bytes)
    {
        if(System.Runtime.Intrinsics.X86.Sse42.X64.IsSupported)
        {
            while(bytes.Length>=8)
            {
                state=(uint)System.Runtime.Intrinsics.X86.Sse42.X64.Crc32(state,BinaryPrimitives.ReadUInt64LittleEndian(bytes));
                bytes=bytes[8..];
            }
        }
        else if(System.Runtime.Intrinsics.Arm.Crc32.Arm64.IsSupported)
        {
            while(bytes.Length>=8)
            {
                state=System.Runtime.Intrinsics.Arm.Crc32.Arm64.ComputeCrc32C(state,BinaryPrimitives.ReadUInt64LittleEndian(bytes));
                bytes=bytes[8..];
            }
        }
        if(System.Runtime.Intrinsics.X86.Sse42.IsSupported)
        {
            while(bytes.Length>=4)
            {
                state=System.Runtime.Intrinsics.X86.Sse42.Crc32(state,BinaryPrimitives.ReadUInt32LittleEndian(bytes));bytes=bytes[4..];
            }
            foreach(byte b in bytes)state=System.Runtime.Intrinsics.X86.Sse42.Crc32(state,b);
        }
        else if(System.Runtime.Intrinsics.Arm.Crc32.IsSupported)
        {
            while(bytes.Length>=4)
            {
                state=System.Runtime.Intrinsics.Arm.Crc32.ComputeCrc32C(state,BinaryPrimitives.ReadUInt32LittleEndian(bytes));bytes=bytes[4..];
            }
            foreach(byte b in bytes)state=System.Runtime.Intrinsics.Arm.Crc32.ComputeCrc32C(state,b);
        }
        else foreach(byte b in bytes)state=Table[(state^b)&255]^(state>>8);
        return state;
    }
    internal static uint AddNumber(uint seed,uint number)
    {
        Span<byte> bytes=stackalloc byte[4];BinaryPrimitives.WriteUInt32LittleEndian(bytes,number);
        return Update(seed,bytes);
    }
    private static uint Zero16(uint seed)
    {
        Span<byte> zero=stackalloc byte[2];zero.Clear();return Update(seed,zero);
    }
    public static void VerifySuperblock(ReadOnlySpan<byte> sb)
    {
        if(sb.Length!=1024||sb[0x175]!=1)
            throw new NotSupportedException("Unsupported EXT4 checksum algorithm or superblock size.");
        if(Update(uint.MaxValue,sb[..0x3fc])!=BinaryPrimitives.ReadUInt32LittleEndian(sb[0x3fc..]))
            throw new InvalidDataException("EXT4 superblock CRC32C mismatch.");
    }
    public static void VerifyGroup(uint seed,uint group,ReadOnlySpan<byte> descriptor)
    {
        if(descriptor.Length<32)throw new InvalidDataException("Truncated group descriptor.");
        uint value=Update(AddNumber(seed,group),descriptor[..30]);
        value=Zero16(value);value=Update(value,descriptor[32..]);
        if((ushort)value!=BinaryPrimitives.ReadUInt16LittleEndian(descriptor[30..]))
            throw new InvalidDataException("EXT4 group descriptor CRC32C mismatch: "+group);
    }
    public static void VerifyInode(uint seed,uint inode,ReadOnlySpan<byte> raw)
    {
        if(raw.Length<128)throw new InvalidDataException("Truncated inode.");
        int extra=raw.Length>128?BinaryPrimitives.ReadUInt16LittleEndian(raw[128..]):0;
        if(extra%4!=0||extra>raw.Length-128)throw new InvalidDataException("Invalid inode extra size.");
        bool high=extra>=4;
        uint generation=BinaryPrimitives.ReadUInt32LittleEndian(raw[100..]);
        uint value=Update(AddNumber(AddNumber(seed,inode),generation),raw[..124]);
        value=Zero16(value);
        if(high)
        {
            value=Update(value,raw.Slice(126,4));value=Zero16(value);
            value=Update(value,raw[132..]);
        }
        else value=Update(value,raw[126..]);
        uint stored=BinaryPrimitives.ReadUInt16LittleEndian(raw[124..]);
        if(high)stored|=(uint)BinaryPrimitives.ReadUInt16LittleEndian(raw[130..])<<16;
        else value&=0xffff;
        if(value!=stored)throw new InvalidDataException("EXT4 inode CRC32C mismatch: "+inode);
    }

    public static uint InodeSeed(uint seed,uint inode,uint generation)=>AddNumber(AddNumber(seed,inode),generation);
    public static void SetSuperblock(Span<byte> sb)
    {
        if(sb.Length!=1024)throw new ArgumentException("Invalid superblock size.");
        sb[0x175]=1;
        BinaryPrimitives.WriteUInt32LittleEndian(sb[0x3fc..],Update(uint.MaxValue,sb[..0x3fc]));
    }
    public static void SetGroup(uint seed,uint group,Span<byte> desc)
    {
        if(desc.Length<32)throw new ArgumentException("Invalid group descriptor.");
        desc.Slice(30,2).Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(desc[30..],(ushort)Update(AddNumber(seed,group),desc));
    }
    public static void SetInode(uint seed,uint inode,Span<byte> raw)
    {
        if(raw.Length<132||BinaryPrimitives.ReadUInt16LittleEndian(raw[128..])<4)
            throw new ArgumentException("Extended Linux inode required.");
        raw.Slice(124,2).Clear();raw.Slice(130,2).Clear();
        uint value=Update(InodeSeed(seed,inode,BinaryPrimitives.ReadUInt32LittleEndian(raw[100..])),raw);
        BinaryPrimitives.WriteUInt16LittleEndian(raw[124..],(ushort)value);
        BinaryPrimitives.WriteUInt16LittleEndian(raw[130..],(ushort)(value>>16));
    }
    public static uint Bitmap(uint seed,ReadOnlySpan<byte> bitmap,int bits)
    {
        if(bits<=0||bits%8!=0||bits/8>bitmap.Length)throw new NotSupportedException("Unsupported bitmap geometry.");
        return Update(seed,bitmap[..(bits/8)]);
    }
    public static void VerifyBitmap(uint seed,ReadOnlySpan<byte> bitmap,int bits,ReadOnlySpan<byte> desc,bool inode)
    {
        int lo=inode?26:24,hi=inode?58:56;
        uint expected=BinaryPrimitives.ReadUInt16LittleEndian(desc[lo..]),actual=Bitmap(seed,bitmap,bits);
        if(desc.Length>=64)expected|=(uint)BinaryPrimitives.ReadUInt16LittleEndian(desc[hi..])<<16;
        else actual&=0xffff;
        if(actual!=expected)throw new InvalidDataException(inode?"EXT4 inode bitmap CRC32C mismatch.":"EXT4 block bitmap CRC32C mismatch.");
    }
    private static int ExtentTail(ReadOnlySpan<byte> node)
    {
        if(node.Length<16||BinaryPrimitives.ReadUInt16LittleEndian(node)!=0xf30a)throw new InvalidDataException("Invalid extent node.");
        int max=BinaryPrimitives.ReadUInt16LittleEndian(node[4..]),tail=12+12*max;
        if(max==0||tail>node.Length-4)throw new InvalidDataException("Invalid extent checksum offset.");
        return tail;
    }
    public static void SetExtent(uint inodeSeed,Span<byte> node)
    {
        int tail=ExtentTail(node);
        BinaryPrimitives.WriteUInt32LittleEndian(node[tail..],Update(inodeSeed,node[..tail]));
    }
    public static void VerifyExtent(uint inodeSeed,ReadOnlySpan<byte> node)
    {
        int tail=ExtentTail(node);
        if(Update(inodeSeed,node[..tail])!=BinaryPrimitives.ReadUInt32LittleEndian(node[tail..]))
            throw new InvalidDataException("EXT4 extent CRC32C mismatch.");
    }
    public static void SetDirectory(uint inodeSeed,Span<byte> block)
    {
        int tail=block.Length-12;
        block[tail..].Clear();BinaryPrimitives.WriteUInt16LittleEndian(block[(tail+4)..],12);
        block[tail+7]=0xde;
        BinaryPrimitives.WriteUInt32LittleEndian(block[(tail+8)..],Update(inodeSeed,block[..tail]));
    }
    public static void VerifyDirectory(uint inodeSeed,ReadOnlySpan<byte> block)
    {
        int tail=block.Length-12;
        if(tail<0||BinaryPrimitives.ReadUInt32LittleEndian(block[tail..])!=0||
            BinaryPrimitives.ReadUInt16LittleEndian(block[(tail+4)..])!=12||block[tail+6]!=0||block[tail+7]!=0xde||
            Update(inodeSeed,block[..tail])!=BinaryPrimitives.ReadUInt32LittleEndian(block[(tail+8)..]))
            throw new InvalidDataException("EXT4 directory leaf CRC32C mismatch.");
    }
    private static uint Xattr(uint seed,ulong physical,ReadOnlySpan<byte> block)
    {
        Span<byte> number=stackalloc byte[8];BinaryPrimitives.WriteUInt64LittleEndian(number,physical);
        Span<byte> zero=stackalloc byte[4];zero.Clear();
        uint crc=Update(Update(seed,number),block[..16]);
        return Update(Update(crc,zero),block[20..]);
    }
    public static void SetXattr(uint seed,ulong physical,Span<byte> block)
        =>BinaryPrimitives.WriteUInt32LittleEndian(block[16..],Xattr(seed,physical,block));
    public static void VerifyXattr(uint seed,ulong physical,ReadOnlySpan<byte> block)
    {
        if(Xattr(seed,physical,block)!=BinaryPrimitives.ReadUInt32LittleEndian(block[16..]))
            throw new InvalidDataException("EXT4 xattr block CRC32C mismatch.");
    }
}
