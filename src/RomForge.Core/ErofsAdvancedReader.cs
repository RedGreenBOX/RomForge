using System.Buffers;
using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

public sealed record ErofsXattr(byte NamespaceIndex,string NameHex,string ValueBase64,bool Shared);
public sealed record ErofsLegacyCluster(ulong LogicalOffset,uint PhysicalBlock,int DecodedBytes,bool Compressed,int PhysicalBlocks=1);
public sealed partial class ErofsFlatReader
{
    private ulong XattrBytes(ErofsInode inode)=>inode.XattrCount==0?0ul:12ul+4ul*((ulong)inode.XattrCount-1);

    // Names and values remain raw bytes; long name prefixes and metabox are not guessed.
    public IReadOnlyList<ErofsXattr> ReadXattrs(ulong nid)
    {
        var inode=ReadInode(nid);
        if(inode.XattrCount==0)return Array.Empty<ErofsXattr>();
        if((info.CompatibleFeatures&0x28)!=0)
            throw new NotSupportedException("Shared xattr body or metabox semantics unsupported.");
        ulong length=XattrBytes(inode);
        byte[] body=new byte[(int)length];
        ReadAt(image,inode.InodeOffset+(uint)inode.InodeBytes,body,info.FileSystemBytes);
        int shared=body[4],pos=12+4*shared;
        if(pos>body.Length)throw new InvalidDataException("Invalid shared xattr count.");
        var result=new List<ErofsXattr>();var seen=new HashSet<(byte,string)>();
        const int attributeBudget=4*1024*1024;
        int attributeBytes=0;
        void Add(ReadOnlySpan<byte> entry,bool isShared)
        {
            int n=entry[0];byte index=entry[1];int v=U16(entry,2);
            if(index is <1 or >6)throw new NotSupportedException("Unknown or long xattr namespace.");
            if(n+v>entry.Length-4)throw new InvalidDataException("Truncated EROFS xattr.");
            if(entry.Slice(4,n).Contains((byte)0))throw new InvalidDataException("Invalid xattr name.");
            if(n+v>attributeBudget-attributeBytes||result.Count>=65536)
                throw new InvalidDataException("EROFS xattr evidence limit exceeded.");
            attributeBytes+=n+v;
            string name=Convert.ToHexStringLower(entry.Slice(4,n));
            if(!seen.Add((index,name)))throw new InvalidDataException("Duplicate xattr.");
            result.Add(new(index,name,Convert.ToBase64String(entry.Slice(4+n,v)),isShared));
        }
        int EntryBytes(ReadOnlySpan<byte> h)=>(4+h[0]+U16(h,2)+3)&~3;
        Span<byte> sb=stackalloc byte[128];ReadAt(image,1024,sb,info.FileSystemBytes);
        uint sharedBlock=U32(sb,44);
        Span<byte> header=stackalloc byte[4];
        for(int i=0;i<shared;i++)
        {
            if(sharedBlock==0||sharedBlock>=info.BlockCount)throw new InvalidDataException("Invalid shared xattr area.");
            ulong offset=(ulong)sharedBlock*info.BlockSize+4ul*U32(body,12+4*i);
            ReadAt(image,offset,header,info.FileSystemBytes);
            byte[] item=new byte[EntryBytes(header)];
            ReadAt(image,offset,item,info.FileSystemBytes);Add(item,true);
        }
        while(pos<body.Length)
        {
            if(body.Length-pos<4)throw new InvalidDataException("Truncated inline xattr header.");
            int size=EntryBytes(body.AsSpan(pos,4));
            if(size>body.Length-pos)throw new InvalidDataException("Truncated inline xattr.");
            Add(body.AsSpan(pos,size),false);pos+=size;
        }
        return result.AsReadOnly();
    }

