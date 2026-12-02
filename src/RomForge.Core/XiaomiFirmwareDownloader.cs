using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record XiaomiFirmwareDelivery(Uri DownloadUrl,string Md5);
public sealed record XiaomiFirmwareDownload(string Path,long Bytes,string Md5,string Sha256,string Version,bool CacheHit,bool TrustedSha256Matched,bool FlashApproved=false);
public static class XiaomiFirmwareDownloader
{
    private const long MaxBytes=4L*1024*1024*1024;
    private static readonly Uri Origin=new("https://xmfirmwareupdater.com/");
    private static readonly Regex Link=new("""\bhref\s*=\s*["'](?<url>(?:https://xmfirmwareupdater\.com)?/go/[A-Za-z0-9_-]{1,128}/?)["']""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    private static readonly Regex Digest=new(@"\b[0-9a-fA-F]{32}\b",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    public static XiaomiFirmwareDelivery ParseDelivery(string html)
    {
        if(html.Length>8*1024*1024)throw new InvalidDataException("Detail page too large.");
        var links=Link.Matches(html).Select(m=>new Uri(Origin,m.Groups["url"].Value)).Distinct().ToArray();
        var hashes=Digest.Matches(html).Select(m=>m.Value.ToLowerInvariant()).Distinct().ToArray();
        if(links.Length!=1||hashes.Length!=1)throw new InvalidDataException("Missing or ambiguous firmware link or MD5.");
        return new(links[0],hashes[0]);
    }
    public static async Task<XiaomiFirmwareDownload> DownloadAsync(string codename,string region,int android,string version,
        string cacheDirectory,string? trustedSha256=null,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(version))throw new ArgumentException("Exact firmware version required.");
        string? pin=string.IsNullOrWhiteSpace(trustedSha256)?null:trustedSha256.Trim().ToLowerInvariant();
        if(pin!=null&&(pin.Length!=64||!pin.All(char.IsAsciiHexDigit)))throw new ArgumentException("Invalid trusted SHA-256.");
        var result=await XiaomiFirmwareCatalog.SearchAsync(codename,region,android,version,token).ConfigureAwait(false);
        var candidate=result.Suggested??throw new InvalidDataException("No unambiguous exact firmware match.");
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.None};
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RomForge/1.0");
        var delivery=ParseDelivery(await XiaomiFirmwareCatalog.ReadPageAsync(http,candidate.DetailsUrl,token).ConfigureAwait(false));
        string cache=Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(cache);
        string path=Path.Combine(cache,candidate.Codename+"-"+candidate.Version+"-"+delivery.Md5+".zip");
        if(File.Exists(path))return await VerifyAsync(path,delivery.Md5,pin,candidate.Version,true,token).ConfigureAwait(false);
        string temp=Path.Combine(cache,".fw-"+Guid.NewGuid().ToString("N")+".part");
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            using var response=await OpenDownloadAsync(http,delivery.DownloadUrl,timeout.Token).ConfigureAwait(false);
            if(response.Content.Headers.ContentType?.MediaType?.Contains("html",StringComparison.OrdinalIgnoreCase)==true)
                throw new InvalidDataException("Firmware host returned a landing page rather than a ZIP.");
            if(response.Content.Headers.ContentLength is >MaxBytes or 0)throw new InvalidDataException("Invalid firmware length.");
            using(var input=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,128*1024,true))
            {
                byte[] buffer=new byte[128*1024];long total=0;int count;
                while((count=await input.ReadAsync(buffer.AsMemory(),timeout.Token).ConfigureAwait(false))!=0)
                {
                    total+=count;if(total>MaxBytes)throw new InvalidDataException("Firmware size limit exceeded.");
                    await output.WriteAsync(buffer.AsMemory(0,count),timeout.Token).ConfigureAwait(false);
                }
                if(response.Content.Headers.ContentLength is long length&&length!=total)throw new InvalidDataException("Incomplete transfer.");
            }
            var verified=await VerifyAsync(temp,delivery.Md5,pin,candidate.Version,false,timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp,path,false);
            return verified with{Path=path};
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private static async Task<HttpResponseMessage> OpenDownloadAsync(HttpClient http,Uri url,CancellationToken token)
    {
        for(int hops=0;hops<6;hops++)
        {
            if(url.Scheme!="https"||!url.IsDefaultPort||url.UserInfo.Length!=0||url.Host is not ("xmfirmwareupdater.com" or "xmfwdl.com"))
                throw new InvalidDataException("Firmware redirect host is not allowlisted: "+url.Host);
            var response=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                using(response){url=new Uri(url,response.Headers.Location??throw new InvalidDataException("Missing redirect location."));}
                continue;
            }
            if(response.StatusCode!=HttpStatusCode.OK){response.Dispose();throw new HttpRequestException("Firmware host did not return HTTP 200.");}
            return response;
        }
        throw new InvalidDataException("Firmware redirect limit exceeded.");
    }
    public static async Task<XiaomiFirmwareDownload> VerifyAsync(string path,string expectedMd5,string? trustedSha256,string version,bool cacheHit,CancellationToken token=default)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,true);
        if(input.Length==0||input.Length>MaxBytes)throw new InvalidDataException("Invalid firmware archive length.");
        using var md5=IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[128*1024];int count;
        while((count=await input.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false))!=0)
        {md5.AppendData(buffer,0,count);sha.AppendData(buffer,0,count);}
        string actualMd5=Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),actualSha=Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if(!actualMd5.Equals(expectedMd5,StringComparison.OrdinalIgnoreCase)||(trustedSha256!=null&&!actualSha.Equals(trustedSha256,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Firmware checksum mismatch.");
        input.Position=0;
        using var archive=new ZipArchive(input,ZipArchiveMode.Read,true);
        if(!archive.Entries.Any(e=>e.FullName.StartsWith("firmware-update/",StringComparison.Ordinal)&&e.Name.Length>0&&e.Length>0))
            throw new InvalidDataException("ZIP lacks firmware-update files.");
        token.ThrowIfCancellationRequested();
        return new(Path.GetFullPath(path),input.Length,actualMd5,actualSha,version,cacheHit,trustedSha256!=null);
    }
}
