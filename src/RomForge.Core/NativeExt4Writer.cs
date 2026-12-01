using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record NativeExt4Recipe(int SchemaVersion,string ManifestSha256,long ImageBytes,long MaxContentBytes,long TimestampSeconds,bool MetadataChecksums=false,bool WideDescriptors=false,bool SparseFiles=false)
{
    public static NativeExt4Recipe ReadFile(string file)=>RecipeJson.Read<NativeExt4Recipe>(file);
}
public sealed record NativeExt4Result(string Output,long Bytes,string Sha256,int Entries,int Inodes,
    int Groups,ulong FreeBlocks,string Status,bool ObservedMatch,bool MetadataRoundtripVerified,bool FlashEnabled);

/// <summary>Experimental journal-free 32-bit EXT4 image construction from an EXT workspace.</summary>
public static class NativeExt4Writer
{
    private const int Block=4096,InodeBytes=256;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private sealed record Run(uint Start,uint Count,uint Logical);
    private sealed record TreeBlock(uint Physical,uint Logical,int Depth,byte[] Bytes);
    private sealed record DirItem(byte[] Name,NodePlan Node);
    private sealed class NodePlan
    {
        internal required WorkspaceEntry Entry;
        internal required byte[] Attrs;
        internal List<WorkspaceEntry> Aliases=new();
        internal List<DirItem>? Children;
        internal List<Run> Runs=new();
        internal byte[]? Link;
        internal byte[]? InlineAttrs;
        internal byte[]? ExtentRoot;
        internal List<TreeBlock> ExtentBlocks=new();
        internal uint Number,AttrBlock,Links;
        internal ulong Size;
        internal bool FastLink=>Link is {Length:<60};
    }
    private sealed class Group
    {
        internal required Ext4GroupPlan Plan;
        internal byte[] Blocks=new byte[Block],Inodes=new byte[Block];
        internal ulong UsedData;
        internal uint UsedInodes,Directories;
    }

