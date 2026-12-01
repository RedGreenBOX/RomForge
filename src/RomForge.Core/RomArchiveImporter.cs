using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace RomForge.Core;

public sealed record ImportedRomFile(string ArchivePath,string FileName,long Bytes,string Sha256,ImageKind Kind);
public sealed record RomImportResult(string Directory,IReadOnlyList<ImportedRomFile> Files);

/// <summary>Imports image files and OTA payloads into a fresh transaction directory. Never executes archive contents.</summary>
public static class RomArchiveImporter
{
    private const int MaxEntries=100_000;
    private const int MaxImages=4096;
    public static async Task<RomImportResult> ImportAsync(string source,string destination,long maxOutputBytes,
        CancellationToken token=default)
    {
        if(maxOutputBytes<=0)throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        token.ThrowIfCancellationRequested();
        ImageWorkspace.Ordinary(source);
        destination=PipelinePaths.NewDirectory(destination);
        string parent=Directory.GetParent(destination)?.FullName??throw new IOException("Missing output parent.");
        if(!Directory.Exists(parent))throw new DirectoryNotFoundException(parent);
        string staging=Path.Combine(parent,".romforge-import-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var files=new List<ImportedRomFile>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;
        const int bufferSize=1024*1024;
        byte[]? rented=null;
        bool published=false;
        try
        {
            token.ThrowIfCancellationRequested();
            var buffer=rented=ArrayPool<byte>.Shared.Rent(bufferSize);
            await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
            byte[] prefix=new byte[12288];
            int n=await input.ReadAtLeastAsync(prefix.AsMemory(),prefix.Length,false,token);
            ImageKind kind=ImageProbe.Identify(prefix.AsSpan(0,n));
            input.Position=0;
            async Task Add(string original,Stream stream,long size,uint? expectedCrc=null)
            {
                token.ThrowIfCancellationRequested();
                string name=SafeImageName(original);
                if(!names.Add(name)||files.Count>=MaxImages)throw new InvalidDataException("Duplicate or excessive image entries.");
                if(size<=0||size>maxOutputBytes-total)throw new InvalidDataException("Import size limit exceeded or empty image.");
                string path=Path.Combine(staging,name);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long remaining=size;uint crc=uint.MaxValue;
                ImageKind imageKind=ImageKind.Unknown;
                bool identified=false;
                await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
                {
                    while(remaining>0)
                    {
                        int take=(int)Math.Min(bufferSize,remaining);
                        await stream.ReadExactlyAsync(buffer.AsMemory(0,take),token);
                        if(!identified)
                        {
                            imageKind=ImageProbe.Identify(buffer.AsSpan(0,Math.Min(take,12288)));
                            identified=true;
                        }
                        hash.AppendData(buffer,0,take);
                        if(expectedCrc.HasValue)crc=SparseConverter.UpdateCrc(crc,buffer.AsSpan(0,take));
                        await output.WriteAsync(buffer.AsMemory(0,take),token);remaining-=take;
                    }
                    if(await stream.ReadAsync(buffer.AsMemory(0,1),token)!=0)throw new InvalidDataException("Entry exceeds declared size.");
                    await output.FlushAsync(token);
                }
                if(expectedCrc.HasValue&&expectedCrc.Value!=~crc)throw new InvalidDataException("ZIP entry CRC32 mismatch.");
                if(name.Equals("payload.bin",StringComparison.OrdinalIgnoreCase)&&imageKind!=ImageKind.Payload)
                    throw new InvalidDataException("Invalid payload.bin signature.");
                total+=size;
                files.Add(new(original,name,size,Convert.ToHexStringLower(hash.GetHashAndReset()),imageKind));
            }
            if(kind==ImageKind.Zip)
            {
                using var zip=new ZipArchive(input,ZipArchiveMode.Read,true);
                if(zip.Entries.Count>MaxEntries)throw new InvalidDataException("Archive entry limit exceeded.");
                foreach(var e in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if(!IsCandidate(e.FullName))continue;
                    int mode=(e.ExternalAttributes>>16)&0xf000;
                    if((mode!=0&&mode!=0x8000)||(e.ExternalAttributes&0x410)!=0)
                        throw new InvalidDataException("Non-regular image entry.");
                    await using var entry=e.Open();await Add(e.FullName,entry,e.Length,e.Crc32);
                }
            }
            else if(kind==ImageKind.Gzip||Path.GetExtension(source).Equals(".tar",StringComparison.OrdinalIgnoreCase))
            {
                using Stream decoded=kind==ImageKind.Gzip?new GZipStream(input,CompressionMode.Decompress,true):input;
                // Limit total decompressed TAR traffic, including unselected entries and headers.
                long overhead=Math.Min(maxOutputBytes,64L*1024*1024);
                long scanLimit=maxOutputBytes>long.MaxValue-overhead?long.MaxValue:maxOutputBytes+overhead;
                using var bounded=new BoundedReadStream(decoded,scanLimit);
                using var tar=new TarReader(bounded,leaveOpen:true);
                int count=0;
                TarEntry? entry;
                while((entry=await tar.GetNextEntryAsync(copyData:false,cancellationToken:token))!=null)
                {
                    if(++count>MaxEntries)throw new InvalidDataException("Archive entry limit exceeded.");
                    if(!IsCandidate(entry.Name))continue;
                    if(entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)||entry.DataStream==null)
                        throw new InvalidDataException("Non-regular TAR image entry.");
                    await Add(entry.Name,entry.DataStream,entry.Length);
                }
                // Validate trailing decompressed bytes and finish the gzip stream.
                // TAR padding is zero; hidden concatenated archives are not imported.
                int tail;
                while((tail=await bounded.ReadAsync(buffer.AsMemory(0,bufferSize),token))!=0)
                    if(buffer.AsSpan(0,tail).IndexOfAnyExcept((byte)0)>=0)
                        throw new InvalidDataException("Unexpected nonzero TAR trailing data.");
            }
            else if(kind==ImageKind.Payload)
                await Add("payload.bin",input,input.Length);
            else if(Path.GetExtension(source).Equals(".img",StringComparison.OrdinalIgnoreCase))
                await Add(Path.GetFileName(source),input,input.Length);
            else throw new NotSupportedException("Unsupported ROM container.");
            if(files.Count==0)throw new InvalidDataException("No supported image or payload entries.");
            await using(var report=new FileStream(Path.Combine(staging,"import.json"),FileMode.CreateNew,FileAccess.Write))
                await JsonSerializer.SerializeAsync(report,new {schemaVersion=1,files},
                    new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true},token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging,destination);published=true;
            return new(destination,files.AsReadOnly());
        }
        finally{if(rented!=null)ArrayPool<byte>.Shared.Return(rented);if(!published&&Directory.Exists(staging))Directory.Delete(staging,true);}
    }
    private static bool IsCandidate(string path)
    {
        ReadOnlySpan<char> name=path.AsSpan(path.LastIndexOf('/')+1);
        return name.Equals("payload.bin".AsSpan(),StringComparison.OrdinalIgnoreCase)||name.EndsWith(".img".AsSpan(),StringComparison.OrdinalIgnoreCase);
    }
    private static string SafeImageName(string path)
    {
        if(path.Length>4096)throw new InvalidDataException("Archive path length limit exceeded.");
        while(path.StartsWith("./",StringComparison.Ordinal))path=path[2..];
        var parts=path.Split('/');
        if(parts.Any(p=>p.Length==0||p=="."||p==".."||p.Contains('\\')||p.Contains(':')||p.Any(char.IsControl)))
            throw new InvalidDataException("Unsafe archive path.");
        var name=parts[^1];
        if(name.Length>128||!name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.')||name.StartsWith('.')||!IsCandidate(name))
            throw new InvalidDataException("Unsupported image filename.");
        string stem=name.Split('.')[0].ToUpperInvariant();
        if(stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length==4&&(stem.StartsWith("COM")||stem.StartsWith("LPT"))&&char.IsAsciiDigit(stem[3])))
            throw new InvalidDataException("Reserved image filename.");
        return name;
    }

    // Non-seekable view forces TAR reader to consume skipped bytes through the limit.
    private sealed class BoundedReadStream(Stream inner,long limit):Stream
    {
        private long remaining=limit;
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> buffer)
        {
            if(buffer.Length==0)return 0;
            if(remaining==0){if(inner.ReadByte()==-1)return 0;throw new InvalidDataException("TAR scan limit exceeded.");}
            int n=inner.Read(buffer[..(int)Math.Min(buffer.Length,remaining)]);remaining-=n;return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            if(buffer.Length==0)return 0;
            if(remaining==0)
            {if(await inner.ReadAsync(buffer[..1],cancellationToken)==0)return 0;throw new InvalidDataException("TAR scan limit exceeded.");}
            int n=await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length,remaining)],cancellationToken);remaining-=n;return n;
        }
        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken)=>
            ReadAsync(buffer.AsMemory(offset,count),cancellationToken).AsTask();
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}
