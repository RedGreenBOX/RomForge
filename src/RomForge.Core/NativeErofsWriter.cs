using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record NativeErofsRecipe(int SchemaVersion,string ManifestSha256,long MaxImageBytes,
    long MaxContentBytes,long TimestampSeconds,string Compression="none",bool CompactIndexes=false,bool InlineTails=false)
{
    public static NativeErofsRecipe ReadFile(string path)=>RecipeJson.Read<NativeErofsRecipe>(path);
}
public sealed record NativeErofsResult(string Output,long Bytes,string Sha256,int Entries,int Inodes,
    string Status,bool ObservedMatch,bool MetadataRoundtripVerified,bool FlashEnabled);

/// <summary>Experimental 4KiB single-device EROFS writer directly from a v1 EROFS ledger.
/// No host materialization, external process, AVB or device operations.</summary>
public static class NativeErofsWriter
{
    private const int Block=4096;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private sealed class InodePlan
    {
        internal required WorkspaceEntry Entry;
        internal required byte[] Xattrs;
        internal readonly List<WorkspaceEntry> Aliases=new();
        internal List<DirectoryItem>? Children;
        internal ulong Nid,Size;
        internal uint Start,Links,Number;
        internal List<CompressionRun>? Runs;
        internal int IndexBytes;
        internal bool Compact;
        internal int TailBytes;
    }
    private readonly record struct CompressionRun(int Bytes,bool Compressed);
    private sealed record DirectoryItem(byte[] Name,InodePlan Inode);
    public static NativeErofsResult Build(string workspace,string output,NativeErofsRecipe recipe,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxImageBytes<Block*3||recipe.MaxContentBytes<0||recipe.TimestampSeconds<0||recipe.Compression is not ("none" or "lz4")||(recipe.CompactIndexes&&recipe.Compression!="lz4"))
            throw new InvalidDataException("Invalid native EROFS recipe.");
        workspace=Path.GetFullPath(workspace);output=PipelinePaths.NewDirectory(output,workspace);
        string manifestFile=Path.Combine(workspace,"workspace.json");
        string manifestSha=PipelinePaths.Hash(manifestFile,token);
        if(manifestSha!=SuperBuildRecipe.Digest(recipe.ManifestSha256))throw new InvalidDataException("Manifest hash mismatch.");
        var manifest=ImageWorkspace.ReadManifest(workspace);
        if(manifest.Format!="EROFS"||!manifest.TraversalComplete||manifest.ContentBytes>recipe.MaxContentBytes)
            throw new NotSupportedException("Complete, bounded EROFS ledger required; cross-format conversion is not supported.");
        var byPath=new Dictionary<string,InodePlan>(StringComparer.Ordinal);
        var byId=new Dictionary<ulong,InodePlan>();
        var plans=new List<InodePlan>();var blobNames=new HashSet<string>(StringComparer.Ordinal);
        long content=0,attributes=0;
        byte[] transferBuffer=new byte[1024*1024];
        foreach(var entry in manifest.Entries.OrderBy(x=>x.Path=="/"?0:1).ThenBy(x=>x.Path,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();ValidatePath(entry.Path);
            var node=entry.Node;
            if(node.Type is not (0x4000 or 0x8000 or 0xa000)||entry.XattrStatus!="read"||entry.Xattrs==null)
                throw new NotSupportedException("Special node or unreadable xattrs: "+entry.Path);
            byte[] xattrs=EncodeXattrs(entry.Xattrs);
            attributes=checked(attributes+xattrs.Length);
            if(attributes>64L*1024*1024)throw new InvalidDataException("Xattr memory budget exceeded.");
            if(node.Type==0x4000)
            {
                if(entry.ContentStatus!="directory")throw new InvalidDataException("Unreadable directory.");
            }
            else
            {
                if(node.Size>(ulong)(recipe.MaxContentBytes-content))throw new InvalidDataException("Content budget exceeded.");
                content+=(long)node.Size;
                _=SuperBuildRecipe.Digest(entry.Sha256);
                if(node.Type==0x8000)
                {
                    if(entry.ContentStatus!="exported"||entry.Blob==null||entry.Blob.Length!=12||
                        !entry.Blob.EndsWith(".bin",StringComparison.Ordinal)||!entry.Blob[..8].All(char.IsAsciiDigit)||
                        !blobNames.Add(entry.Blob))
                        throw new InvalidDataException("Invalid or repeated blob identifier.");
                }
                else
                {
                    if(entry.ContentStatus!="link-recorded"||entry.LinkBase64==null||node.Size is <1 or >4096)
                        throw new InvalidDataException("Invalid symbolic link evidence.");
                    _=LinkBytes(entry);
                }
            }
            if(byId.TryGetValue(node.Id,out var plan))
            {
                if(node.Type!=0x8000||plan.Entry.Node.Type!=0x8000||node.Mode!=plan.Entry.Node.Mode||
                    node.Uid!=plan.Entry.Node.Uid||node.Gid!=plan.Entry.Node.Gid||node.Size!=plan.Entry.Node.Size||
                    !string.Equals(entry.Sha256,plan.Entry.Sha256,StringComparison.OrdinalIgnoreCase)||
                    !xattrs.AsSpan().SequenceEqual(plan.Xattrs))
                    throw new NotSupportedException("Inconsistent or unsupported inode alias.");
            }
            else
            {
                plan=new InodePlan{Entry=entry,Xattrs=xattrs,Size=node.Size,Number=(uint)plans.Count+1};
                if(node.Type==0x4000)plan.Children=new();
                byId.Add(node.Id,plan);plans.Add(plan);
            }
            plan.Aliases.Add(entry);
            if(!byPath.TryAdd(entry.Path,plan))throw new InvalidDataException("Duplicate path.");
        }
        if(content!=manifest.ContentBytes)throw new InvalidDataException("Ledger content total mismatch.");
        if(!byPath.TryGetValue("/",out var root)||root.Children==null||plans[0]!=root)
            throw new InvalidDataException("Missing root directory.");
        foreach(var (path,plan) in byPath)
        {
            token.ThrowIfCancellationRequested();
            if(path=="/")continue;
            int slash=path.LastIndexOf('/');string parent=slash==0?"/":path[..slash];
            if(!byPath.TryGetValue(parent,out var p)||p.Children==null)throw new InvalidDataException("Missing parent directory.");
            p.Children.Add(new(Utf8.GetBytes(path[(slash+1)..]),plan));
        }
        foreach(var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            if(plan.Children==null){plan.Links=(uint)plan.Aliases.Count;continue;}
            string path=plan.Entry.Path;int slash=path.LastIndexOf('/');
            string parent=path=="/"||slash==0?"/":path[..slash];
            plan.Links=checked(2u+(uint)plan.Children.Count(x=>x.Inode.Children!=null));
            plan.Children.Add(new("."u8.ToArray(),plan));plan.Children.Add(new(".."u8.ToArray(),byPath[parent]));
            plan.Children.Sort((a,b)=>a.Name.AsSpan().SequenceCompareTo(b.Name));
            ulong size=0;int used=0;
            foreach(var item in plan.Children)
            {
                int cost=12+item.Name.Length;
                if(used+cost>Block){size+=Block;used=0;}
                used+=cost;
            }
            if(used>0)size+=Block;
            if(size>64*1024*1024)throw new InvalidDataException("Directory exceeds reader limit.");
            plan.Size=size;
        }
        // Superblock in block zero. Place each extended inode plus inline xattrs
        // in a 32-byte slot sequence, never spanning a metadata block.
        long indexBudget=0;
        byte[] compressionBuffer=recipe.Compression=="lz4"?new byte[4*Block]:Array.Empty<byte>();
        if(recipe.Compression=="lz4")
        {
            foreach(var plan in plans.Where(p=>p.Entry.Node.Type==0x8000&&p.Size>=4*Block))
            {
                token.ThrowIfCancellationRequested();
                ulong count=Align(plan.Size,Block)/Block;
                if(count>1_000_000)continue; // explicit flat fallback for very large files
                var runs=PlanCompression(workspace,plan.Entry,compressionBuffer,token);
                ulong blocks=(ulong)runs.Count;
                int extra=checked((int)(Align((ulong)(64+plan.Xattrs.Length),8)-(ulong)(64+plan.Xattrs.Length)+16+count*8));
                // Save more physical bytes than the additional index data plus a metadata block.
                if((count-blocks)*Block>(ulong)extra+Block)
                {
                    indexBudget=checked(indexBudget+extra);
                    if(indexBudget>64L*1024*1024)throw new InvalidDataException("Compressed index budget exceeded.");
                    plan.Runs=runs;plan.IndexBytes=extra;plan.Compact=recipe.CompactIndexes;
                }
            }
        }
        ulong meta=0;
        foreach(var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            int bytes=64+plan.Xattrs.Length;
            if(bytes>Block)throw new NotSupportedException("Inline xattrs exceed one metadata block.");
            // Only flat regular files and symbolic links; compressed tails
            // have a different format and remain out of scope.
            if(recipe.InlineTails&&plan.Runs==null&&plan.Children==null)
            {
                int tail=(int)(plan.Size%Block);
                if(tail>0&&bytes+tail<=Block)plan.TailBytes=tail;
            }
            if(meta%Block+(uint)(bytes+plan.TailBytes)>Block)meta=Align(meta,Block);
            plan.Nid=meta/32;
            if(plan.Compact)
            {
                ulong header=Align(meta+(uint)bytes,8);
                ulong first=header+8,count=Align(plan.Size,Block)/Block;
                ulong prefix=Math.Min(count,((32-first%32)%32)/4);
                ulong middle=(count-prefix)/16*16;
                ulong suffix=count-prefix-middle;
                ulong end=first+Align(prefix*4,8)+middle*2+Align(suffix*4,8);
                plan.IndexBytes=checked((int)(end-meta-(uint)bytes));
            }
            meta=Align(checked(meta+(uint)bytes+(uint)plan.IndexBytes+(uint)plan.TailBytes),32);
        }
        ulong next=1+Align(meta,Block)/Block;
        foreach(var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            if(plan.Size==0||plan.Size==(ulong)plan.TailBytes){plan.Start=uint.MaxValue;continue;}
            if(next>=uint.MaxValue)throw new InvalidDataException("32-bit EROFS block address exceeded.");
            plan.Start=(uint)next;next=checked(next+(plan.Runs!=null?(ulong)plan.Runs.Count:Align(plan.Size-(uint)plan.TailBytes,Block)/Block));
        }
        if(next>uint.MaxValue||next>(ulong)recipe.MaxImageBytes/Block)
            throw new InvalidDataException("Native image exceeds limit.");
        long length=checked((long)next*Block);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var f=new FileStream(stage,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.RandomAccess))
            {
                created=true;f.SetLength(length);
                byte[] sb=new byte[128];W32(sb,0,0xe0f5e1e2);sb[12]=12;
                W16(sb,14,checked((ushort)root.Nid));W64(sb,16,(ulong)plans.Count);
                W64(sb,24,(ulong)recipe.TimestampSeconds);W32(sb,36,(uint)next);W32(sb,40,1);
                if(plans.Any(p=>p.Runs!=null))W32(sb,80,1); // zero-padded LZ4
                Convert.FromHexString(manifestSha).AsSpan(0,16).CopyTo(sb.AsSpan(48));
                "RomForge"u8.CopyTo(sb.AsSpan(64));f.Position=1024;f.Write(sb);
                byte[] inode=new byte[64];
                byte[] physical=new byte[Block];
                foreach(var plan in plans)
                {
                    token.ThrowIfCancellationRequested();
                    var node=plan.Entry.Node;Array.Clear(inode);
                    W16(inode,0,plan.Runs!=null?(plan.Compact?(ushort)7:(ushort)3):(plan.TailBytes>0?(ushort)5:(ushort)1)); // extended, FULL compressed or FLAT_PLAIN
                    W16(inode,2,plan.Xattrs.Length==0?(ushort)0:checked((ushort)(1+(plan.Xattrs.Length-12)/4)));
                    W16(inode,4,node.Mode);W64(inode,8,plan.Size);W32(inode,16,plan.Runs!=null?(uint)plan.Runs.Count:plan.Start);
                    W32(inode,20,plan.Number);W32(inode,24,node.Uid);W32(inode,28,node.Gid);
                    W64(inode,32,(ulong)recipe.TimestampSeconds);W32(inode,44,plan.Links);
                    f.Position=checked(Block+(long)plan.Nid*32);f.Write(inode);f.Write(plan.Xattrs);
                    long tailOffset=f.Position;
                    if(plan.Runs!=null){if(plan.Compact)WriteCompactIndexes(f,plan);else WriteIndexes(f,plan);}
                    if(plan.Children!=null)
                    {
                        f.Position=(long)plan.Start*Block;WriteDirectory(f,plan.Children,physical,token);
                    }
                    else if(node.Type==0xa000)
                    {
                        byte[] link=LinkBytes(plan.Entry);
                        int full=link.Length-plan.TailBytes;
                        if(full!=0){f.Position=(long)plan.Start*Block;f.Write(link,0,full);}
                        if(plan.TailBytes!=0){f.Position=tailOffset;f.Write(link,full,plan.TailBytes);}
                    }
                    else
                    {
                        if(plan.Size>(ulong)plan.TailBytes)f.Position=(long)plan.Start*Block;
                        for(int i=0;i<plan.Aliases.Count;i++)
                            if(i==0&&plan.Runs!=null)WriteCompressed(workspace,plan,f,compressionBuffer,physical,token);
                            else if(i==0&&plan.TailBytes>0)CopyFlatWithTail(workspace,plan,f,tailOffset,transferBuffer,token);
                            else CopyBlob(workspace,plan.Aliases[i],i==0?f:Stream.Null,transferBuffer,token);
                    }
                }
                f.Flush(true);
                // Runtime readback uses the independent read path, not host metadata.
                var fs=new VirtualImageReader(f);
                var inventory=fs.Inventory(recipe.MaxContentBytes,token);
                if(!inventory.TraversalComplete||inventory.Entries.Count!=byPath.Count)
                    throw new InvalidDataException("Image readback traversal mismatch.");
                var observedIds=new Dictionary<ulong,ulong>();var reverseIds=new Dictionary<ulong,ulong>();
                foreach(var actual in inventory.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if(!byPath.TryGetValue(actual.Path,out var expected))throw new InvalidDataException("Unexpected readback path.");
                    var a=actual.Node;var n=expected.Entry.Node;
                    if(a.Mode!=n.Mode||a.Uid!=n.Uid||a.Gid!=n.Gid||
                        (n.Type!=0x4000&&(a.Size!=n.Size||actual.ContentStatus!="hashed"||
                            !string.Equals(actual.Sha256,expected.Entry.Sha256,StringComparison.OrdinalIgnoreCase)))||
                        !EncodeXattrs(fs.ReadXattrs(a)).AsSpan().SequenceEqual(expected.Xattrs))
                        throw new InvalidDataException("Readback content or metadata mismatch: "+actual.Path);
                    if(observedIds.TryGetValue(n.Id,out ulong old)&&old!=a.Id||
                        reverseIds.TryGetValue(a.Id,out ulong other)&&other!=n.Id)
                        throw new InvalidDataException("Readback inode topology mismatch.");
                    observedIds[n.Id]=a.Id;reverseIds[a.Id]=n.Id;
                }
            }
            if(PipelinePaths.Hash(manifestFile,token)!=manifestSha)throw new InvalidDataException("Manifest changed.");
            string sha=PipelinePaths.Hash(stage,token);token.ThrowIfCancellationRequested();
            File.Move(stage,output,false);created=false;
            // v1 ledger lacks authoritative inode timestamps and full link counts.
            return new(output,length,sha,byPath.Count,plans.Count,"EXPERIMENTAL_NATIVE_EROFS",true,false,false);
        }
        finally{if(created)File.Delete(stage);}
    }
    private static List<CompressionRun> PlanCompression(string workspace,WorkspaceEntry entry,byte[] bytes,CancellationToken token)
    {
        string path=Path.Combine(workspace,"blobs",entry.Blob!);ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if((ulong)input.Length!=entry.Node.Size)throw new InvalidDataException("Blob length mismatch.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var runs=new List<CompressionRun>();
        long left=input.Length;
        while(left>0)
        {
            token.ThrowIfCancellationRequested();
            int n=(int)Math.Min(left,bytes.Length);input.ReadExactly(bytes.AsSpan(0,n));hash.AppendData(bytes,0,n);
            byte[]? encoded=n==bytes.Length?Lz4BlockEncoder.Encode(bytes,token):null;
            if(encoded!=null&&encoded.Length<=Block&&encoded[0]!=0)
                runs.Add(new(n,true));
            else for(int i=0;i<n;i+=Block)runs.Add(new(Math.Min(Block,n-i),false));
            left-=n;
        }
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Blob hash mismatch during compression planning.");
        return runs;
    }
    private sealed record CompactRow(int Type,int Back,int Forward);
    private static void WriteCompactIndexes(Stream output,InodePlan plan)
    {
        output.Position=checked((long)Align((ulong)output.Position,8));
        byte[] header=new byte[8];W16(header,4,1);output.Write(header);
        ulong first=(ulong)output.Position;
        var rows=new List<CompactRow>();
        foreach(var run in plan.Runs!)
        {
            rows.Add(new(run.Compressed?1:0,0,0));
            if(run.Compressed)for(int j=1;j<run.Bytes/Block;j++)rows.Add(new(2,j,run.Bytes/Block-j));
        }
        if((ulong)rows.Count!=Align(plan.Size,Block)/Block)throw new InvalidDataException("Compact index count mismatch.");
        int prefix=Math.Min(rows.Count,(int)(((32-first%32)%32)/4));
        int middle=(rows.Count-prefix)/16*16;
        uint next=plan.Start;
        void Pack(int start,int count,int slots,int bytes)
        {
            byte[] pack=new byte[bytes];int bits=(bytes-4)*8/slots;
            uint physicalBase=checked(next-1);
            for(int i=0;i<count;i++)
            {
                var row=rows[start+i];int value;
                if(row.Type==2)value=i==slots-1?row.Forward:row.Back;
                else{value=0;next++;}
                value|=row.Type<<12;
                for(int j=0;j<14;j++)if((value&(1<<j))!=0)
                {
                    int bit=i*bits+j;pack[bit/8]|=(byte)(1<<(bit%8));
                }
            }
            W32(pack,bytes-4,physicalBase);output.Write(pack);
        }
        for(int i=0;i<prefix;i+=2)Pack(i,Math.Min(2,prefix-i),2,8);
        for(int i=prefix;i<prefix+middle;i+=16)Pack(i,16,16,32);
        for(int i=prefix+middle;i<rows.Count;i+=2)Pack(i,Math.Min(2,rows.Count-i),2,8);
        if(next-plan.Start!=(uint)plan.Runs!.Count)throw new InvalidDataException("Compact physical block count mismatch.");
    }
    private static void WriteIndexes(Stream output,InodePlan plan)
    {
        // Map header at aligned end of inode/xattrs, plus eight reserved bytes.
        output.Position=checked((long)Align((ulong)output.Position,8));
        output.Write(new byte[16]);
        uint physical=plan.Start;byte[] row=new byte[8];
        foreach(var run in plan.Runs!)
        {
            Array.Clear(row);W16(row,0,run.Compressed?(ushort)1:(ushort)0);W32(row,4,physical++);
            output.Write(row);
            if(run.Compressed)
            {
                int count=run.Bytes/Block;
                for(int j=1;j<count;j++)
                {
                    Array.Clear(row);W16(row,0,2);W16(row,4,(ushort)j);W16(row,6,(ushort)(count-j));
                    output.Write(row);
                }
            }
        }
    }
    private static void WriteCompressed(string workspace,InodePlan plan,Stream output,byte[] bytes,byte[] physical,CancellationToken token)
    {
        var entry=plan.Entry;
        string path=Path.Combine(workspace,"blobs",entry.Blob!);ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if((ulong)input.Length!=entry.Node.Size)throw new InvalidDataException("Blob length mismatch.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(var run in plan.Runs!)
        {
            token.ThrowIfCancellationRequested();input.ReadExactly(bytes.AsSpan(0,run.Bytes));hash.AppendData(bytes,0,run.Bytes);
            Array.Clear(physical);
            if(run.Compressed)
            {
                byte[] encoded=Lz4BlockEncoder.Encode(bytes.AsSpan(0,run.Bytes),token);
                if(encoded.Length>Block||encoded[0]==0)throw new InvalidDataException("Compression plan changed.");
                encoded.CopyTo(physical,Block-encoded.Length);
            }
            else bytes.AsSpan(0,run.Bytes).CopyTo(physical);
            output.Write(physical);
        }
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Blob hash mismatch during compressed write.");
    }
    private static void ValidatePath(string path)
    {
        if(path=="/")return;
        if(path.Length>4096||!path.StartsWith('/')||path.Contains('\0'))throw new InvalidDataException("Invalid virtual path.");
        var pieces=path[1..].Split('/');
        if(pieces.Length>128||pieces.Any(p=>p.Length==0||p is "." or ".."||p.Any(char.IsControl)||Utf8.GetByteCount(p)>255))
            throw new InvalidDataException("Unsupported virtual path component.");
    }
    private static byte[] EncodeXattrs(IReadOnlyList<WorkspaceXattr> attrs)
    {
        if(attrs.Count==0)return Array.Empty<byte>();
        if(attrs.Count>1024)throw new InvalidDataException("Too many inline xattrs.");
        using var output=new MemoryStream();output.Write(new byte[12]);
        var seen=new HashSet<(byte,string)>();
        foreach(var a in attrs.OrderBy(x=>x.NamespaceIndex).ThenBy(x=>x.NameHex,StringComparer.OrdinalIgnoreCase))
        {
            byte[] name=Convert.FromHexString(a.NameHex),value=Convert.FromBase64String(a.ValueBase64);
            if(a.NamespaceIndex is not (1 or 2 or 3 or 4 or 6)||name.Length>255||name.Contains((byte)0)||
                ((a.NamespaceIndex is 2 or 3)?name.Length!=0:name.Length==0)||
                value.Length>ushort.MaxValue||!seen.Add((a.NamespaceIndex,Convert.ToHexStringLower(name))))
                throw new NotSupportedException("Unsupported or duplicate EROFS xattr.");
            int padded=(4+name.Length+value.Length+3)&~3;
            if(padded>Block-64-output.Length)throw new NotSupportedException("Inline xattrs exceed native writer limit.");
            byte[] header=new byte[4];header[0]=(byte)name.Length;header[1]=a.NamespaceIndex;
            W16(header,2,(ushort)value.Length);output.Write(header);output.Write(name);output.Write(value);
            while(output.Length%4!=0)output.WriteByte(0);
        }
        return output.ToArray();
    }
    private static byte[] LinkBytes(WorkspaceEntry entry)
    {
        byte[] bytes=Convert.FromBase64String(entry.LinkBase64!);
        if((ulong)bytes.Length!=entry.Node.Size||bytes.Contains((byte)0)||
            Convert.ToHexStringLower(SHA256.HashData(bytes))!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Link target mismatch.");
        return bytes;
    }
    private static void CopyFlatWithTail(string workspace,InodePlan plan,Stream output,long tailOffset,byte[] buffer,CancellationToken token)
    {
        var entry=plan.Entry;
        string path=Path.Combine(workspace,"blobs",entry.Blob!);ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if((ulong)input.Length!=plan.Size)throw new InvalidDataException("Inline blob size mismatch.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long left=input.Length-plan.TailBytes;
        if(left!=0)output.Position=(long)plan.Start*Block;
        while(left>0)
        {
            token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,buffer.Length);
            input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);output.Write(buffer,0,n);left-=n;
        }
        token.ThrowIfCancellationRequested();
        input.ReadExactly(buffer.AsSpan(0,plan.TailBytes));hash.AppendData(buffer,0,plan.TailBytes);
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Inline blob digest mismatch.");
        output.Position=tailOffset;output.Write(buffer,0,plan.TailBytes);
    }
    private static void CopyBlob(string workspace,WorkspaceEntry entry,Stream output,byte[] buffer,CancellationToken token)
    {
        string path=Path.Combine(workspace,"blobs",entry.Blob!);ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if((ulong)input.Length!=entry.Node.Size)throw new InvalidDataException("Blob length mismatch.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long left=input.Length;
        while(left>0)
        {
            token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,buffer.Length);
            input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);output.Write(buffer,0,n);left-=n;
        }
        if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(entry.Sha256))
            throw new InvalidDataException("Blob hash mismatch.");
    }
    private static void WriteDirectory(Stream output,IReadOnlyList<DirectoryItem> items,byte[] block,CancellationToken token)
    {
        int start=0;
        while(start<items.Count)
        {
            token.ThrowIfCancellationRequested();
            int end=start,used=0;
            while(end<items.Count&&used+12+items[end].Name.Length<=Block)
            {used+=12+items[end].Name.Length;end++;}
            Array.Clear(block);int names=(end-start)*12;
            for(int i=start;i<end;i++)
            {
                var item=items[i];int p=(i-start)*12;
                W64(block,p,item.Inode.Nid);W16(block,p+8,(ushort)names);
                block[p+10]=item.Inode.Entry.Node.Type switch{0x4000=> (byte)2,0xa000=>(byte)7,_=>(byte)1};
                item.Name.CopyTo(block,names);names+=item.Name.Length;
            }
            output.Write(block);start=end;
        }
    }
    private static ulong Align(ulong n,uint a)=>checked(n+(a-n%a)%a);
    private static void W16(byte[] b,int p,ushort n)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),n);
    private static void W32(byte[] b,int p,uint n)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),n);
    private static void W64(byte[] b,int p,ulong n)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(p),n);
}
