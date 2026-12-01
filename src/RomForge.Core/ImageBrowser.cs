using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;
public sealed record ImageDirectoryView(string Path,IReadOnlyList<VirtualNode> Children);
public sealed record ImageNodeView(VirtualNode Node,IReadOnlyList<WorkspaceXattr>? Xattrs,string? AttributeError,
    string? Text,string? HexPrefix,string? Sha256,string? LinkBase64,string ContentStatus);
public sealed record ImageFileExport(string Output,long Bytes,string Sha256);

/// <summary>Read-only image navigation; caller selects an exact virtual path, never a host extraction path.</summary>
public static class ImageBrowser
{
    public static ImageDirectoryView List(string image,string path,CancellationToken token=default)
    {using var session=new ImageBrowserSession(image,token);return session.List(path,token);}
    public static ImageNodeView Inspect(string image,string path,CancellationToken token=default)
    {using var session=new ImageBrowserSession(image,token);return session.Inspect(path,token);}
    public static ImageFileExport Extract(string image,string path,string output,long maxBytes,CancellationToken token=default)
    {using var session=new ImageBrowserSession(image,token);return session.Extract(path,output,maxBytes,token);}
}

/// <summary>One read-only image session; source must remain unchanged, calls must be sequential.
/// Owns the open file and validated sparse index. Reopen to refresh evidence.</summary>
public sealed class ImageBrowserSession:IDisposable
{
    private readonly Stream input;
    private readonly VirtualImageReader fs;
    private readonly long sourceBytes;
    private readonly DateTime sourceWriteTime;
    private bool disposed;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    public string ImagePath{get;}
    public ImageBrowserSession(string image,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ImagePath=Path.GetFullPath(image);
        var info=new FileInfo(ImagePath);
        sourceBytes=info.Length;sourceWriteTime=info.LastWriteTimeUtc;
        input=FileSystemImage.OpenRead(ImagePath,token);
        try
        {
            fs=new VirtualImageReader(input);
            CheckSource(token);
        }
        catch{input.Dispose();throw;}
    }
    private void CheckSource(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(ImagePath);
        var info=new FileInfo(ImagePath);
        if(info.Length!=sourceBytes||info.LastWriteTimeUtc!=sourceWriteTime)
            throw new InvalidDataException("Image changed; close and reopen it.");
        if(input is SparseImageStream sparse)sparse.SetReadCancellation(token);
    }
    public ImageDirectoryView List(string path,CancellationToken token=default)
    {
        CheckSource(token);
        var node=fs.Find(path,token)??throw new FileNotFoundException(path);
        var children=fs.List(node,token).OrderByDescending(n=>n.Type==0x4000).ThenBy(n=>n.Name,StringComparer.Ordinal).ToArray();
        CheckSource(token);
        return new(path,Array.AsReadOnly(children));
    }
    public ImageNodeView Inspect(string path,CancellationToken token=default)
    {
        CheckSource(token);
        var node=fs.Find(path,token)??throw new FileNotFoundException(path);
        IReadOnlyList<WorkspaceXattr>? attrs=null;string? attrError=null;
        try{attrs=fs.ReadXattrs(node);}catch(NotSupportedException e){attrError=e.Message;}
        string? text=null,hex=null,hash=null,link=null;string status="metadata-only";
        try
        {
            if(node.Type==0xa000)
            {
                byte[] raw=fs.ReadLink(node,token);link=Convert.ToBase64String(raw);
                hash=Convert.ToHexStringLower(SHA256.HashData(raw));status="link-recorded";
            }
            else if(node.Type==0x8000&&node.Size<=1024*1024)
            {
                byte[] raw=new byte[(int)node.Size];
                using(var data=new MemoryStream(raw,true))
                {
                    data.SetLength(0);fs.CopyFile(node,data,1024*1024,token);
                    if((ulong)data.Length!=node.Size)throw new InvalidDataException("File length mismatch.");
                }
                hash=Convert.ToHexStringLower(SHA256.HashData(raw));hex=Convert.ToHexStringLower(raw.AsSpan(0,Math.Min(raw.Length,256)));
                try{string decoded=StrictUtf8.GetString(raw);if(!decoded.Contains('\0'))text=decoded;}
                catch(DecoderFallbackException){}
                status="read";
            }
            else if(node.Type==0x8000)status="preview-size-limit";
        }
        catch(NotSupportedException e){status="unsupported: "+e.Message;}
        CheckSource(token);
        return new(node,attrs,attrError,text,hex,hash,link,status);
    }
    public ImageFileExport Extract(string path,string output,long maxBytes,CancellationToken token=default)
    {
        CheckSource(token);
        var node=fs.Find(path,token)??throw new FileNotFoundException(path);
        if(node.Type!=0x8000||maxBytes<0||node.Size>(ulong)maxBytes)throw new InvalidDataException("Regular file within output limit required.");
        output=Path.GetFullPath(output);if(Path.Exists(output))throw new IOException("Destination exists.");
        string parent=Path.GetDirectoryName(output)??throw new IOException("Missing destination parent.");
        _=PipelinePaths.NewDirectory(output);
        string stage=Path.Combine(parent,".romforge-file-"+Guid.NewGuid().ToString("N"));bool created=false;
        try
        {
            using var hash=SHA256.Create();
            using(var dest=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536))
            {
                created=true;
                using(var sink=new CryptoStream(dest,hash,CryptoStreamMode.Write,leaveOpen:true))
                {
                    fs.CopyFile(node,sink,maxBytes,token);
                    sink.FlushFinalBlock();
                }
                if((ulong)dest.Length!=node.Size)throw new InvalidDataException("File length mismatch.");
                dest.Flush(true);
            }
            string sha=Convert.ToHexStringLower(hash.Hash!);
            CheckSource(token);File.Move(stage,output,false);created=false;
            return new(output,(long)node.Size,sha);
        }
        finally{if(created)File.Delete(stage);}
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;input.Dispose();
    }
}
