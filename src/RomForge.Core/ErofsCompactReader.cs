using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

/// <summary>Restricted compact EROFS compressed indexes: aligned logical heads, bounded physical extents,
/// 4 KiB clusters, LZ4, no inline tails or fragments.</summary>
public sealed partial class ErofsFlatReader
{
    public IReadOnlyList<ErofsLegacyCluster> ReadCompactClusters(ulong nid,CancellationToken token=default)
    {
        var inode=ReadInode(nid);
        if(inode.DataLayout!=3||info.BlockSize!=4096||(info.IncompatibleFeatures&1)==0)
            throw new NotSupportedException("Expected compact 4 KiB LZ4 layout with zero padding.");
        ulong h=checked((inode.InodeOffset+(uint)inode.InodeBytes+XattrBytes(inode)+7)&~7ul);
        Span<byte> header=stackalloc byte[8];ReadAt(image,h,header,info.FileSystemBytes);
        ushort advise=U16(header,4);
        bool big=(advise&6)==6;
        if((advise&~7)!=0||((advise&6)!=0&&!big)||(big&&(info.IncompatibleFeatures&2)==0)||
            U32(header,0)!=0||header[6]!=0||header[7]!=0)
            throw new NotSupportedException("Unsupported compact flags, tail, fragment or algorithm.");
        ulong count=inode.Size/4096+(inode.Size%4096==0?0ul:1ul);
        if(count==0||count>1_000_000)throw new InvalidDataException("Invalid compact index count.");
        ulong first=checked(h+8);
        ulong prefix=((32-first%32)%32)/4;
        ulong middle=(advise&1)!=0&&count>prefix?(count-prefix)/16*16:0;
        var heads=new List<(ulong Logical,uint Physical,bool Compressed,int Blocks)>();
        var physical=new List<(ulong Start,ulong End)>();
        ulong last=0;
        // Each pack stores two 16-bit fields or sixteen 14-bit fields,
        // followed by a 32-bit physical base. Ignore padding beyond EOF.
        byte[] pack=new byte[32];ulong cached=ulong.MaxValue;int cachedBytes=0;
        for(ulong lcn=0;lcn<count;lcn++)
        {
            token.ThrowIfCancellationRequested();
            ulong pos;int width;
            if(lcn<prefix){pos=checked(first+lcn*4);width=4;}
            else if(lcn-prefix<middle){pos=checked(first+prefix*4+(lcn-prefix)*2);width=2;}
            else{pos=checked(first+prefix*4+middle*2+(lcn-prefix-middle)*4);width=4;}
            int slots=width==4?2:16,packBytes=slots*width,encodedBits=(packBytes-4)*8/slots;
            ulong packOffset=pos-pos%(uint)packBytes;
            if(cached!=packOffset||cachedBytes!=packBytes)
            {
                ReadAt(image,packOffset,pack.AsSpan(0,packBytes),info.FileSystemBytes);
                cached=packOffset;cachedBytes=packBytes;
            }
            int index=(int)((pos-packOffset)/(uint)width);
            (int Type,int Value) Decode(int n)
            {
                int bit=n*encodedBits;int value=0;
                for(int j=0;j<14;j++)
                    value|=((pack[(bit+j)/8]>>((bit+j)%8))&1)<<j;
                return(value>>12,value&4095);
            }
            var row=Decode(index);
            if(row.Type==2)
            {
                if(heads.Count==0||!heads[^1].Compressed||lcn-last>2047)
                    throw new InvalidDataException("Compact NONHEAD without supported head.");
                int distance=row.Value;
                if((distance&2048)!=0)
                {
                    int blocks=distance&2047;
                    if(!big||lcn-last!=1||blocks is <1 or >1024)
                        throw new InvalidDataException("Invalid compact CBLKCNT.");
                    var head=heads[^1];
                    heads[^1]=(head.Logical,head.Physical,head.Compressed,blocks);
                    distance=1;
                }
                else if(index==slots-1)
                {
                    var preceding=Decode(index-1);
                    distance=preceding.Type==2?((preceding.Value&2048)!=0?2:preceding.Value+1):1;
                    if(row.Value==0)throw new InvalidDataException("Invalid terminal compact lookahead.");
                }
                if(distance!=(int)(lcn-last)||(big&&distance==1&&(row.Value&2048)==0))throw new InvalidDataException("Invalid compact lookback.");
                continue;
            }
            if(row.Type is not (0 or 1)||row.Value!=0)
                throw new NotSupportedException("Unaligned or alternate compact head.");
            // Compact packs have different base semantics with big pclusters.
            // Walk backward over earlier logical heads, counting physical blocks.
            ulong increment=big?0ul:1ul;
            int cursor=index;
            while(cursor>0)
            {
                var prior=Decode(--cursor);
                if(prior.Type==2)
                {
                    int lo=prior.Value;
                    if(big)
                    {
                        if((lo&2048)!=0)
                        {
                            int blocks=lo&2047;
                            if(blocks is <1 or >1024)throw new InvalidDataException("Invalid compact physical count.");
                            increment+=(uint)blocks;cursor--;continue;
                        }
                        if(lo<=1)throw new InvalidDataException("Invalid big pcluster lookback.");
                        cursor-=lo-2;continue;
                    }
                    if(lo==0||(lo&2048)!=0)throw new InvalidDataException("Invalid compact lookback.");
                    cursor-=lo;
                    if(cursor>=0)increment++;
                }
                else if(prior.Type is 0 or 1)increment++;
                else throw new NotSupportedException("Alternate compact cluster type.");
            }
            ulong block=(ulong)U32(pack,packBytes-4)+increment;
            if(block==0||block>=info.BlockCount||block>uint.MaxValue)
                throw new InvalidDataException("Invalid compact physical block.");
            last=lcn;heads.Add((lcn*4096,(uint)block,row.Type==1,1));
        }
        var result=new List<ErofsLegacyCluster>();
        for(int i=0;i<heads.Count;i++)
        {
            var head=heads[i];ulong end=i+1<heads.Count?heads[i+1].Logical:inode.Size;
            ulong n=end-head.Logical;
            if(n==0||n>16*1024*1024||(!head.Compressed&&(n>4096||head.Blocks!=1))||
                (ulong)head.Blocks>info.BlockCount-head.Physical)
                throw new NotSupportedException("Unsupported compact decoded extent size.");
            physical.Add((head.Physical,(ulong)head.Physical+(uint)head.Blocks));
            result.Add(new(head.Logical,head.Physical,(int)n,head.Compressed,head.Blocks));
        }
        ulong previous=0;
        foreach(var range in physical.OrderBy(x=>x.Start))
        {
            if(range.Start<previous)throw new NotSupportedException("Overlapping compact physical extents.");
            previous=range.End;
        }
        if(result.Count==0||result[0].LogicalOffset!=0)throw new InvalidDataException("Missing first compact head.");
        return result.AsReadOnly();
    }
}
