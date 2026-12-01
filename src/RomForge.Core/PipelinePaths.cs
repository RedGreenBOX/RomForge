using System.Buffers;
using System.Security.Cryptography;
namespace RomForge.Core;

internal static class PipelinePaths
{
    internal static string NewDirectory(string output,params string[] inputs)
    {
        output=Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if(Path.Exists(output))throw new IOException("Output exists.");
        var parent=Directory.GetParent(output)??throw new IOException("Missing output parent.");
        if(!parent.Exists)throw new DirectoryNotFoundException(parent.FullName);
        for(var d=parent;d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked output directory.");
        foreach(string input in inputs)
        {
            string rel=Path.GetRelativePath(Path.GetFullPath(input),output);
            if(!Path.IsPathRooted(rel)&&rel!=".."&&!rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Output must be outside input workspace.");
        }
        return output;
    }
    internal static string Hash(string file,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(file);
        using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        return HashStream(input,token);
    }
    internal static string HashStream(Stream input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int limit=BinaryImageIO.TransferBufferSize;
        int size=input.CanSeek?(int)Math.Clamp(input.Length-input.Position,1,limit):limit;
        byte[] buffer=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int n;
            while((n=input.Read(buffer,0,size))!=0){token.ThrowIfCancellationRequested();h.AppendData(buffer,0,n);}
            token.ThrowIfCancellationRequested();
            return Convert.ToHexStringLower(h.GetHashAndReset());
        }
        finally{ArrayPool<byte>.Shared.Return(buffer);}
    }
    internal static void Copy(string source,string dest,long bytes,string expected,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(source);
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
        if(input.Length!=bytes||bytes<0)throw new InvalidDataException("Input size mismatch.");
        string digest=SuperBuildRecipe.Digest(expected);
        int size=(int)Math.Clamp(bytes,1,BinaryImageIO.TransferBufferSize);
        byte[] buffer=ArrayPool<byte>.Shared.Rent(size);
        bool created=false,complete=false;
        try
        {
            using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.SequentialScan))
            {
                created=true;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                BinaryImageIO.CopyExactly(input,output,(ulong)bytes,buffer.AsSpan(0,size),token,hash);
                if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=digest)
                    throw new InvalidDataException("Input digest mismatch.");
                token.ThrowIfCancellationRequested();output.Flush(true);
            }
            token.ThrowIfCancellationRequested();complete=true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if(created&&!complete)File.Delete(dest);
        }
    }
}
