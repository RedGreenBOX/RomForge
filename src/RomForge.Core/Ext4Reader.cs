using System.Buffers;
using System.Text;
using static RomForge.Core.FileSystemInspector;
namespace RomForge.Core;

public sealed record Ext4Inode(uint Number,ushort Mode,uint Uid,uint Gid,ulong Size,uint Flags,ushort Links);
public sealed record Ext4Xattr(byte NamespaceIndex,string NameHex,string ValueBase64);
public sealed record Ext4XattrInventory(IReadOnlyList<Ext4Xattr> Inline,bool ExternalBlockPresent);
public sealed record Ext4DirectoryEntry(string Name,uint InodeNumber,byte Type,Ext4Inode Inode);

/// <summary>Restricted read-only EXT4 reader; legacy direct blocks and bounded extent trees. Optional metadata cache requires a stable source. Not thread-safe.</summary>
public sealed class Ext4Reader
{
    private readonly Stream image;
    private readonly FileSystemInfo info;
    private readonly uint perGroup, inodeSize, descSize;
    private readonly ulong descriptorStart;
    private readonly bool wide,hasType,metadataCsum;
    private readonly uint checksumSeed,blocksPerGroup;
    private readonly MetadataCache<uint,ulong>? groupCache;
    private readonly MetadataCache<uint,byte[]>? inodeCache;
    // At most 128 maps of 256 entries (roughly 1 MiB of tuple data).
    // Only completed, validated maps of stable images are retained.
    private const int MaxCachedMapEntries=256;
    private readonly MetadataCache<uint,IReadOnlyList<(ulong Logical,ulong Count,ulong Physical,bool Zero)>>? mapCache;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    public Ext4Reader(Stream image,bool cacheMetadata=false):this(image,FileSystemInspector.Read(image),cacheMetadata){}
    internal Ext4Reader(Stream image,FileSystemInfo inspected,bool cacheMetadata)
    {
        this.image=image;info=inspected;
        if(info.Format!="EXT")throw new InvalidDataException("Expected EXT.");
        // FILETYPE, EXTENTS, 64BIT, FLEX_BG, CSUM_SEED. Reject recovery, META_BG, encryption, inline data etc.
        if((info.IncompatibleFeatures&~0x22c2u)!=0||(info.ReadOnlyFeatures.GetValueOrDefault()&0x200)!=0)
            throw new NotSupportedException("Unsupported EXT features or pending journal recovery.");
        if(info.BlockSize>32768)throw new NotSupportedException("64 KiB EXT blocks are not implemented.");
        Span<byte> sb=stackalloc byte[1024];ReadAt(image,1024,sb,info.FileSystemBytes);
        metadataCsum=(info.ReadOnlyFeatures.GetValueOrDefault()&0x400)!=0;
        if(metadataCsum)
        {
            Ext4Checksums.VerifySuperblock(sb);
            checksumSeed=(info.IncompatibleFeatures&0x2000)!=0?U32(sb,0x270):Ext4Checksums.Update(uint.MaxValue,sb.Slice(104,16));
            if(U32(sb,72)!=0)throw new NotSupportedException("Metadata checksums require Linux inode layout.");
        }
        blocksPerGroup=U32(sb,32);
        perGroup=U32(sb,40);inodeSize=U32(sb,76)==0?128u:U16(sb,88);
        wide=(info.IncompatibleFeatures&0x80)!=0;hasType=(info.IncompatibleFeatures&2)!=0;
        descSize=wide?U16(sb,254):32u;
        if(descSize<(wide?64:32)||descSize>info.BlockSize||descSize%8!=0)throw new InvalidDataException("Invalid group descriptor size.");
        uint first=U32(sb,20);
        if(first!=(info.BlockSize==1024?1u:0u))throw new InvalidDataException("Invalid first data block.");
        descriptorStart=(ulong)(first+1)*info.BlockSize;
        if(info.BlockCount<=first||blocksPerGroup>info.BlockSize*8u||perGroup>info.BlockSize*8u)
            throw new InvalidDataException("Invalid EXT block or inode bitmap geometry.");
        ulong dataBlocks=info.BlockCount-first;
        ulong groups=(dataBlocks-1)/blocksPerGroup+1;
        ulong inodeGroups=(info.InodeCount-1)/perGroup+1;
        if(inodeGroups>groups||descriptorStart>info.FileSystemBytes||
            groups>(info.FileSystemBytes-descriptorStart)/descSize)
            throw new InvalidDataException("EXT group descriptors outside filesystem or inconsistent inode count.");
        if(cacheMetadata)
        {
            groupCache=new(1024);
            inodeCache=new((int)Math.Min(4096u,4u*1024*1024/inodeSize));
            mapCache=new(128);
        }
    }
    private byte[] RawInode(uint number)
    {
        if(number==0||number>info.InodeCount)throw new InvalidDataException("Invalid inode number.");
        if(inodeCache!=null&&inodeCache.TryGet(number,out var cached))return cached;
        uint group=(number-1)/perGroup,index=(number-1)%perGroup;
        ulong tableOffset=InodeTableOffset(group);
        byte[] data=new byte[inodeSize];ReadAt(image,checked(tableOffset+(ulong)index*inodeSize),data,info.FileSystemBytes);
        if(metadataCsum)Ext4Checksums.VerifyInode(checksumSeed,number,data);
        inodeCache?.Add(number,data);
        return data;
    }
    private ulong InodeTableOffset(uint group)
    {
        if(groupCache!=null&&groupCache.TryGet(group,out ulong cached))return cached;
        byte[] desc=new byte[descSize];ReadAt(image,checked(descriptorStart+(ulong)group*descSize),desc,info.FileSystemBytes);
        if(metadataCsum)
        {
            Ext4Checksums.VerifyGroup(checksumSeed,group,desc);
            {
                ushort flags=U16(desc,18);
                void CheckBitmap(bool inode)
                {
                    if((flags&(inode?1:2))!=0)return; // uninitialized bitmap has no usable checksum
                    ulong block=U32(desc,inode?4:0);
                    if(wide)block|=(ulong)U32(desc,inode?36:32)<<32;
                    if(block==0||block>=info.BlockCount)throw new InvalidDataException("Invalid bitmap block.");
                    byte[] bitmap=new byte[info.BlockSize];
                    ReadAt(image,block*info.BlockSize,bitmap,info.FileSystemBytes);
                    Ext4Checksums.VerifyBitmap(checksumSeed,bitmap,checked((int)(inode?perGroup:blocksPerGroup)),desc,inode);
                }
                CheckBitmap(false);CheckBitmap(true);
            }
        }
        ulong table=U32(desc,8);if(wide)table|=(ulong)U32(desc,40)<<32;
        if(table==0||table>=info.BlockCount)throw new InvalidDataException("Invalid inode table.");
        ulong tableOffset=table*info.BlockSize;
        if((ulong)perGroup*inodeSize>info.FileSystemBytes-tableOffset)
            throw new InvalidDataException("EXT inode table outside filesystem.");
        groupCache?.Add(group,tableOffset);
        return tableOffset;
    }
    private static Ext4Inode Parse(uint n,byte[] b)
    {
        ushort mode=U16(b,0);ulong size=U32(b,4);
        if((mode&0xf000) is 0x8000 or 0x4000 or 0xa000)size|=(ulong)U32(b,108)<<32;
        return new(n,mode,(uint)U16(b,2)|((uint)U16(b,120)<<16),(uint)U16(b,24)|((uint)U16(b,122)<<16),size,U32(b,32),U16(b,26));
    }
    public Ext4Inode ReadInode(uint n)=>Parse(n,RawInode(n));
    private IReadOnlyList<(ulong Logical,ulong Count,ulong Physical,bool Zero)> Map(Ext4Inode inode,byte[] b,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(mapCache!=null&&mapCache.TryGet(inode.Number,out var cached))return cached;
        var map=ReadMap(inode,b,token);
        token.ThrowIfCancellationRequested();
        if(mapCache!=null&&map.Count<=MaxCachedMapEntries)
        {
            var immutable=Array.AsReadOnly(map.ToArray());
            mapCache.Add(inode.Number,immutable);
            return immutable;
        }
        return map;
    }
    private List<(ulong Logical,ulong Count,ulong Physical,bool Zero)> ReadMap(Ext4Inode inode,byte[] b,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if((inode.Flags&0x10000804)!=0)throw new NotSupportedException("Compressed, encrypted or inline EXT data.");
        ulong blocks=inode.Size/info.BlockSize+(inode.Size%info.BlockSize==0?0ul:1ul);
        var map=new List<(ulong Logical,ulong Count,ulong Physical,bool Zero)>();
        void Add(ulong logical,ulong count,ulong physical,bool zero)
        {
            if(count==0||logical>=blocks||count>blocks-logical||(!zero&&(physical==0||physical>=info.BlockCount||count>info.BlockCount-physical)))
                throw new InvalidDataException("Invalid EXT block mapping.");
            if(map.Count>0&&logical<map[^1].Logical+map[^1].Count)throw new InvalidDataException("Overlapping EXT mapping.");
            map.Add((logical,count,physical,zero));
        }
        if(blocks==0)return map;
        if((inode.Flags&0x80000)!=0)
        {
            var visited=new HashSet<ulong>();
            var physicalRanges=new List<(ulong Start,ulong End)>();
            void Walk(ReadOnlySpan<byte> node,int depth,ulong lower,ulong upper)
            {
                token.ThrowIfCancellationRequested();
                if(depth<0||depth>5||U16(node,0)!=0xf30a||U16(node,6)!=depth)
                    throw new InvalidDataException("Invalid EXT extent tree header.");
                int count=U16(node,2),max=U16(node,4);
                int capacity=(node.Length-12)/12;
                if(max>capacity||count>max||(depth>0&&count==0))
                    throw new InvalidDataException("Invalid EXT extent tree capacity.");
                ulong previous=0;
                for(int i=0;i<count;i++)
                {
                    token.ThrowIfCancellationRequested();
                    int pos=12+12*i;ulong logical=U32(node,pos);
                    if(logical<lower||logical>=upper||(i>0&&logical<=previous))
                        throw new InvalidDataException("Unordered EXT extent tree.");
                    previous=logical;
                    ulong next=i+1<count?U32(node,pos+12):upper;
                    if(next<=logical||next>upper)throw new InvalidDataException("Invalid EXT index range.");
                    if(depth>0)
                    {
                        ulong physical=U32(node,pos+4)|((ulong)U16(node,pos+8)<<32);
                        if(physical==0||physical>=info.BlockCount||visited.Count>=65536||!visited.Add(physical))
                            throw new InvalidDataException("Invalid or cyclic EXT extent index.");
                        if(physicalRanges.Count>=1_000_000)throw new InvalidDataException("EXT physical range limit exceeded.");
                        physicalRanges.Add((physical,physical+1));
                        byte[] child=ArrayPool<byte>.Shared.Rent((int)info.BlockSize);
                        try
                        {
                            var block=child.AsSpan(0,(int)info.BlockSize);
                            ReadAt(image,physical*info.BlockSize,block,info.FileSystemBytes);
                            if(metadataCsum)Ext4Checksums.VerifyExtent(Ext4Checksums.InodeSeed(checksumSeed,inode.Number,U32(b,100)),block);
                            Walk(block,depth-1,logical,next);
                        }
                        finally{ArrayPool<byte>.Shared.Return(child);}
                    }
                    else
                    {
                        ushort len=U16(node,pos+4);bool uninit=len>32768;
                        ulong length=uninit?(ulong)len-32768:len;
                        ulong phys=U32(node,pos+8)|((ulong)U16(node,pos+6)<<32);
                        if(length==0||length>next-logical||phys==0||phys>=info.BlockCount||length>info.BlockCount-phys)
                            throw new InvalidDataException("Invalid EXT leaf extent.");
                        if(physicalRanges.Count>=1_000_000)throw new InvalidDataException("EXT physical range limit exceeded.");
                        physicalRanges.Add((phys,phys+length));
                        if(logical>=blocks){if(uninit)continue;throw new InvalidDataException("Extent after EOF.");}
                        if(!uninit&&length>blocks-logical)throw new InvalidDataException("Extent past EOF.");
                        if(map.Count>=1_000_000)throw new InvalidDataException("EXT extent limit exceeded.");
                        Add(logical,Math.Min(length,blocks-logical),phys,uninit);
                    }
                }
            }
            if(blocks>1ul<<32)throw new InvalidDataException("EXT logical extent capacity exceeded.");
            Walk(b.AsSpan(40,60),U16(b,46),0,1ul<<32);
            token.ThrowIfCancellationRequested();
            physicalRanges.Sort(static (a,b)=>a.Start.CompareTo(b.Start));
            ulong physicalEnd=0;
            foreach(var range in physicalRanges)
            {
                token.ThrowIfCancellationRequested();
                if(range.Start<physicalEnd)throw new InvalidDataException("Overlapping EXT physical extents or index blocks.");
                physicalEnd=range.End;
            }
        }
        else
        {
            // Legacy block pointers: 12 direct, single, double and triple indirect.
            ulong fanout=info.BlockSize/4;
            ulong capacity=checked(12+fanout+fanout*fanout+fanout*fanout*fanout);
            if(blocks>capacity)throw new InvalidDataException("Legacy EXT block capacity exceeded.");
            var indexBlocks=new HashSet<ulong>();var dataBlocks=new HashSet<ulong>();
            void Data(ulong logical,uint physical)
            {
                if(physical==0)return; // Copy emits zeroes for holes.
                if(physical>=info.BlockCount||indexBlocks.Contains(physical)||!dataBlocks.Add(physical))
                    throw new InvalidDataException("Invalid or reused legacy EXT data block.");
                if(dataBlocks.Count>1_000_000)throw new InvalidDataException("Legacy EXT data block limit exceeded.");
                if(map.Count>0)
                {
                    var prev=map[^1];
                    if(!prev.Zero&&prev.Logical+prev.Count==logical&&prev.Physical+prev.Count==physical)
                    {map[^1]=(prev.Logical,prev.Count+1,prev.Physical,false);return;}
                }
                Add(logical,1,physical,false);
            }
            void Indirect(uint physical,int depth,ulong logical,ulong span)
            {
                token.ThrowIfCancellationRequested();
                if(logical>=blocks||physical==0)return;
                if(physical>=info.BlockCount||dataBlocks.Contains(physical)||indexBlocks.Count>=65536||!indexBlocks.Add(physical))
                    throw new InvalidDataException("Invalid or reused legacy EXT index block.");
                byte[] table=ArrayPool<byte>.Shared.Rent((int)info.BlockSize);
                try
                {
                    var block=table.AsSpan(0,(int)info.BlockSize);
                    ReadAt(image,(ulong)physical*info.BlockSize,block,info.FileSystemBytes);
                    ulong stride=span/fanout;
                    for(int i=0;i<(int)fanout;i++)
                    {
                        if((i&255)==0)token.ThrowIfCancellationRequested();
                        ulong at=logical+(ulong)i*stride;
                        if(at>=blocks)break;
                        uint child=U32(block,i*4);
                        if(depth==1)Data(at,child);else Indirect(child,depth-1,at,stride);
                    }
                }
                finally{ArrayPool<byte>.Shared.Return(table);}
            }
            for(uint i=0;i<Math.Min(blocks,12ul);i++)Data(i,U32(b,40+(int)i*4));
            Indirect(U32(b,88),1,12,fanout);
            Indirect(U32(b,92),2,12+fanout,fanout*fanout);
            Indirect(U32(b,96),3,12+fanout+fanout*fanout,fanout*fanout*fanout);
        }
        return map;
    }
    private void Copy(Ext4Inode inode,byte[] raw,Stream output,long maxBytes,CancellationToken token)
    {
        if(maxBytes<0||inode.Size>(ulong)maxBytes)throw new InvalidDataException("EXT output limit exceeded.");
        token.ThrowIfCancellationRequested();
        var map=Map(inode,raw,token);
        const int bufferSize=256*1024;
        byte[] buf=ArrayPool<byte>.Shared.Rent((int)Math.Min((ulong)bufferSize,Math.Max(1ul,inode.Size)));
        try
        {
            ulong position=0;int index=0;
            while(position<inode.Size)
            {
                token.ThrowIfCancellationRequested();ulong block=position/info.BlockSize;
                while(index<map.Count&&block>=map[index].Logical+map[index].Count)index++;
                bool mapped=index<map.Count&&block>=map[index].Logical;
                ulong end=mapped?checked((map[index].Logical+map[index].Count)*info.BlockSize):
                    index<map.Count?checked(map[index].Logical*info.BlockSize):inode.Size;
                ulong available=Math.Min(inode.Size,end)-position;
                int n=(int)Math.Min((ulong)Math.Min(bufferSize,buf.Length),available);
                if(n<=0)throw new InvalidDataException("Invalid EXT mapping progress.");
                if(mapped&&!map[index].Zero)
                    ReadAt(image,checked((map[index].Physical+block-map[index].Logical)*info.BlockSize+position%info.BlockSize),buf.AsSpan(0,n),info.FileSystemBytes);
                else buf.AsSpan(0,n).Clear();
                output.Write(buf,0,n);position+=(uint)n;
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buf);}
    }
    public void CopyRegularFile(uint number,Stream output,long maxBytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        byte[] raw=RawInode(number);var inode=Parse(number,raw);
        if((inode.Mode&0xf000)!=0x8000||!output.CanWrite||ReferenceEquals(image,output))
            throw new ArgumentException("Regular inode and separate writable output required.");
        Copy(inode,raw,output,maxBytes,token);
    }
    public byte[] ReadSymbolicLink(uint number,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        byte[] raw=RawInode(number);var inode=Parse(number,raw);
        if((inode.Mode&0xf000)!=0xa000||inode.Size==0||inode.Size>4096)
            throw new InvalidDataException("Invalid symbolic link.");
        if((inode.Flags&0x10000804)!=0)throw new NotSupportedException("Unsupported EXT symlink flags.");
        ulong acl=U32(raw,104);if(wide)acl|=(ulong)U16(raw,118)<<32;
        ulong sectors=U32(raw,28)|((ulong)U16(raw,116)<<32);
        ulong aclSectors=acl==0?0:info.BlockSize/512;
        if((inode.Flags&0x40000)!=0)throw new NotSupportedException("Huge-file symlink accounting.");
        byte[] target;
        if(inode.Size<=60&&sectors==aclSectors&&(inode.Flags&0x80000)==0)
            target=raw.AsSpan(40,(int)inode.Size).ToArray();
        else
        {
            using var output=new MemoryStream();Copy(inode,raw,output,4096,token);target=output.ToArray();
        }
        if(target.Contains((byte)0))throw new InvalidDataException("NUL in symbolic link.");
        return target;
    }
    public Ext4XattrInventory ReadInlineXattrs(uint number)
    {
        byte[] raw=RawInode(number);
        ulong external=U32(raw,104);if(wide)external|=(ulong)U16(raw,118)<<32;
        if(external>=info.BlockCount)throw new InvalidDataException("Invalid external xattr block.");
        var entries=new List<Ext4Xattr>();
        if(raw.Length==128)return new(entries.AsReadOnly(),external!=0);
        int extra=U16(raw,128);
        if(extra==0)return new(entries.AsReadOnly(),external!=0);
        if(extra<4||extra%4!=0||128+extra>raw.Length)throw new InvalidDataException("Invalid inode extra size.");
        int header=128+extra;
        if(header==raw.Length)return new(entries.AsReadOnly(),external!=0);
        if(raw.Length-header<4)throw new InvalidDataException("Truncated xattr header.");
        if(U32(raw,header)==0)return new(entries.AsReadOnly(),external!=0);
        if(U32(raw,header)!=0xea020000)throw new InvalidDataException("Invalid inline xattr magic.");
        return new(ParseXattrs(raw,header+4,header+4),external!=0);
    }
    public IReadOnlyList<Ext4Xattr> ReadAllXattrs(uint number)
    {
        var inline=ReadInlineXattrs(number);
        if(!inline.ExternalBlockPresent)return inline.Inline;
        byte[] inode=RawInode(number);
        ulong block=U32(inode,104);if(wide)block|=(ulong)U16(inode,118)<<32;
        byte[] raw=new byte[info.BlockSize];
        ReadAt(image,checked(block*info.BlockSize),raw,info.FileSystemBytes);
        if(U32(raw,0)!=0xea020000||U32(raw,4)==0||U32(raw,8)!=1)
            throw new InvalidDataException("Invalid external xattr header.");
        if(metadataCsum)Ext4Checksums.VerifyXattr(checksumSeed,block,raw);
        var all=inline.Inline.Concat(ParseXattrs(raw,32,0)).ToArray();
        if(all.Select(x=>(x.NamespaceIndex,x.NameHex)).Distinct().Count()!=all.Length)
            throw new InvalidDataException("Duplicate inline/external xattr.");
        return Array.AsReadOnly(all);
    }
    private static IReadOnlyList<Ext4Xattr> ParseXattrs(byte[] raw,int pos,int origin)
    {
        var entries=new List<Ext4Xattr>();
        var ranges=new List<(int Start,int End)>();
        var names=new HashSet<(byte,string)>();
        while(true)
        {
            if(raw.Length-pos<4)throw new InvalidDataException("Missing xattr terminator.");
            if(U32(raw,pos)==0){pos+=4;break;}
            if(raw.Length-pos<16)throw new InvalidDataException("Truncated xattr entry.");
            int nameLength=raw[pos];byte index=raw[pos+1];int offset=U16(raw,pos+2);
            uint externalInode=U32(raw,pos+4),valueSize=U32(raw,pos+8);
            int next=pos+((16+nameLength+3)&~3);
            if(next>raw.Length)throw new InvalidDataException("Invalid xattr name.");
            string name=Convert.ToHexStringLower(raw.AsSpan(pos+16,nameLength));
            if(!names.Add((index,name)))throw new InvalidDataException("Duplicate xattr.");
            if(externalInode!=0)throw new NotSupportedException("External xattr value inode.");
            int start=origin+offset;
            if(valueSize>0)
            {
                if(offset%4!=0||start>raw.Length||valueSize>raw.Length-start)throw new InvalidDataException("Invalid xattr value.");
                ranges.Add((start,start+(int)valueSize));
            }
            entries.Add(new(index,name,valueSize==0?"":Convert.ToBase64String(raw.AsSpan(start,(int)valueSize))));
            pos=next;
        }
        if(ranges.Any(x=>x.Start<pos))throw new InvalidDataException("Xattr value overlaps entries.");
        var sorted=ranges.OrderBy(x=>x.Start).ToArray();
        for(int i=1;i<sorted.Length;i++)if(sorted[i].Start<sorted[i-1].End)throw new InvalidDataException("Overlapping xattr values.");
        return entries.AsReadOnly();
    }
    public IReadOnlyList<Ext4DirectoryEntry> ListDirectory(uint number=2,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        byte[] raw=RawInode(number);var inode=Parse(number,raw);
        if((inode.Mode&0xf000)!=0x4000)throw new InvalidDataException("Not an EXT directory.");
        bool indexed=(inode.Flags&0x1000)!=0;
        if(indexed&&!hasType)throw new NotSupportedException("HTree without filetype feature unsupported.");
        if(inode.Size==0||inode.Size%info.BlockSize!=0)throw new InvalidDataException("Invalid directory size.");
        const int maxDirectory=64*1024*1024;
        if(inode.Size>maxDirectory)throw new InvalidDataException("Directory scan limit exceeded.");
        var map=Map(inode,raw,token);
        int blockSize=(int)info.BlockSize,blocks=checked((int)(inode.Size/info.BlockSize));
        uint seed=metadataCsum?Ext4Checksums.InodeSeed(checksumSeed,number,U32(raw,100)):0;
        var results=new List<Ext4DirectoryEntry>();var names=new HashSet<string>(StringComparer.Ordinal);
        // Keep only a bounded contiguous run in memory; directory records never
        // cross a logical block. Explicit ReadAt also permits child inode reads.
        const int bufferSize=256*1024;
        byte[] rented=ArrayPool<byte>.Shared.Rent(Math.Min(bufferSize,(int)inode.Size));
        try
        {
            int index=0,logical=0;
            while(logical<blocks)
            {
                token.ThrowIfCancellationRequested();
                while(index<map.Count&&(ulong)logical>=map[index].Logical+map[index].Count)index++;
                if(index>=map.Count||(ulong)logical<map[index].Logical||map[index].Zero)
                    throw new InvalidDataException("Unmapped or unwritten EXT directory block.");
                var extent=map[index];
                int count=(int)Math.Min(Math.Min((ulong)(Math.Min(bufferSize,rented.Length)/blockSize),(ulong)(blocks-logical)),
                    extent.Logical+extent.Count-(ulong)logical);
                if(count<=0)throw new InvalidDataException("Invalid directory mapping progress.");
                int length=count*blockSize;
                ReadAt(image,checked((extent.Physical+(ulong)logical-extent.Logical)*info.BlockSize),rented.AsSpan(0,length),info.FileSystemBytes);
                for(int i=0;i<count;i++,logical++)
                {
                    token.ThrowIfCancellationRequested();
                    ReadOnlySpan<byte> bytes=rented.AsSpan(i*blockSize,blockSize);
                    bool interior=indexed&&logical!=0&&U32(bytes,0)==0&&U16(bytes,4)==blockSize&&bytes[6]==0;
                    if(indexed&&logical==0)ValidateDxRoot(bytes,number,blocks);
                    if(interior)ValidateDxNode(bytes,blocks);
                    // HTree root/interior use a different checksum format, as before.
                    if(metadataCsum&&(!indexed||(logical!=0&&!interior)))Ext4Checksums.VerifyDirectory(seed,bytes);
                    for(int pos=0;pos<bytes.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        if(bytes.Length-pos<8)throw new InvalidDataException("Truncated EXT directory.");
                        uint child=U32(bytes,pos);int rec=U16(bytes,pos+4),len=hasType?bytes[pos+6]:U16(bytes,pos+6);
                        if(rec<8||rec%4!=0||rec>bytes.Length-pos||len>255||len>rec-8)
                            throw new InvalidDataException("Invalid EXT directory entry.");
                        if(child!=0)
                        {
                            var nameBytes=bytes.Slice(pos+8,len);
                            if(len==0||nameBytes.Contains((byte)0)||nameBytes.Contains((byte)'/'))throw new InvalidDataException("Invalid EXT name.");
                            string name;
                            try{name=StrictUtf8.GetString(nameBytes);}
                            catch(DecoderFallbackException error){throw new InvalidDataException("Invalid UTF-8 EXT directory name.",error);}
                            if(!names.Add(name))throw new InvalidDataException("Duplicate EXT name.");
                            if(name is not ("." or ".."))
                            {
                                if(results.Count>=100000)throw new InvalidDataException("Directory limit exceeded.");
                                results.Add(new(name,child,hasType?bytes[pos+7]:(byte)0,ReadInode(child)));
                            }
                        }
                        pos+=rec;
                    }
                }
            }
            return results.AsReadOnly();
        }
        finally{ArrayPool<byte>.Shared.Return(rented);}
    }
    private void ValidateDxRoot(ReadOnlySpan<byte> bytes,uint number,int blocks)
    {
        int block=(int)info.BlockSize;
        if(bytes.Length!=block||block<1024||U32(bytes,0)!=number||U16(bytes,4)!=12||
            bytes[6]!=1||bytes[8]!=(byte)'.'||U32(bytes,12)==0||
            U16(bytes,16)!=block-12||bytes[18]!=2||bytes[20]!=(byte)'.'||bytes[21]!=(byte)'.'||
            U32(bytes,24)!=0||bytes[29]!=8||bytes[30]>2||bytes[31]!=0)
            throw new InvalidDataException("Invalid HTree root.");
        ValidateDxEntries(bytes,32,blocks);
    }
    private static void ValidateDxNode(ReadOnlySpan<byte> block,int blocks)
        =>ValidateDxEntries(block,8,blocks);
    private static void ValidateDxEntries(ReadOnlySpan<byte> block,int start,int blocks)
    {
        int limit=U16(block,start),count=U16(block,start+2);
        if(limit==0||limit>(block.Length-start)/8||count==0||count>limit)
            throw new InvalidDataException("Invalid HTree index count.");
        uint previous=0;
        var seen=new HashSet<uint>();
        for(int i=0;i<count;i++)
        {
            int offset=start+i*8;uint logical=U32(block,offset+4);
            if(logical==0||logical>=blocks||!seen.Add(logical))
                throw new InvalidDataException("Invalid HTree block reference.");
            if(i>0)
            {
                uint hash=U32(block,offset);
                if(i>1&&hash<previous)throw new InvalidDataException("Unordered HTree hashes.");
                previous=hash;
            }
        }
    }
}
