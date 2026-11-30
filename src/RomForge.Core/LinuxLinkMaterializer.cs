using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;
public sealed record LinkMaterializationResult(string Directory,int RegularFiles,int Hardlinks,int Symlinks,long ContentBytes,
    string Status,bool MetadataApplied);

/// <summary>Opt-in Linux/Windows content tree, restricted to internal relative symlinks.
/// No ownership, security attributes or special-node creation.</summary>
public static class LinuxLinkMaterializer
{
    [DllImport("libc",EntryPoint="link",SetLastError=true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)]string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)]string newPath);

    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsHardLink(string newPath,string existingPath,IntPtr reserved);

    public static LinkMaterializationResult Materialize(string workspace,string output,long maxBytes,CancellationToken token=default)
    {
        if(!OperatingSystem.IsLinux()&&!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("Linux or Windows filesystem required for link restoration.");
        if(maxBytes<0)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        workspace=Path.GetFullPath(workspace);output=PipelinePaths.NewDirectory(output,workspace);
        string manifestFile=Path.Combine(workspace,"workspace.json");
        string manifestHash=PipelinePaths.Hash(manifestFile,token);
        var manifest=ImageWorkspace.ReadManifest(workspace);
        if(!manifest.TraversalComplete)throw new InvalidDataException("Incomplete workspace.");
        var map=new Dictionary<string,WorkspaceEntry>(StringComparer.Ordinal);
        var inodeGroups=new Dictionary<ulong,WorkspaceEntry>();
        var blobNames=new HashSet<string>(StringComparer.Ordinal);
        var targets=new Dictionary<string,string>(StringComparer.Ordinal);
        long bytes=0;
        foreach(var e in manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            ImageWorkspace.ValidatePath(e.Path);
            if(!map.TryAdd(e.Path,e)||e.Node==null)throw new InvalidDataException("Duplicate path or missing node.");
            if(inodeGroups.TryGetValue(e.Node.Id,out var first))
            {
                if(e.Node.Type!=0x8000||first.Node.Type!=0x8000||
                    first.Node.Mode!=e.Node.Mode||first.Node.Uid!=e.Node.Uid||first.Node.Gid!=e.Node.Gid||
                    first.Node.Size!=e.Node.Size||!string.Equals(first.Sha256,e.Sha256,StringComparison.OrdinalIgnoreCase)||
                    first.XattrStatus!=e.XattrStatus||!EqualAttrs(first.Xattrs,e.Xattrs))
                    throw new NotSupportedException("Unsupported or inconsistent inode alias.");
            }
            else inodeGroups.Add(e.Node.Id,e);
            if(e.Node.Type==0x4000&&e.ContentStatus=="directory")continue;
            if(e.Node.Type==0x8000&&e.ContentStatus=="exported"&&e.Blob!=null&&e.Sha256!=null)
            {
                if(e.Blob.Length!=12||!e.Blob.EndsWith(".bin",StringComparison.Ordinal)||
                    !e.Blob[..8].All(char.IsAsciiDigit)||!blobNames.Add(e.Blob))
                    throw new InvalidDataException("Invalid blob ID.");
                _=SuperBuildRecipe.Digest(e.Sha256);
            }
            else if(e.Node.Type==0xa000&&e.ContentStatus=="link-recorded"&&e.LinkBase64!=null&&e.Sha256!=null)
            {
                byte[] raw=Convert.FromBase64String(e.LinkBase64);
                if(raw.Length is <1 or >4096||(ulong)raw.Length!=e.Node.Size||
                    Convert.ToHexStringLower(SHA256.HashData(raw))!=SuperBuildRecipe.Digest(e.Sha256))
                    throw new InvalidDataException("Invalid symbolic link evidence.");
                string target=new UTF8Encoding(false,true).GetString(raw);
                if(target.StartsWith('/')||target.Contains('\\')||target.Any(char.IsControl))
                    throw new NotSupportedException("Only relative internal symbolic links are materialized.");
                targets.Add(e.Path,target);
            }
            else throw new NotSupportedException("Unsupported or incomplete node.");
            if(e.Node.Size>(ulong)(maxBytes-bytes))throw new InvalidDataException("Content budget exceeded.");
            bytes+=(long)e.Node.Size;
        }
        if(!map.TryGetValue("/",out var root)||root.Node.Type!=0x4000)throw new InvalidDataException("Missing root directory.");
        foreach(var e in map.Values.Where(e=>e.Path!="/"))
        {
            int i=e.Path.LastIndexOf('/');string parent=i==0?"/":e.Path[..i];
            if(!map.TryGetValue(parent,out var p)||p.Node.Type!=0x4000)throw new InvalidDataException("Missing ordinary parent directory.");
        }
        if(OperatingSystem.IsWindows()&&map.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=map.Count)
            throw new NotSupportedException("Case-colliding paths cannot be restored on Windows.");
        var directoryLinks=new HashSet<string>(StringComparer.Ordinal);
        // Never resolve links through the host or through another archive link.
        // Allow ".." only when the lexical walk stays inside the materialized tree.
        foreach(var (path,target) in targets)
        {
            var components=path.Split('/',StringSplitOptions.RemoveEmptyEntries).SkipLast(1).ToList();
            string[] segments=target.Split('/');
            for(int i=0;i<segments.Length;i++)
            {
                string part=segments[i];
                if(part=="."||part=="..")
                {
                    if(part=="..")
                    {
                        if(components.Count==0)throw new NotSupportedException("Link escapes workspace.");
                        components.RemoveAt(components.Count-1);
                    }
                    continue;
                }
                if(part.Length==0)throw new NotSupportedException("Empty link path component.");
                components.Add(part);string current="/"+string.Join("/",components);
                if(!map.TryGetValue(current,out var node)||node.Node.Type==0xa000||
                    (i<segments.Length-1&&node.Node.Type!=0x4000))
                    throw new NotSupportedException("Dangling, chained or non-directory link target.");
            }
            string final="/"+string.Join("/",components);
            if(!map.TryGetValue(final,out var found)||found.Node.Type is not (0x4000 or 0x8000))
                throw new NotSupportedException("Unsupported symbolic link target.");
            if(found.Node.Type==0x4000)directoryLinks.Add(path);
        }
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(stage);
        try
        {
            string Host(string path)=>path=="/"?stage:Path.Combine(stage,path[1..]);
            foreach(var e in map.Values.Where(e=>e.Node.Type==0x4000).OrderBy(e=>e.Path.Length))
                Directory.CreateDirectory(Host(e.Path));
            var written=new Dictionary<ulong,string>();int files=0,hard=0;
            foreach(var e in map.Values.Where(e=>e.Node.Type==0x8000).OrderBy(e=>e.Path,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                string blob=Path.Combine(workspace,"blobs",e.Blob!);
                string dest=Host(e.Path);
                if(written.TryGetValue(e.Node.Id,out var prior))
                {
                    if((ulong)new FileInfo(blob).Length!=e.Node.Size||
                        PipelinePaths.Hash(blob,token)!=SuperBuildRecipe.Digest(e.Sha256))
                        throw new InvalidDataException("Alias blob mismatch.");
                    if(OperatingSystem.IsWindows()? !WindowsHardLink(dest,prior,IntPtr.Zero):Link(prior,dest)!=0)
                        throw new IOException("Hardlink creation failed: "+Marshal.GetLastPInvokeError());
                    hard++;
                }
                else
                {
                    PipelinePaths.Copy(blob,dest,(long)e.Node.Size,e.Sha256!,token);
                    written.Add(e.Node.Id,dest);files++;
                }
            }
            // Create symlinks only after every ordinary file and directory is complete.
            foreach(var (path,target) in targets)
            {
                token.ThrowIfCancellationRequested();
                if(OperatingSystem.IsWindows()&&directoryLinks.Contains(path))Directory.CreateSymbolicLink(Host(path),target);
                else File.CreateSymbolicLink(Host(path),target);
            }
            if(PipelinePaths.Hash(manifestFile,token)!=manifestHash)throw new InvalidDataException("Manifest changed.");
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);
            return new(output,files,hard,targets.Count,bytes,"CONTENT_AND_OBSERVED_LINKS_ONLY",false);
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
    private static bool EqualAttrs(IReadOnlyList<WorkspaceXattr>? a,IReadOnlyList<WorkspaceXattr>? b)
    {
        if(a==null||b==null)return a==null&&b==null;
        return a.OrderBy(x=>x.NamespaceIndex).ThenBy(x=>x.NameHex,StringComparer.Ordinal)
            .SequenceEqual(b.OrderBy(x=>x.NamespaceIndex).ThenBy(x=>x.NameHex,StringComparer.Ordinal));
    }
}
