namespace RomForge.Core;

/// <summary>Open a stable, read-only RAW or verified sparse filesystem image.
/// The caller owns the returned stream. Sparse expansion is virtual and bounded.</summary>
public static class FileSystemImage
{
    public const long DefaultMaxSparseBytes=1024L*1024*1024*1024;

    public static Stream OpenRead(string path,CancellationToken token=default,long maxSparseBytes=DefaultMaxSparseBytes)
    {
        token.ThrowIfCancellationRequested();
        if(maxSparseBytes<=0)throw new ArgumentOutOfRangeException(nameof(maxSparseBytes));
        ImageWorkspace.Ordinary(path);
        var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.RandomAccess);
        Stream? view=null;
        try
        {
            Span<byte> header=stackalloc byte[4];
            int count=source.ReadAtLeast(header,4,false);
            source.Position=0;
            if(ImageProbe.Identify(header[..count])!=ImageKind.Sparse)return source;
            view=SparseImageStream.Open(source,maxSparseBytes,token,leaveOpen:false);
            // Reject non-filesystem sparse containers at this boundary.
            _=FileSystemInspector.Read(view);
            view.Position=0;
            return view;
        }
        catch{view?.Dispose();source.Dispose();throw;}
    }
}