    // Full indexes: 4KiB logical clusters, LZ4, zero padding, ordinary
    // physical extents. No fragments, partial references or alternate codecs.
    public IReadOnlyList<ErofsLegacyCluster> ReadLegacyClusters(ulong nid,CancellationToken token=default)
    {
        var inode=ReadInode(nid);
        if(inode.DataLayout!=1||info.BlockSize!=4096||(info.IncompatibleFeatures&1)==0)
            throw new NotSupportedException("Expected full 4KiB LZ4 index with zero padding.");
        ulong offset=checked((inode.InodeOffset+(uint)inode.InodeBytes+XattrBytes(inode)+7)&~7ul);
        Span<byte> header=stackalloc byte[8];ReadAt(image,offset,header,info.FileSystemBytes);
        ushort advise=U16(header,4);
        bool big=(advise&2)!=0;
        if((advise&~2)!=0||header[6]!=0||header[7]!=0||U32(header,0)!=0||
            (big&&(info.IncompatibleFeatures&2)==0))
            throw new NotSupportedException("Unsupported full compressed map header.");
        ulong count=inode.Size/4096+(inode.Size%4096==0?0ul:1ul);
        if(count==0||count>1_000_000)throw new InvalidDataException("Invalid compressed index count.");
        ulong index=checked(offset+16);
        if(index>info.FileSystemBytes||count>(info.FileSystemBytes-index)/8)
            throw new InvalidDataException("Compressed index outside image.");
        var heads=new List<(ulong Logical,uint Physical,bool Compressed,int Blocks)>();
        ulong last=0;bool compressed=false;
        Span<byte> row=stackalloc byte[8];
        for(ulong i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            ReadAt(image,index+i*8,row,info.FileSystemBytes);
            ushort type=U16(row,0),clusterOffset=U16(row,2);
            if(type>2||clusterOffset>=4096)
                throw new NotSupportedException("Partial or alternate full index.");
            if(type==2)
            {
                if(heads.Count==0||!compressed||clusterOffset!=0||i-last>2047)
                    throw new InvalidDataException("Invalid NONHEAD cluster reference.");
                ushort delta=U16(row,4);
                if((delta&2048)!=0)
                {
                    int blocks=delta&2047;
                    if(!big||i-last!=1||blocks is <1 or >1024)
                        throw new NotSupportedException("Unsupported physical cluster count.");
                    var head=heads[^1];heads[^1]=(head.Logical,head.Physical,head.Compressed,blocks);
                }
                else if(delta!=i-last||(big&&i-last==1))
                    throw new InvalidDataException("Invalid NONHEAD lookback or missing CBLKCNT.");
                continue;
            }
            ulong logical=i*4096+clusterOffset;
            uint block=U32(row,4);
            // Some writers emit a final PLAIN index pointing at EOF, not data.
            if(logical==inode.Size&&type==0&&block==0&&i+1==count)break;
            if(logical>=inode.Size||block==0||block>=info.BlockCount||
                (heads.Count==0&&logical!=0))
                throw new InvalidDataException("Invalid compressed head.");
            compressed=type==1;last=i;
            heads.Add((logical,block,compressed,1));
        }
        if(heads.Count==0)throw new InvalidDataException("Missing compressed head.");
        var result=new List<ErofsLegacyCluster>();
        var physical=new List<(ulong Start,ulong End)>();
        for(int i=0;i<heads.Count;i++)
        {
            var head=heads[i];ulong end=i+1<heads.Count?heads[i+1].Logical:inode.Size;
            ulong bytes=end-head.Logical;
            if(bytes==0||bytes>16*1024*1024||(!head.Compressed&&(bytes>4096||head.Blocks!=1))||
                (ulong)head.Blocks>info.BlockCount-head.Physical)
                throw new NotSupportedException("Unsupported decoded or physical cluster size.");
            physical.Add((head.Physical,(ulong)head.Physical+(uint)head.Blocks));
            result.Add(new(head.Logical,head.Physical,(int)bytes,head.Compressed,head.Blocks));
        }
        ulong previous=0;
        foreach(var range in physical.OrderBy(r=>r.Start))
        {
            if(range.Start<previous)throw new NotSupportedException("Shared/overlapping physical cluster.");
            previous=range.End;
        }
        return result.AsReadOnly();
    }

    private void CopyLegacyCompressed(ErofsInode inode,Stream output,CancellationToken token)
    {
        if(TryCopyWholeFragment(inode,output,token))return;
        var clusters=inode.DataLayout==3?ReadCompactClusters(inode.Nid,token):ReadLegacyClusters(inode.Nid,token);
        foreach(var cluster in clusters)
        {
            token.ThrowIfCancellationRequested();
            int physicalBytes=checked(cluster.PhysicalBlocks*4096);
            byte[] block=ArrayPool<byte>.Shared.Rent(physicalBytes);
            try
            {
                ReadAt(image,(ulong)cluster.PhysicalBlock*4096,block.AsSpan(0,physicalBytes),info.FileSystemBytes);
                if(!cluster.Compressed){output.Write(block,0,cluster.DecodedBytes);continue;}
                int start=0;while(start<physicalBytes&&block[start]==0)start++;
                if(start==physicalBytes)throw new InvalidDataException("Missing LZ4 payload.");
                byte[] decoded=ArrayPool<byte>.Shared.Rent(cluster.DecodedBytes);
                try
                {
                    var span=decoded.AsSpan(0,cluster.DecodedBytes);
                    int actual=Lz4BlockDecoder.DecodeInto(block.AsSpan(start,physicalBytes-start),span,token);
                    if(actual!=span.Length)throw new InvalidDataException("LZ4 decoded length mismatch.");
                    output.Write(span);
                }
                finally{ArrayPool<byte>.Shared.Return(decoded);}
            }
            finally{ArrayPool<byte>.Shared.Return(block);}
        }
    }
}