    public static NativeExt4Result Build(string workspace,string output,NativeExt4Recipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxContentBytes<0||recipe.TimestampSeconds is <0 or >int.MaxValue)
            throw new InvalidDataException("Invalid native EXT4 recipe.");
        workspace=Path.GetFullPath(workspace);output=PipelinePaths.NewDirectory(output,workspace);
        string manifestFile=Path.Combine(workspace,"workspace.json"),manifestHash=PipelinePaths.Hash(manifestFile,token);
        if(manifestHash!=SuperBuildRecipe.Digest(recipe.ManifestSha256))throw new InvalidDataException("Manifest hash mismatch.");
        var manifest=ImageWorkspace.ReadManifest(workspace);
        if(manifest.Format!="EXT"||!manifest.TraversalComplete||manifest.ContentBytes>recipe.MaxContentBytes)
            throw new NotSupportedException("Complete bounded EXT workspace required.");
        var layout=Ext4LayoutPlanner.PlanManifest(manifest,recipe.ImageBytes,token,recipe.WideDescriptors);
        if(!layout.LowerBoundFits&&!recipe.SparseFiles)throw new InvalidDataException("Insufficient data capacity.");
        if(layout.Groups.Count>4096)throw new NotSupportedException("Native group count limit exceeded.");
        var groups=layout.Groups.Select(p=>new Group{Plan=p}).ToArray();
        // Reuse one transfer buffer throughout planning and serialization.
        byte[] transferBuffer=new byte[1024*1024];
        var nodes=new List<NodePlan>();var byPath=new Dictionary<string,NodePlan>(StringComparer.Ordinal);
        var byId=new Dictionary<ulong,NodePlan>();var blobIds=new HashSet<string>(StringComparer.Ordinal);
        uint nextInode=11;long content=0,attrBytes=0;
        foreach(var e in manifest.Entries.OrderBy(x=>x.Path=="/"?0:1).ThenBy(x=>x.Path,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();ValidatePath(e.Path);
            var n=e.Node;
            if(n.Type is not (0x4000 or 0x8000 or 0xa000)||e.XattrStatus!="read"||e.Xattrs==null)
                throw new NotSupportedException("Unsupported node or metadata: "+e.Path);
            byte[] attrs=EncodeAttrs(e.Xattrs);attrBytes=checked(attrBytes+attrs.Length);
            if(attrBytes>128L*1024*1024)throw new InvalidDataException("Xattr memory limit exceeded.");
            byte[]? link=null;
            if(n.Type==0x4000)
            {if(e.ContentStatus!="directory")throw new InvalidDataException("Unreadable directory.");}
            else
            {
                if(n.Size>(ulong)(recipe.MaxContentBytes-content))throw new InvalidDataException("Content limit exceeded.");
                content+=(long)n.Size;_=SuperBuildRecipe.Digest(e.Sha256);
                if(n.Type==0x8000)
                {
                    if(e.ContentStatus!="exported"||e.Blob==null||e.Blob.Length!=12||
                        !e.Blob.EndsWith(".bin",StringComparison.Ordinal)||!e.Blob[..8].All(char.IsAsciiDigit)||!blobIds.Add(e.Blob))
                        throw new InvalidDataException("Invalid blob identity.");
                }
                else
                {
                    if(e.ContentStatus!="link-recorded"||e.LinkBase64==null||n.Size is <1 or >4095)
                        throw new NotSupportedException("Unsupported link.");
                    link=Convert.FromBase64String(e.LinkBase64);
                    if((ulong)link.Length!=n.Size||link.Contains((byte)0)||
                        Convert.ToHexStringLower(SHA256.HashData(link))!=SuperBuildRecipe.Digest(e.Sha256))
                        throw new InvalidDataException("Link hash or size mismatch.");
                }
            }
            if(byId.TryGetValue(n.Id,out var p))
            {
                var prev=p.Entry.Node;
                if(n.Type!=0x8000||prev.Type!=0x8000||n.Mode!=prev.Mode||n.Uid!=prev.Uid||n.Gid!=prev.Gid||
                    n.Size!=prev.Size||!string.Equals(e.Sha256,p.Entry.Sha256,StringComparison.OrdinalIgnoreCase)||
                    !attrs.AsSpan().SequenceEqual(p.Attrs))
                    throw new NotSupportedException("Inconsistent inode alias.");
            }
            else
            {
                p=new NodePlan{Entry=e,Attrs=attrs,Size=n.Size,Number=e.Path=="/"?2:nextInode++,Link=link};
                if(n.Type==0x4000)p.Children=new();
                nodes.Add(p);byId.Add(n.Id,p);
            }
            p.Aliases.Add(e);
            if(!byPath.TryAdd(e.Path,p))throw new InvalidDataException("Duplicate path.");
        }
        if(content!=manifest.ContentBytes||!byPath.TryGetValue("/",out var root)||root.Children==null)
            throw new InvalidDataException("Root or content ledger mismatch.");
        foreach(var (path,p) in byPath)
        {
            token.ThrowIfCancellationRequested();
            if(path=="/")continue;
            int slash=path.LastIndexOf('/');string parent=slash==0?"/":path[..slash];
            if(!byPath.TryGetValue(parent,out var q)||q.Children==null)throw new InvalidDataException("Missing directory parent.");
            q.Children.Add(new(Utf8.GetBytes(path[(slash+1)..]),p));
        }
        byte[] uuid=Convert.FromHexString(manifestHash)[..16];
        uint seed=Ext4Checksums.Update(uint.MaxValue,uuid);
        int directoryCapacity=recipe.MetadataChecksums?Block-12:Block;
        uint ipg=layout.InodesPerGroup;ulong totalBlocks=(ulong)recipe.ImageBytes/Block;
        foreach(var g in groups)
        {
            token.ThrowIfCancellationRequested();
            ulong actual=Math.Min((ulong)layout.BlocksPerGroup,totalBlocks-g.Plan.FirstBlock);
            SetBits(g.Blocks,0,checked((uint)(g.Plan.DataStart-g.Plan.FirstBlock)));
            SetBits(g.Blocks,(uint)actual,32768-(uint)actual);
            SetBits(g.Inodes,ipg,32768-ipg);
        }
        for(uint i=0;i<10;i++){Bit(groups[0].Inodes,i);groups[0].UsedInodes++;}
        int groupIndex=0;
        List<Run> Allocate(ulong count,uint logical=0)
        {
            var result=new List<Run>();
            while(count>0)
            {
                token.ThrowIfCancellationRequested();
                while(groupIndex<groups.Length&&groups[groupIndex].UsedData==groups[groupIndex].Plan.DataCapacity)groupIndex++;
                if(groupIndex==groups.Length)throw new InvalidDataException("Image capacity exhausted.");
                var g=groups[groupIndex];uint take=(uint)Math.Min(Math.Min(count,g.Plan.DataCapacity-g.UsedData),32768ul);
                uint start=checked((uint)(g.Plan.DataStart+g.UsedData));
                SetBits(g.Blocks,checked((uint)(start-g.Plan.FirstBlock)),take);
                g.UsedData+=take;count-=take;result.Add(new(start,take,logical));logical=checked(logical+take);
                if(result.Count>65536)throw new NotSupportedException("Extent allocation limit exceeded.");
            }
            return result;
        }
        foreach(var p in nodes)
        {
            token.ThrowIfCancellationRequested();
            uint group=(p.Number-1)/ipg,idx=(p.Number-1)%ipg;
            if(group>=groups.Length)throw new InvalidDataException("Inode capacity exhausted.");
            if(p.Number!=2){Bit(groups[group].Inodes,idx);groups[group].UsedInodes++;}
            if(p.Children!=null)
            {
                groups[group].Directories++;
                string path=p.Entry.Path;int slash=path.LastIndexOf('/');
                var parent=byPath[slash<=0?"/":path[..slash]];
                p.Links=checked(2u+(uint)p.Children.Count(x=>x.Node.Children!=null));
                p.Children.Sort((a,b)=>a.Name.AsSpan().SequenceCompareTo(b.Name));
                p.Children.Insert(0,new(".."u8.ToArray(),parent));p.Children.Insert(0,new("."u8.ToArray(),p));
                p.Size=checked((ulong)DirectoryBlocks(p.Children,directoryCapacity)*Block);
                if(p.Size>64*1024*1024)throw new InvalidDataException("Directory too large.");
            }
            else p.Links=(uint)p.Aliases.Count;
            if(Ceil(p.Size,Block)>uint.MaxValue)throw new NotSupportedException("Logical block limit exceeded.");
            if(p.Links>65000)throw new NotSupportedException("Link count outside supported range.");
            if(p.Entry.Node.Type==0x8000&&recipe.SparseFiles)
            {
                foreach(var region in NonzeroRegions(workspace,p.Entry,transferBuffer,token))
                {
                    p.Runs.AddRange(Allocate(region.Count,region.Logical));
                    if(p.Runs.Count>65536)throw new NotSupportedException("Sparse extent limit exceeded.");
                }
            }
            else if(!p.FastLink)p.Runs=Allocate(Ceil(p.Size,Block));
            if(p.Link==null)
                p.ExtentRoot=BuildExtentTree(p,()=>Allocate(1)[0].Start,token);
            if(p.Attrs.Length!=0)
            {
                p.InlineAttrs=TryInlineAttrs(p.Attrs);
                if(p.InlineAttrs==null)p.AttrBlock=Allocate(1)[0].Start;
            }
        }
        ulong free=groups.Aggregate(0ul,(sum,g)=>sum+g.Plan.DataCapacity-g.UsedData);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.RandomAccess))
            {
                created=true;f.SetLength(recipe.ImageBytes);
                int descriptorSize=recipe.WideDescriptors?64:32;
                byte[] desc=new byte[checked((int)Ceil((ulong)groups.Length*(uint)descriptorSize,Block)*Block)];
                for(int i=0;i<groups.Length;i++)
                {
                    var g=groups[i];int d=i*descriptorSize;
                    W32(desc,d,(uint)g.Plan.BlockBitmap);W32(desc,d+4,(uint)g.Plan.InodeBitmap);W32(desc,d+8,(uint)g.Plan.InodeTable);
                    W16(desc,d+12,checked((ushort)(g.Plan.DataCapacity-g.UsedData)));
                    W16(desc,d+14,checked((ushort)(ipg-g.UsedInodes)));W16(desc,d+16,checked((ushort)g.Directories));
                    if(recipe.MetadataChecksums)
                    {
                        W16(desc,d+18,4); // inode table initialized
                        uint bc=Ext4Checksums.Bitmap(seed,g.Blocks,32768),ic=Ext4Checksums.Bitmap(seed,g.Inodes,(int)ipg);
                        W16(desc,d+24,(ushort)bc);W16(desc,d+26,(ushort)ic);
                        if(recipe.WideDescriptors){W16(desc,d+56,(ushort)(bc>>16));W16(desc,d+58,(ushort)(ic>>16));}
                        W16(desc,d+28,checked((ushort)(ipg-g.UsedInodes)));
                        Ext4Checksums.SetGroup(seed,(uint)i,desc.AsSpan(d,descriptorSize));
                    }
                }
                uint stamp=(uint)recipe.TimestampSeconds;
                uint freeInodes=checked((uint)groups.Sum(x=>(long)ipg-x.UsedInodes));
                byte[] sb=new byte[1024];
                foreach(var g in groups)
                {
                    token.ThrowIfCancellationRequested();Array.Clear(sb);
                    W32(sb,0,checked((uint)((ulong)groups.Length*ipg)));W32(sb,4,(uint)totalBlocks);
                    W32(sb,12,(uint)free);W32(sb,16,freeInodes);
                    W32(sb,24,2);W32(sb,28,2);W32(sb,32,32768);W32(sb,36,32768);W32(sb,40,ipg);
                    W32(sb,48,stamp);W16(sb,54,ushort.MaxValue);W16(sb,56,0xef53);W16(sb,58,1);W16(sb,60,1);
                    W32(sb,64,stamp);W32(sb,76,1);W32(sb,84,11);W16(sb,88,InodeBytes);
                    W16(sb,90,checked((ushort)g.Plan.Group));W32(sb,92,8); // EXT_ATTR
                    W32(sb,96,recipe.WideDescriptors?0xc2u:0x42u);if(recipe.WideDescriptors)W16(sb,254,64);W32(sb,100,recipe.MetadataChecksums?0x402u:2u); // FILETYPE | EXTENTS; LARGE_FILE
                    uuid.CopyTo(sb,104);
                    "RomForge"u8.CopyTo(sb.AsSpan(120));W16(sb,348,32);W16(sb,350,32);
                    W32(sb,264,stamp);
                    if(recipe.MetadataChecksums)Ext4Checksums.SetSuperblock(sb);
                    f.Position=checked((long)g.Plan.FirstBlock*Block+(g.Plan.Group==0?1024:0));f.Write(sb);
                    f.Position=checked((long)(g.Plan.FirstBlock+1)*Block);f.Write(desc);
                    f.Position=(long)g.Plan.BlockBitmap*Block;f.Write(g.Blocks);
                    f.Position=(long)g.Plan.InodeBitmap*Block;f.Write(g.Inodes);
                }
                byte[] inode=new byte[InodeBytes];
                byte[] directoryBlock=new byte[Block];
                foreach(var p in nodes)
                {
                    token.ThrowIfCancellationRequested();
                    var n=p.Entry.Node;Array.Clear(inode);
                    W16(inode,0,n.Mode);W16(inode,2,(ushort)n.Uid);W32(inode,4,(uint)p.Size);
                    W32(inode,8,stamp);W32(inode,12,stamp);W32(inode,16,stamp);W16(inode,24,(ushort)n.Gid);W16(inode,26,(ushort)p.Links);
                    ulong sectors=(p.Runs.Aggregate(0ul,(sum,r)=>sum+r.Count)+(ulong)p.ExtentBlocks.Count+(p.AttrBlock==0?0ul:1ul))*8;
                    if(sectors>uint.MaxValue)throw new NotSupportedException("32-bit i_blocks capacity exceeded.");
                    W32(inode,28,(uint)sectors);W32(inode,104,p.AttrBlock);W32(inode,108,(uint)(p.Size>>32));
                    W16(inode,120,(ushort)(n.Uid>>16));W16(inode,122,(ushort)(n.Gid>>16));W16(inode,128,32);W32(inode,144,stamp);
                    if(p.FastLink)p.Link!.CopyTo(inode,40);
                    else if(p.Link!=null)
                    {
                        if(p.Runs.Count!=1||p.Runs[0].Count!=1)throw new InvalidDataException("Long link allocation mismatch.");
                        W32(inode,40,p.Runs[0].Start);
                    }
                    else
                    {
                        W32(inode,32,0x80000);
                        p.ExtentRoot!.CopyTo(inode,40);
                    }
                    if(p.InlineAttrs!=null)p.InlineAttrs.CopyTo(inode,160);
                    uint inodeSeed=Ext4Checksums.InodeSeed(seed,p.Number,0);
                    if(recipe.MetadataChecksums)Ext4Checksums.SetInode(seed,p.Number,inode);
                    foreach(var block in p.ExtentBlocks)
                    {
                        token.ThrowIfCancellationRequested();
                        if(recipe.MetadataChecksums)Ext4Checksums.SetExtent(inodeSeed,block.Bytes);
                        f.Position=(long)block.Physical*Block;f.Write(block.Bytes);
                    }
                    var g=groups[(p.Number-1)/ipg];
                    f.Position=checked((long)g.Plan.InodeTable*Block+(long)((p.Number-1)%ipg)*InodeBytes);f.Write(inode);
                    if(p.AttrBlock!=0)
                    {
                        byte[] attrs=p.Attrs.ToArray();
                        if(recipe.MetadataChecksums)Ext4Checksums.SetXattr(seed,p.AttrBlock,attrs);
                        f.Position=(long)p.AttrBlock*Block;f.Write(attrs);
                    }
                    if(p.Children!=null)
                    {
                        WriteDirectory(f,p.Children,p.Runs,p.Size,directoryCapacity,recipe.MetadataChecksums,inodeSeed,directoryBlock,token);
                    }
                    else if(p.Link!=null&&!p.FastLink)
                    {f.Position=(long)p.Runs[0].Start*Block;f.Write(p.Link);}
                    else if(p.Link==null)
                    {
                        for(int i=0;i<p.Aliases.Count;i++)
                        {
                            var e=p.Aliases[i];string path=Path.Combine(workspace,"blobs",e.Blob!);ImageWorkspace.Ordinary(path);
                            using var data=File.OpenRead(path);
                            if((ulong)data.Length!=p.Size)throw new InvalidDataException("Blob length mismatch.");
                            if(i==0)WriteData(f,data,p.Runs,p.Size,SuperBuildRecipe.Digest(e.Sha256),transferBuffer,token);
                            else if(PipelinePaths.Hash(path,token)!=SuperBuildRecipe.Digest(e.Sha256))throw new InvalidDataException("Alias hash mismatch.");
                        }
                    }
                }
                f.Flush(true);
                var reader=new VirtualImageReader(f);var inventory=reader.Inventory(recipe.MaxContentBytes,token);
                if(!inventory.TraversalComplete||inventory.Entries.Count!=byPath.Count)throw new InvalidDataException("Readback tree mismatch.");
                foreach(var a in inventory.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if(!byPath.TryGetValue(a.Path,out var p)||a.Node.Id!=p.Number||
                        a.Node.Mode!=p.Entry.Node.Mode||a.Node.Uid!=p.Entry.Node.Uid||a.Node.Gid!=p.Entry.Node.Gid||
                        (a.Node.Type!=0x4000&&(a.ContentStatus!="hashed"||a.Node.Size!=p.Size||
                            !string.Equals(a.Sha256,p.Entry.Sha256,StringComparison.OrdinalIgnoreCase)))||
                        !EncodeAttrs(reader.ReadXattrs(a.Node)).AsSpan().SequenceEqual(p.Attrs))
                        throw new InvalidDataException("Readback content/metadata mismatch: "+a.Path);
                }
            }
            if(PipelinePaths.Hash(manifestFile,token)!=manifestHash)throw new InvalidDataException("Manifest changed.");
            string sha=PipelinePaths.Hash(stage,token);token.ThrowIfCancellationRequested();
            File.Move(stage,output,false);created=false;
            return new(output,recipe.ImageBytes,sha,byPath.Count,nodes.Count,groups.Length,free,"EXPERIMENTAL_NATIVE_EXT4",true,false,false);
        }
        finally{if(created)File.Delete(stage);}
    }
    private static byte[] BuildExtentTree(NodePlan p,Func<uint> allocate,CancellationToken token)
    {
        const int capacity=(Block-12)/12;
        byte[] Header(int bytes,int count,int depth)
        {
            var node=new byte[bytes];
            W16(node,0,0xf30a);W16(node,2,checked((ushort)count));
            W16(node,4,(ushort)((bytes-12)/12));W16(node,6,(ushort)depth);
            return node;
        }
        byte[] Leaf(int offset,int count,int bytes)
        {
            byte[] leaf=Header(bytes,count,0);
            for(int i=0;i<count;i++)
            {
                var r=p.Runs[offset+i];int at=12+i*12;
                W32(leaf,at,r.Logical);W16(leaf,at+4,checked((ushort)r.Count));W32(leaf,at+8,r.Start);
            }
            return leaf;
        }
        byte[] Index(IReadOnlyList<TreeBlock> children,int offset,int count,int bytes,int depth)
        {
            byte[] node=Header(bytes,count,depth);
            for(int i=0;i<count;i++)
            {
                var child=children[offset+i];int at=12+i*12;
                if(child.Depth!=depth-1)throw new InvalidDataException("Extent child depth mismatch.");
                W32(node,at,child.Logical);W32(node,at+4,child.Physical);
            }
            return node;
        }
        if(p.Runs.Count<=4)return Leaf(0,p.Runs.Count,60);
        var level=new List<TreeBlock>();
        for(int offset=0;offset<p.Runs.Count;offset+=capacity)
        {
            token.ThrowIfCancellationRequested();uint first=p.Runs[offset].Logical;
            byte[] bytes=Leaf(offset,Math.Min(capacity,p.Runs.Count-offset),Block);
            var leaf=new TreeBlock(allocate(),first,0,bytes);p.ExtentBlocks.Add(leaf);level.Add(leaf);
        }
        int depth=1;
        while(level.Count>4)
        {
            if(depth>=5)throw new NotSupportedException("Extent tree depth limit exceeded.");
            var next=new List<TreeBlock>();
            for(int i=0;i<level.Count;i+=capacity)
            {
                token.ThrowIfCancellationRequested();
                var node=new TreeBlock(allocate(),level[i].Logical,depth,Index(level,i,Math.Min(capacity,level.Count-i),Block,depth));
                p.ExtentBlocks.Add(node);next.Add(node);
            }
            level=next;depth++;
        }
        return Index(level,0,level.Count,60,depth);
    }
    // Translate the already validated canonical external xattr block into an
    // inode body when the whole attribute set fits. Never truncate attributes.
    private static byte[]? TryInlineAttrs(byte[] external)
    {
        const int length=InodeBytes-160;
        byte[] result=new byte[length];W32(result,0,0xea020000);
        int source=32,pos=4,end=length;
        while(BinaryPrimitives.ReadUInt32LittleEndian(external.AsSpan(source))!=0)
        {
            int name=external[source];
            int entry=(16+name+3)&~3;
            int value=checked((int)BinaryPrimitives.ReadUInt32LittleEndian(external.AsSpan(source+8)));
            int valueOffset=BinaryPrimitives.ReadUInt16LittleEndian(external.AsSpan(source+2));
            int padded=(value+3)&~3;
            end-=padded;
            if(end<pos+entry+4)return null;
            external.AsSpan(source,entry).CopyTo(result.AsSpan(pos));
            W16(result,pos+2,value==0?(ushort)0:checked((ushort)(end-4)));
            W32(result,pos+12,0); // inode-body xattr hashes are zero
            if(value!=0)external.AsSpan(valueOffset,value).CopyTo(result.AsSpan(end));
            source+=entry;pos+=entry;
        }
        return result;
    }
    private static void ValidatePath(string p)
    {
        if(p=="/")return;
        if(!p.StartsWith('/')||p.Length>4096)throw new InvalidDataException("Invalid path.");
        string[] parts=p[1..].Split('/');
        if(parts.Length>128||parts.Any(x=>x.Length==0||x is "." or ".."||x.Any(char.IsControl)||Utf8.GetByteCount(x)>255))
            throw new InvalidDataException("Invalid path component.");
    }
    private static int DirSize(DirItem e)=>(8+e.Name.Length+3)&~3;
    private static int DirectoryBlocks(List<DirItem> items,int capacity)
    {
        int blocks=1,used=0;
        foreach(var e in items){int n=DirSize(e);if(used+n>capacity){blocks++;used=0;}used+=n;}
        return blocks;
    }
    private static void WriteDirectory(Stream data,List<DirItem> items,List<Run> runs,ulong size,int capacity,bool checksums,uint inodeSeed,byte[] block,CancellationToken token)
    {
        int i=0,runIndex=0;
        uint usedInRun=0;
        ulong written=0;
        while(i<items.Count)
        {
            token.ThrowIfCancellationRequested();Array.Clear(block);int pos=0,last=0;
            while(i<items.Count&&pos+DirSize(items[i])<=capacity)
            {
                var e=items[i++];int len=DirSize(e);last=pos;
                W32(block,pos,e.Node.Number);W16(block,pos+4,(ushort)len);block[pos+6]=(byte)e.Name.Length;
                block[pos+7]=e.Node.Entry.Node.Type switch{0x4000=>(byte)2,0xa000=>(byte)7,_=>(byte)1};
                e.Name.CopyTo(block,pos+8);pos+=len;
            }
            W16(block,last+4,(ushort)(capacity-last));
            if(checksums)Ext4Checksums.SetDirectory(inodeSeed,block);
            if(runIndex>=runs.Count||written>=size)throw new InvalidDataException("Directory allocation exhausted.");
            var run=runs[runIndex];
            if((ulong)run.Logical+usedInRun!=written/Block)throw new InvalidDataException("Directory extent gap.");
            data.Position=checked(((long)run.Start+usedInRun)*Block);
            data.Write(block);written+=Block;
            if(++usedInRun==run.Count){runIndex++;usedInRun=0;}
        }
        if(written!=size||runIndex!=runs.Count||usedInRun!=0)throw new InvalidDataException("Directory allocation mismatch.");
    }
    private static byte[] EncodeAttrs(IReadOnlyList<WorkspaceXattr> attrs)
    {
        if(attrs.Count==0)return Array.Empty<byte>();
        if(attrs.Count>128)throw new NotSupportedException("Too many external xattrs.");
        byte[] result=new byte[Block];W32(result,0,0xea020000);W32(result,4,1);W32(result,8,1);
        var rows=attrs.Select(a=>(Index:a.NamespaceIndex,Name:Convert.FromHexString(a.NameHex),Value:Convert.FromBase64String(a.ValueBase64)))
            .OrderBy(a=>a.Index).ThenBy(a=>a.Name.Length).ThenBy(a=>Convert.ToHexString(a.Name),StringComparer.Ordinal).ToArray();
        int pos=32,end=Block;uint blockHash=0;bool zeroHash=false;
        var names=new HashSet<(byte,string)>();
        foreach(var a in rows)
        {
            if(a.Index is not (1 or 2 or 3 or 4 or 6)||a.Name.Length>255||a.Name.Contains((byte)0)||
                ((a.Index is 2 or 3)?a.Name.Length!=0:a.Name.Length==0)||
                a.Value.Length>Block||!names.Add((a.Index,Convert.ToHexString(a.Name))))
                throw new NotSupportedException("Unsupported xattr.");
            int entry=(16+a.Name.Length+3)&~3,value=(a.Value.Length+3)&~3;end-=value;
            if(end<pos+entry+4)throw new NotSupportedException("Xattrs exceed one external block.");
            result[pos]=(byte)a.Name.Length;result[pos+1]=a.Index;W16(result,pos+2,(ushort)(value==0?0:end));
            W32(result,pos+8,(uint)a.Value.Length);a.Name.CopyTo(result,pos+16);a.Value.CopyTo(result,end);
            uint hash=0;foreach(byte c in a.Name)hash=BitOperations.RotateLeft(hash,5)^c;
            for(int j=0;j<value;j+=4)hash=BitOperations.RotateLeft(hash,16)^BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(end+j));
            W32(result,pos+12,hash);zeroHash|=hash==0;blockHash=BitOperations.RotateLeft(blockHash,16)^hash;pos+=entry;
        }
        W32(result,12,zeroHash?0:blockHash);return result;
    }
    private readonly record struct LogicalRegion(uint Logical,uint Count);
    // Infer holes from content, not original allocation evidence. Read and hash
    // the whole blob before planning; bounded region count and fixed memory.
    private static IReadOnlyList<LogicalRegion> NonzeroRegions(string workspace,WorkspaceEntry entry,byte[] buffer,CancellationToken token)
    {
        string path=Path.Combine(workspace,"blobs",entry.Blob!);ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if((ulong)input.Length!=entry.Node.Size||Ceil(entry.Node.Size,Block)>uint.MaxValue)
            throw new InvalidDataException("Sparse blob size outside supported logical address range.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long left=input.Length;uint logical=0;
        var regions=new List<LogicalRegion>();
        while(left>0)
        {
            token.ThrowIfCancellationRequested();
            int n=(int)Math.Min(left,buffer.Length);input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);
            for(int at=0;at<n;at+=Block,logical++)
            {
                if(!HasNonzero(buffer.AsSpan(at,Math.Min(Block,n-at))))continue;
                if(regions.Count!=0&&regions[^1].Logical+regions[^1].Count==logical)
                    regions[^1]=regions[^1] with{Count=regions[^1].Count+1};
                else
                {
                    if(regions.Count>=65536)throw new NotSupportedException("Sparse region limit exceeded.");
                    regions.Add(new(logical,1));
                }
            }
            left-=n;
        }
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Sparse planning digest mismatch.");
        return regions.AsReadOnly();
    }
    private static bool HasNonzero(ReadOnlySpan<byte> data)
    {
        return data.ContainsAnyExcept((byte)0);
    }
    private static void WriteData(Stream output,Stream input,List<Run> runs,ulong size,string? expected,byte[] bytes,CancellationToken token)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ulong position=0;
        void Transfer(ulong count,bool hole)
        {
            while(count>0)
            {
                token.ThrowIfCancellationRequested();int n=(int)Math.Min(count,(ulong)bytes.Length);
                input.ReadExactly(bytes.AsSpan(0,n));hash.AppendData(bytes,0,n);
                if(hole)
                {
                    if(HasNonzero(bytes.AsSpan(0,n)))throw new InvalidDataException("Sparse plan changed.");
                }
                else output.Write(bytes,0,n);
                position+=(uint)n;count-=(uint)n;
            }
        }
        foreach(var run in runs)
        {
            ulong start=(ulong)run.Logical*Block;
            if(start<position||start>=size)throw new InvalidDataException("Invalid logical extent position.");
            Transfer(start-position,true);
            output.Position=(long)run.Start*Block;
            Transfer(Math.Min(size-position,(ulong)run.Count*Block),false);
        }
        Transfer(size-position,true);
        if(input.ReadByte()!=-1||(expected!=null&&Convert.ToHexStringLower(hash.GetHashAndReset())!=expected))
            throw new InvalidDataException("Data allocation or digest mismatch.");
    }
    private static ulong Ceil(ulong n,ulong d)=>n/d+(n%d==0?0ul:1ul);
    private static void SetBits(byte[] bitmap,uint start,uint count)
    {
        uint end=checked(start+count);
        if(end>(uint)bitmap.Length*8)throw new InvalidDataException("Bitmap range exceeded.");
        while(start<end&&start%8!=0)Bit(bitmap,start++);
        int whole=(int)((end-start)/8);
        if(whole!=0){bitmap.AsSpan((int)(start/8),whole).Fill(0xff);start+=(uint)whole*8;}
        while(start<end)Bit(bitmap,start++);
    }
    private static void Bit(byte[] bitmap,uint bit)=>bitmap[bit/8]|=(byte)(1<<(int)(bit%8));
    private static void W16(byte[] b,int p,ushort n)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),n);
    private static void W32(byte[] b,int p,uint n)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),n);
}
