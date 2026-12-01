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
    {
        ImageWorkspace.Ordinary(image);using var f=File.OpenRead(image);
        var fs=new VirtualImageReader(f);var node=fs.Find(path,token)??throw new FileNotFoundException(path);
        return new(path,fs.List(node,token).OrderByDescending(n=>n.Type==0x4000).ThenBy(n=>n.Name,StringComparer.Ordinal).ToArray());
    }
    public static ImageNodeView Inspect(string image,string path,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(image);using var f=File.OpenRead(image);
        var fs=new VirtualImageReader(f);var node=fs.Find(path,token)??throw new FileNotFoundException(path);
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
                using var data=new MemoryStream();fs.CopyFile(node,data,1024*1024,token);
                byte[] raw=data.ToArray();if((ulong)raw.Length!=node.Size)throw new InvalidDataException("File length mismatch.");
                hash=Convert.ToHexStringLower(SHA256.HashData(raw));hex=Convert.ToHexStringLower(raw.AsSpan(0,Math.Min(raw.Length,256)));
                try{string decoded=new UTF8Encoding(false,true).GetString(raw);if(!decoded.Contains('\0'))text=decoded;}
                catch(DecoderFallbackException){}
                status="read";
            }
            else if(node.Type==0x8000)status="preview-size-limit";
        }
        catch(NotSupportedException e){status="unsupported: "+e.Message;}
        return new(node,attrs,attrError,text,hex,hash,link,status);
    }
    public static ImageFileExport Extract(string image,string path,string output,long maxBytes,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(image);using var f=File.OpenRead(image);
        var fs=new VirtualImageReader(f);var node=fs.Find(path,token)??throw new FileNotFoundException(path);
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
            token.ThrowIfCancellationRequested();File.Move(stage,output,false);created=false;
            return new(output,(long)node.Size,sha);
        }
        finally{if(created)File.Delete(stage);}
    }
}
