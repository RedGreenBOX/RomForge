using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

public sealed record ErofsXattr(byte NamespaceIndex,string NameHex,string ValueBase64,bool Shared);
public sealed record ErofsLegacyCluster(ulong LogicalOffset,uint PhysicalBlock,int DecodedBytes,bool Compressed);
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
        void Add(ReadOnlySpan<byte> entry,bool isShared)
        {
            int n=entry[0];byte index=entry[1];int v=U16(entry,2);
            if(index is <1 or >6)throw new NotSupportedException("Unknown or long xattr namespace.");
            if(n+v>entry.Length-4)throw new InvalidDataException("Truncated EROFS xattr.");
            if(entry.Slice(4,n).Contains((byte)0))throw new InvalidDataException("Invalid xattr name.");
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

    // Narrow supported subset: full indexes, block-sized logical clusters, aligned
    // HEAD/PLAIN, one physical block per cluster, LZ4 leading zero padding.
    // Reject all other advise bits, compact indexes and partial references.
    public IReadOnlyList<ErofsLegacyCluster> ReadLegacyClusters(ulong nid,CancellationToken token=default)
    {
        var inode=ReadInode(nid);
        if(inode.DataLayout!=1)throw new NotSupportedException("Expected full compressed index layout.");
        if(info.BlockSize!=4096||(info.IncompatibleFeatures&1)==0)
            throw new NotSupportedException("Expected 4KiB clusters and leading-zero padding.");
        ulong offset=checked((inode.InodeOffset+(uint)inode.InodeBytes+XattrBytes(inode)+7)&~7ul);
        Span<byte> header=stackalloc byte[8];ReadAt(image,offset,header,info.FileSystemBytes);
        if(U16(header,4)!=0||header[6]!=0||header[7]!=0||U32(header,0)!=0)
            throw new NotSupportedException("Unsupported compressed map header.");
        ulong count=inode.Size/4096+(inode.Size%4096==0?0ul:1ul);
        if(count==0||count>1_000_000)throw new InvalidDataException("Invalid compressed index count.");
        ulong index=checked(offset+16);
        if(index>info.FileSystemBytes||count>(info.FileSystemBytes-index)/8)
            throw new InvalidDataException("Compressed index outside image.");
        var heads=new List<(ulong Logical,uint Physical,bool Compressed)>();
        ulong last=0;bool compressed=false;
        Span<byte> row=stackalloc byte[8];
        for(ulong i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            ReadAt(image,index+i*8,row,info.FileSystemBytes);
            ushort advise=U16(row,0),clusterOffset=U16(row,2);
            if(advise>2||clusterOffset!=0)
                throw new NotSupportedException("Unaligned, partial or alternate compressed index.");
            if(advise==2)
            {
                if(heads.Count==0||!compressed||i-last>2047||U16(row,4)!=i-last)
                    throw new InvalidDataException("Invalid NONHEAD cluster reference.");
                continue;
            }
            uint block=U32(row,4);
            if(block==0||block>=info.BlockCount)throw new InvalidDataException("Invalid physical cluster.");
            compressed=advise==1;last=i;
            heads.Add((i*4096,block,compressed));
        }
        var result=new List<ErofsLegacyCluster>();
        for(int i=0;i<heads.Count;i++)
        {
            var head=heads[i];ulong end=i+1<heads.Count?heads[i+1].Logical:inode.Size;
            ulong bytes=end-head.Logical;
            if(bytes==0||bytes>16*1024*1024||(!head.Compressed&&bytes>4096))
                throw new NotSupportedException("Unsupported decoded cluster size.");
            result.Add(new(head.Logical,head.Physical,(int)bytes,head.Compressed));
        }
        return result.AsReadOnly();
    }

    private void CopyLegacyCompressed(ErofsInode inode,Stream output,CancellationToken token)
    {
        var clusters=inode.DataLayout==3?ReadCompactClusters(inode.Nid,token):ReadLegacyClusters(inode.Nid,token);
        byte[] block=new byte[4096];
        foreach(var cluster in clusters)
        {
            token.ThrowIfCancellationRequested();
            ReadAt(image,(ulong)cluster.PhysicalBlock*4096,block,info.FileSystemBytes);
            if(!cluster.Compressed){output.Write(block,0,cluster.DecodedBytes);continue;}
            int start=0;while(start<block.Length&&block[start]==0)start++;
            if(start==block.Length)throw new InvalidDataException("Missing LZ4 payload.");
            byte[] decoded=Lz4BlockDecoder.Decode(block.AsSpan(start),cluster.DecodedBytes);
            output.Write(decoded);
        }
    }
}
