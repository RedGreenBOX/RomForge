using System.IO.Compression;
using System.Security.Cryptography;

namespace RomForge.Core;

public sealed record XiaomiFirmwareBundle(XiaomiFirmwareRequirement Requirement,XiaomiFirmwareDownload Download);
public sealed record StagedFirmwareFile(string File,long Bytes,string Sha256);
public sealed record StagedFirmwarePackage(XiaomiFirmwareRequirement Requirement,string ArchiveSha256,
    bool TrustedSha256Matched,long Bytes,IReadOnlyList<StagedFirmwareFile> Files,bool FlashApproved=false,XiaomiFirmwareEvidence? Evidence=null);

/// <summary>Copies firmware payload files into an isolated review directory. Never executes archive scripts.</summary>
public static class XiaomiFirmwareArchive
{
    private const int MaxEntries=4096;
    public static XiaomiFirmwareRequirement RequireStock(PortAnalysis analysis)
    {
        var stock=analysis.Sources.Single(s=>s.Role=="stock");
        var requirement=XiaomiFirmwareMetadata.Read(stock.Properties??throw new InvalidDataException("Stock build.prop unavailable."));
        if(!requirement.Codename.Equals(analysis.Profile.Codename,StringComparison.Ordinal))
            throw new InvalidDataException("Firmware codename differs from project profile.");
        return requirement;
    }
    public static async Task<StagedFirmwarePackage> StageAsync(XiaomiFirmwareBundle bundle,string destination,long maxBytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(maxBytes<=0)throw new InvalidDataException("No remaining project space for firmware.");
        if(bundle.Requirement.ExactVersion!=bundle.Download.Version||bundle.Download.FlashApproved)
            throw new InvalidDataException("Firmware bundle does not match the requirement.");
        string expected=SuperBuildRecipe.Digest(bundle.Download.Sha256);
        ImageWorkspace.Ordinary(bundle.Download.Path);
        destination=PipelinePaths.NewDirectory(destination);
        string parent=Path.GetDirectoryName(destination)??throw new IOException("Missing firmware output parent.");
        if(!Directory.Exists(parent))throw new DirectoryNotFoundException(parent);
        string staging=Path.Combine(parent,".firmware-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await using var input=new FileStream(bundle.Download.Path,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,true);
            if(input.Length!=bundle.Download.Bytes||input.Length<=0||input.Length>4L*1024*1024*1024)
                throw new InvalidDataException("Firmware archive length changed.");
            if(Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token))!=expected)
                throw new InvalidDataException("Firmware archive changed after download.");
            input.Position=0;
            using var zip=new ZipArchive(input,ZipArchiveMode.Read,true);
            if(zip.Entries.Count>MaxEntries)throw new InvalidDataException("Firmware archive entry limit exceeded.");
            var evidence=XiaomiFirmwareEvidenceReader.Read(zip,bundle.Requirement,token);
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files=new List<StagedFirmwareFile>();
            byte[] buffer=new byte[128*1024];long total=0;
            foreach(var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if(!entry.FullName.StartsWith("firmware-update/",StringComparison.Ordinal)||entry.FullName=="firmware-update/")continue;
                string name=entry.FullName["firmware-update/".Length..];
                string stem=name.Split('.')[0].ToUpperInvariant();
                int mode=(entry.ExternalAttributes>>16)&0xf000;
                if(name.Length is <1 or >128||name.StartsWith('.')||name.EndsWith('.')||
                    !name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.')||
                    stem is "CON" or "PRN" or "AUX" or "NUL"||
                    (stem.Length==4&&(stem.StartsWith("COM")||stem.StartsWith("LPT"))&&char.IsAsciiDigit(stem[3]))||
                    (mode!=0&&mode!=0x8000)||(entry.ExternalAttributes&0x410)!=0||!names.Add(name))
                    throw new InvalidDataException("Unsafe, linked or duplicate firmware entry: "+entry.FullName);
                if(entry.Length<=0||entry.Length>maxBytes-total)throw new InvalidDataException("Firmware extraction budget exceeded.");
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                uint crc=uint.MaxValue;
                await using(var source=entry.Open())
                await using(var output=new FileStream(Path.Combine(staging,name),FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,true))
                {
                    long remaining=entry.Length;
                    while(remaining>0)
                    {
                        int n=(int)Math.Min(buffer.Length,remaining);
                        await source.ReadExactlyAsync(buffer.AsMemory(0,n),token);
                        hash.AppendData(buffer,0,n);crc=SparseConverter.UpdateCrc(crc,buffer.AsSpan(0,n));
                        await output.WriteAsync(buffer.AsMemory(0,n),token);remaining-=n;
                    }
                    if(await source.ReadAsync(buffer.AsMemory(0,1),token)!=0||~crc!=entry.Crc32)
                        throw new InvalidDataException("Firmware ZIP entry CRC or length mismatch.");
                    await output.FlushAsync(token);
                }
                total+=entry.Length;
                files.Add(new("firmware/"+name,entry.Length,Convert.ToHexStringLower(hash.GetHashAndReset())));
            }
            if(files.Count==0)throw new InvalidDataException("No firmware payload files.");
            input.Position=0;
            if(Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token))!=expected)
                throw new InvalidDataException("Firmware archive changed during extraction.");
            token.ThrowIfCancellationRequested();
            Directory.Move(staging,destination);
            return new(bundle.Requirement,expected,bundle.Download.TrustedSha256Matched,total,files.AsReadOnly(),Evidence:evidence);
        }
        finally{if(Directory.Exists(staging))Directory.Delete(staging,true);}
    }
}
