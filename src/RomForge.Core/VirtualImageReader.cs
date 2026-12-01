using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record VirtualNode(string Name,ulong Id,ushort Mode,uint Uid,uint Gid,ulong Size)
{
    public int Type=>Mode&0xf000;
}
public sealed record ImagePropertyEvidence(string Path,BuildProperties Properties);
public sealed record ImageTreeEntry(string Path,VirtualNode Node,string? Sha256,string ContentStatus);
public sealed record ImageTreeInventory(IReadOnlyList<ImageTreeEntry> Entries,bool TraversalComplete,long HashedBytes);
public sealed record ThreeImageDifference(string Path,ImageTreeEntry? Base,ImageTreeEntry? Donor,ImageTreeEntry? Stock,string Status);
public sealed record ThreeImageReport(string Status,bool TraversalComplete,int PathsCompared,IReadOnlyList<ThreeImageDifference> Differences);

/// <summary>Read-only virtual paths, no extraction to host paths and no symlink following. Caller owns stream.</summary>
public sealed class VirtualImageReader
{
    private readonly ErofsFlatReader? erofs;
    private readonly Ext4Reader? ext;
    public VirtualNode Root {get;}
    public string Format {get;}
    private readonly bool cacheMetadata;
    private ulong cachedDirectory;
    private IReadOnlyDictionary<string,VirtualNode>? cachedChildren;
    // Caching is appropriate only for a stable, read-only image. Mutable callers can opt out.
    public VirtualImageReader(Stream stream,bool cacheMetadata=true)
    {
        this.cacheMetadata=cacheMetadata;
        var info=FileSystemInspector.Read(stream);Format=info.Format;
        if(info.Format=="EROFS"){erofs=new(stream,info,cacheMetadata);Root=Node("",erofs.ReadInode(erofs.RootNid));}
        else if(info.Format=="EXT"){ext=new(stream,info,cacheMetadata);Root=Node("",ext.ReadInode(2));}
        else throw new NotSupportedException("Unsupported filesystem.");
        if(Root.Type!=0x4000)throw new InvalidDataException("Root is not a directory.");
    }
    private static VirtualNode Node(string name,ErofsInode n)=>new(name,n.Nid,n.Mode,n.Uid,n.Gid,n.Size);
    private static VirtualNode Node(string name,Ext4Inode n)=>new(name,n.Number,n.Mode,n.Uid,n.Gid,n.Size);
    public IReadOnlyList<VirtualNode> List(VirtualNode dir,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(dir.Type!=0x4000)throw new InvalidDataException("Not a directory.");
        return erofs!=null?erofs.ListDirectory(dir.Id,token).Select(x=>Node(x.Name,x.Inode)).ToArray():
            ext!.ListDirectory(checked((uint)dir.Id),token).Select(x=>Node(x.Name,x.Inode)).ToArray();
    }
    public VirtualNode? Find(string path,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(path);
        if(path=="/")return Root;
        if(path.Length>4096||!path.StartsWith('/')||path.Contains('\0'))throw new ArgumentException("Invalid virtual path.");
        string[] parts=path[1..].Split('/');
        if(parts.Length>128||parts.Any(x=>x.Length==0||x is "." or ".."))throw new ArgumentException("Invalid virtual path.");
        VirtualNode current=Root;
        var visited=new HashSet<ulong>();
        foreach(string part in parts)
        {
            token.ThrowIfCancellationRequested();
            if(current.Type!=0x4000)throw new NotSupportedException("Cannot follow links or non-directory path components.");
            if(!visited.Add(current.Id))throw new InvalidDataException("Directory cycle in virtual path.");
            VirtualNode? child;
            if(cacheMetadata&&cachedChildren!=null&&cachedDirectory==current.Id)
                child=cachedChildren.GetValueOrDefault(part);
            else
            {
                var children=List(current,token);
                if(cacheMetadata&&children.Count<=2048)
                {
                    cachedChildren=children.ToDictionary(n=>n.Name,StringComparer.Ordinal);cachedDirectory=current.Id;
                    child=cachedChildren.GetValueOrDefault(part);
                }
                else child=children.SingleOrDefault(x=>x.Name.Equals(part,StringComparison.Ordinal));
            }
            if(child==null)return null;
            if(child.Type==0x4000&&visited.Contains(child.Id))throw new InvalidDataException("Directory cycle in virtual path.");
            current=child;
        }
        return current;
    }
    public void CopyFile(VirtualNode node,Stream output,long maxBytes,CancellationToken token=default)
    {
        if(node.Type!=0x8000)throw new InvalidDataException("Not a regular file.");
        if(erofs!=null)erofs.CopyRegularFile(node.Id,output,maxBytes,token);
        else ext!.CopyRegularFile(checked((uint)node.Id),output,maxBytes,token);
    }
    public byte[] ReadLink(VirtualNode node,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(node.Type!=0xa000)throw new InvalidDataException("Not a symbolic link.");
        return erofs!=null?erofs.ReadSymbolicLink(node.Id):ext!.ReadSymbolicLink(checked((uint)node.Id),token);
    }
    public IReadOnlyList<WorkspaceXattr> ReadXattrs(VirtualNode node)
    {
        return erofs!=null
            ? erofs.ReadXattrs(node.Id).Select(x=>new WorkspaceXattr(x.NamespaceIndex,x.NameHex,x.ValueBase64)).ToArray()
            : ext!.ReadAllXattrs(checked((uint)node.Id)).Select(x=>new WorkspaceXattr(x.NamespaceIndex,x.NameHex,x.ValueBase64)).ToArray();
    }
    public ImagePropertyEvidence ReadBuildProperties(CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var found=new List<(string Path,VirtualNode Node)>();
        foreach(string path in new[]{"/build.prop","/system/build.prop"})
        {
            // A non-directory system entry must never be followed, but must not hide a valid root build.prop.
            if(path=="/system/build.prop")
            {
                var system=Find("/system",token);
                if(system==null||system.Type!=0x4000)continue;
            }
            var n=Find(path,token);
            if(n!=null&&n.Type==0x8000)found.Add((path,n));
        }
        if(found.Count==0)throw new FileNotFoundException("No build.prop in expected system paths.");
        if(found.Count!=1)throw new InvalidDataException("Multiple build.prop candidates; select explicitly.");
        using var mem=new MemoryStream();CopyFile(found[0].Node,mem,16*1024*1024,token);
        mem.Position=0;using var reader=new StreamReader(mem,new UTF8Encoding(false,true),false);
        return new(found[0].Path,BuildPropertyReader.Read(reader));
    }
    public ImageTreeInventory Inventory(long maxHashBytes,CancellationToken token=default)
    {
        if(maxHashBytes<0)throw new ArgumentOutOfRangeException(nameof(maxHashBytes));
        var entries=new List<ImageTreeEntry>();var visited=new HashSet<ulong>();
        long used=0;bool complete=true;
        void Walk(VirtualNode node,string path,int depth)
        {
            token.ThrowIfCancellationRequested();
            if(entries.Count>=100000||depth>128||path.Length>4096)throw new InvalidDataException("Virtual tree limit exceeded.");
            string? sha=null;string status="metadata-only";IReadOnlyList<VirtualNode>? children=null;
            if(node.Type==0x4000)
            {
                if(!visited.Add(node.Id))throw new InvalidDataException("Directory cycle or alias.");
                try{children=List(node,token);status="directory";}
                catch(NotSupportedException){complete=false;status="unsupported-directory";}
            }
            else if(node.Type is 0x8000 or 0xa000)
            {
                if(node.Size>(ulong)(maxHashBytes-used))status="hash-budget";
                else
                {
                    used+=(long)node.Size;
                    try
                    {
                        if(node.Type==0xa000)sha=Convert.ToHexStringLower(SHA256.HashData(ReadLink(node,token)));
                        else
                        {
                            using var hash=SHA256.Create();using var sink=new CryptoStream(Stream.Null,hash,CryptoStreamMode.Write);
                            CopyFile(node,sink,(long)node.Size,token);sink.FlushFinalBlock();
                            sha=Convert.ToHexStringLower(hash.Hash!);
                        }
                        status="hashed";
                    }
                    catch(NotSupportedException){status="unsupported-content";}
                }
            }
            entries.Add(new(path,node,sha,status));
            if(children!=null)foreach(var child in children)
                Walk(child,path=="/"?"/"+child.Name:path+"/"+child.Name,depth+1);
        }
        Walk(Root,"/",0);return new(entries.AsReadOnly(),complete,used);
    }
}
public static class ImageTreeComparer
{
    public static ThreeImageReport Compare(ImageTreeInventory b,ImageTreeInventory d,ImageTreeInventory s,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var maps=new[]{b,d,s}.Select(t=>t.Entries.ToDictionary(x=>x.Path,StringComparer.Ordinal)).ToArray();
        bool complete=b.TraversalComplete&&d.TraversalComplete&&s.TraversalComplete;
        var paths=maps.SelectMany(x=>x.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var result=new List<ThreeImageDifference>();
        foreach(string path in paths)
        {
            token.ThrowIfCancellationRequested();
            var a=maps[0].GetValueOrDefault(path);var x=maps[1].GetValueOrDefault(path);var y=maps[2].GetValueOrDefault(path);
            string status;
            if(a==null||x==null||y==null)status=complete?"presence-difference":"presence-uncertain";
            else
            {
                var metadata=(a.Node.Mode,a.Node.Uid,a.Node.Gid);
                if(metadata!=(x.Node.Mode,x.Node.Uid,x.Node.Gid)||metadata!=(y.Node.Mode,y.Node.Uid,y.Node.Gid))status="metadata-difference";
                else if(a.Node.Type==0x4000)status="directory-metadata-only";
                else if(a.Node.Size!=x.Node.Size||a.Node.Size!=y.Node.Size)status="size-difference";
                else if(a.Sha256==null||x.Sha256==null||y.Sha256==null)status="content-unknown";
                else status=a.Sha256==x.Sha256&&a.Sha256==y.Sha256?"observed-equal":"content-difference";
            }
            if(status!="observed-equal")result.Add(new(path,a,x,y,status));
        }
        return new("PARTIAL_COMPARISON",complete,paths.Length,result.AsReadOnly());
    }
}
