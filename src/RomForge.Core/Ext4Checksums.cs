using System.Buffers.Binary;
namespace RomForge.Core;

/// <summary>EXT4 CRC32C (Castagnoli) running state, without final complement.
/// Scope: superblock, group descriptor and Linux inode verification.</summary>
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
        foreach(byte b in bytes)state=Table[(state^b)&255]^(state>>8);
        return state;
    }
    private static uint AddNumber(uint seed,uint number)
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
}
