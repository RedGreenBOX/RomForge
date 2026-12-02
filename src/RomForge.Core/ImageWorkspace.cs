using System.Security.Cryptography;
using System.Text.Json;
namespace RomForge.Core;

public sealed record WorkspaceXattr(byte NamespaceIndex,string NameHex,string ValueBase64);
public sealed record WorkspaceEntry(string Path,VirtualNode Node,string? Blob,string? Sha256,string? LinkBase64,
    IReadOnlyList<WorkspaceXattr>? Xattrs,string ContentStatus,string XattrStatus);
public sealed record WorkspaceManifest(int SchemaVersion,string Format,bool TraversalComplete,long ContentBytes,
    IReadOnlyList<WorkspaceEntry> Entries,bool RebuildVerified);
public sealed record WorkspaceMaterialization(string Directory,int Files,long Bytes,string Status,bool MetadataApplied);

/// <summary>Offline filesystem workspace: host-independent names and raw metadata, no implicit link following.</summary>
public static class ImageWorkspace
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true,MaxDepth=32};
    public static WorkspaceManifest Export(Stream image,string destination,long maxBytes,CancellationToken token=default)
    {
        if(maxBytes<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        token.ThrowIfCancellationRequested();
        destination=NewDestination(destination);
        string stage=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            string blobs=Directory.CreateDirectory(Path.Combine(stage,"blobs")).FullName;
            var manifest=Scan(image,blobs,maxBytes,token);
            WriteManifest(Path.Combine(stage,"workspace.json"),manifest);
            token.ThrowIfCancellationRequested();Directory.Move(stage,destination);return manifest;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }

    /// <summary>Read actual filesystem evidence without materializing any regular-file blobs.
    /// The returned ledger is for comparison only, not a rebuildable workspace.</summary>
    public static WorkspaceManifest Observe(Stream image,long maxBytes,CancellationToken token=default)
        =>Scan(image,null,maxBytes,token);

    internal static void WriteManifest(string path,WorkspaceManifest manifest)
    {
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
        JsonSerializer.Serialize(file,manifest,Json);
    }

    private static WorkspaceManifest Scan(Stream image,string? blobs,long maxBytes,CancellationToken token)
    {
        if(maxBytes<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        token.ThrowIfCancellationRequested();
        var fs=new VirtualImageReader(image);
        var format=fs.Format;
        var inventory=fs.Inventory(0,token);
            var rows=new List<WorkspaceEntry>();long total=0,attributeChars=0;
            foreach(var entry in inventory.Entries)
            {
                token.ThrowIfCancellationRequested();
                string? blob=null,sha=null,link=null;string status=entry.ContentStatus;
                IReadOnlyList<WorkspaceXattr>? attrs=null;string attrStatus="read";
                try
                {
                    attrs=fs.ReadXattrs(entry.Node);
                    foreach(var a in attrs)attributeChars=checked(attributeChars+a.NameHex.Length+a.ValueBase64.Length);
                    if(attributeChars>64L*1024*1024)throw new InvalidDataException("Workspace attribute limit exceeded.");
                }
                catch(NotSupportedException){attrStatus="unsupported";}
                if(entry.Node.Type==0x8000)
                {
                    if(entry.Node.Size>(ulong)(maxBytes-total))status="budget";
                    else
                    {
                        string? id=blobs==null?null:rows.Count.ToString("D8",System.Globalization.CultureInfo.InvariantCulture)+".bin";
                        string? path=id==null?null:Path.Combine(blobs!,id);
                        try
                        {
                            using Stream output=path==null?new CountingDiscardStream():new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536);
                            using var hash=SHA256.Create();
                            using(var sink=new CryptoStream(output,hash,CryptoStreamMode.Write,leaveOpen:true))
                            {
                                fs.CopyFile(entry.Node,sink,(long)entry.Node.Size,token);
                                sink.FlushFinalBlock();
                            }
                            if((ulong)output.Length!=entry.Node.Size)throw new InvalidDataException("Blob length mismatch.");
                            sha=Convert.ToHexStringLower(hash.Hash!);blob=id;
                            total+=output.Length;status=path==null?"observed":"exported";
                        }
                        catch(NotSupportedException){if(path!=null)File.Delete(path);status="unsupported";}
                    }
                }
                else if(entry.Node.Type==0xa000)
                {
                    if(entry.Node.Size>(ulong)(maxBytes-total))status="budget";
                    else try
                    {
                        byte[] data=fs.ReadLink(entry.Node,token);
                        if((ulong)data.Length!=entry.Node.Size)throw new InvalidDataException("Symbolic link length mismatch.");
                        link=Convert.ToBase64String(data);sha=Convert.ToHexStringLower(SHA256.HashData(data));
                        total+=data.Length;status="link-recorded";
                    }
                    catch(NotSupportedException){status="unsupported";}
                }
                rows.Add(new(entry.Path,entry.Node,blob,sha,link,attrs,status,attrStatus));
            }
            token.ThrowIfCancellationRequested();
            return new WorkspaceManifest(1,format,inventory.TraversalComplete,total,rows.AsReadOnly(),false);
    }

    // CryptoStream writes into this sink while hashing. Count actual decoded bytes
    // instead of trusting inode lengths or Stream.Null.Length.
    private sealed class CountingDiscardStream:Stream
    {
        private long length;
        public override bool CanRead=>false;
        public override bool CanSeek=>false;
        public override bool CanWrite=>true;
        public override long Length=>length;
        public override long Position{get=>length;set=>throw new NotSupportedException();}
        public override void Flush(){}
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> buffer)=>length=checked(length+buffer.Length);
    }

    public static WorkspaceManifest ReadManifest(string workspace)=>ReadManifest(workspace,null,default);
    internal static WorkspaceManifest ReadManifest(string workspace,string? expectedHash,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path=Path.Combine(Path.GetFullPath(workspace),"workspace.json");
        Ordinary(path);
        using var file=File.OpenRead(path);
        if(file.Length>128L*1024*1024)throw new InvalidDataException("Workspace manifest too large.");
        if(expectedHash!=null)
        {
            if(PipelinePaths.HashStream(file,token)!=expectedHash)throw new InvalidDataException("Manifest hash mismatch.");
            file.Position=0;
        }
        var m=JsonSerializer.Deserialize<WorkspaceManifest>(file,Json)??throw new InvalidDataException("Missing manifest.");
        if(m.SchemaVersion!=1||m.Format is not ("EXT" or "EROFS")||m.Entries==null||m.Entries.Count is <1 or >100000||m.ContentBytes<0)
            throw new InvalidDataException("Invalid workspace manifest.");
        var paths=new HashSet<string>(StringComparer.Ordinal);
        bool hasRoot=false;
        foreach(var e in m.Entries)
        {
            token.ThrowIfCancellationRequested();
            if(e==null||e.Node==null||!ValidLedgerPath(e.Path)||!paths.Add(e.Path))
                throw new InvalidDataException("Invalid or duplicate manifest entry.");
            if(e.Path=="/"&&e.Node.Type==0x4000)hasRoot=true;
        }
        if(!hasRoot)throw new InvalidDataException("Missing workspace root.");
        token.ThrowIfCancellationRequested();
        return m;
    }
    // Preserve virtual Linux names without allocating substrings for every component.
    private static bool ValidLedgerPath(string? path)
    {
        if(string.IsNullOrEmpty(path)||path.Length>4096||path[0]!='/'||path.Contains('\0'))return false;
        if(path.Length==1)return true;
        ReadOnlySpan<char> remaining=path.AsSpan(1);
        while(true)
        {
            int slash=remaining.IndexOf('/');
            var part=slash<0?remaining:remaining[..slash];
            if(part.IsEmpty||part.SequenceEqual(".".AsSpan())||part.SequenceEqual("..".AsSpan()))return false;
            if(slash<0)return true;
            remaining=remaining[(slash+1)..];
        }
    }

    // Only regular files and directories can be materialized in this first iteration.
    // Do not silently convert symlinks, hardlinks or special nodes into ordinary files.
    public static WorkspaceMaterialization Materialize(string workspace,string destination,long maxBytes,CancellationToken token=default)
    {
        if(maxBytes<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        token.ThrowIfCancellationRequested();
        workspace=Path.GetFullPath(workspace);destination=PipelinePaths.NewDirectory(destination,workspace);
        var manifest=ReadManifest(workspace);
        if(!manifest.TraversalComplete)throw new InvalidDataException("Incomplete workspace traversal.");
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids=new HashSet<ulong>();long size=0;
        foreach(var e in manifest.Entries)
        {
            ValidatePath(e.Path);
            if(!paths.Add(e.Path)||e.Node==null||!ids.Add(e.Node.Id))
                throw new InvalidDataException("Duplicate path, case collision or hardlink.");
            if(e.Node.Type==0x4000&&e.ContentStatus=="directory")continue;
            if(e.Node.Type!=0x8000||e.ContentStatus!="exported"||e.Blob==null||e.Sha256==null)
                throw new NotSupportedException("Workspace contains unsupported or missing content.");
            if(e.Blob.Length!=12||!e.Blob.EndsWith(".bin",StringComparison.Ordinal)||!e.Blob[..8].All(char.IsAsciiDigit))
                throw new InvalidDataException("Invalid blob ID.");
            _=SuperBuildRecipe.Digest(e.Sha256);
            if(e.Node.Size>(ulong)(maxBytes-size))throw new InvalidDataException("Workspace output limit exceeded.");
            size+=(long)e.Node.Size;
        }
        if(manifest.Entries.Count(e=>e.Path=="/"&&e.Node.Type==0x4000)!=1)
            throw new InvalidDataException("Missing root.");
        var directoryPaths=manifest.Entries.Where(e=>e.Node.Type==0x4000).Select(e=>e.Path).ToHashSet(StringComparer.Ordinal);
        foreach(var e in manifest.Entries.Where(e=>e.Path!="/"))
        {
            int slash=e.Path.LastIndexOf('/');
            if(!directoryPaths.Contains(slash==0?"/":e.Path[..slash]))throw new InvalidDataException("Missing parent directory.");
        }
        string stage=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            string Host(string p)=>p=="/"?stage:Path.Combine(stage,p[1..].Replace('/',Path.DirectorySeparatorChar));
            foreach(var e in manifest.Entries.Where(e=>e.Node.Type==0x4000).OrderBy(e=>e.Path.Length))
                Directory.CreateDirectory(Host(e.Path));
            int count=0;byte[] buffer=new byte[1024*1024];
            foreach(var e in manifest.Entries.Where(e=>e.Node.Type==0x8000))
            {
                token.ThrowIfCancellationRequested();
                string blob=Path.Combine(workspace,"blobs",e.Blob!);Ordinary(blob);
                using var input=File.OpenRead(blob);
                if((ulong)input.Length!=e.Node.Size)throw new InvalidDataException("Blob size mismatch.");
                using var output=new FileStream(Host(e.Path),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long left=input.Length;
                while(left>0)
                {
                    token.ThrowIfCancellationRequested();int n=(int)Math.Min(left,buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0,n));hash.AppendData(buffer,0,n);output.Write(buffer,0,n);left-=n;
                }
                if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(e.Sha256))
                    throw new InvalidDataException("Workspace blob hash mismatch.");
                count++;
            }
            token.ThrowIfCancellationRequested();Directory.Move(stage,destination);
            return new(destination,count,size,"CONTENT_ONLY",false);
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }

    internal static void ValidatePath(string path)
    {
        if(path=="/")return;
        if(!path.StartsWith('/')||path.Length>4096)throw new InvalidDataException("Invalid workspace path.");
        foreach(var part in path[1..].Split('/'))
        {
            if(part.Length is <1 or >128||part is "." or ".."||part.EndsWith('.')||
                !part.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.'))
                throw new NotSupportedException("Host-incompatible path: "+path);
            var stem=part.Split('.')[0].ToUpperInvariant();
            if(stem is "CON" or "PRN" or "AUX" or "NUL"||
                (stem.Length==4&&(stem.StartsWith("COM")||stem.StartsWith("LPT"))&&char.IsAsciiDigit(stem[3])))
                throw new NotSupportedException("Reserved host path: "+path);
        }
    }
    private static string NewDestination(string path)
    {
        return PipelinePaths.NewDirectory(path);
    }
    internal static void Ordinary(string path)
    {
        if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new InvalidDataException("Expected ordinary file.");
        for(var d=Directory.GetParent(Path.GetFullPath(path));d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked input directory.");
    }
}
