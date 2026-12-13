using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record XiaomiFirmwareDelivery(Uri DownloadUrl,string Md5);

/// <summary>Expected manual-import fallback when a firmware host serves an HTML landing page.</summary>
public sealed class FirmwareLandingPageException(Uri? detailsUrl=null,Exception? inner=null)
    : IOException("Firmware host returned a landing page rather than a ZIP. Download the exact release in a browser and import the verified local archive."
        +(detailsUrl==null?"":" Release: "+detailsUrl.AbsoluteUri),inner)
{
    public Uri? DetailsUrl { get; }=detailsUrl;
}
public sealed record XiaomiFirmwareDownload(string Path,long Bytes,string Md5,string Sha256,string Version,bool CacheHit,bool TrustedSha256Matched,bool FlashApproved=false);
public static class XiaomiFirmwareDownloader
{
    private const long MaxBytes=4L*1024*1024*1024;
    private static readonly Uri Origin=new("https://xmfirmwareupdater.com/");
    private static readonly Regex Link=new("""\bhref\s*=\s*["'](?<url>(?:https://xmfirmwareupdater\.com)?/go/[A-Za-z0-9_-]{1,128}/?)["']""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    private static readonly TimeSpan ParseTimeout=TimeSpan.FromSeconds(2);
    private static readonly Regex NonContent=new("""<!--[\s\S]*?-->|<(?:script|style)\b[^>]*>[\s\S]*?</(?:script|style)\s*>""",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,ParseTimeout);
    private static readonly Regex Tag=new("<[^>]*>",RegexOptions.CultureInvariant,ParseTimeout);
    private static readonly Regex Anchor=new("""<a\b(?<attrs>[^>]{0,8192})>(?<body>[\s\S]{0,8192}?)</a\s*>""",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,ParseTimeout);
    private static readonly Regex LabelledDigest=new(@"\bMD5\s*:?\s*(?:Copy\s+MD5\s*)?(?<hash>[0-9a-fA-F]{32})\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,ParseTimeout);

    private static string VisibleText(string html)
        =>Regex.Replace(WebUtility.HtmlDecode(Tag.Replace(html," ")),@"\s+"," ",RegexOptions.CultureInvariant,ParseTimeout).Trim();

    public static XiaomiFirmwareDelivery ParseDelivery(string html)
    {
        if(html.Length>8*1024*1024)throw new InvalidDataException("Detail page too large.");
        string content=NonContent.Replace(html," ");
        var links=Link.Matches(content).Select(m=>new Uri(Origin,m.Groups["url"].Value)).Distinct().ToArray();
        // Prefer explicitly labelled firmware links, not unrelated download controls.
        var labelled=Anchor.Matches(content)
            .Where(a=>VisibleText(a.Groups["body"].Value).Equals("Download firmware",StringComparison.OrdinalIgnoreCase))
            .SelectMany(a=>Link.Matches(a.Groups["attrs"].Value).Select(m=>new Uri(Origin,m.Groups["url"].Value)))
            .Distinct().ToArray();
        if(labelled.Length>0)links=labelled;
        var hashes=LabelledDigest.Matches(VisibleText(content)).Select(m=>m.Groups["hash"].Value.ToLowerInvariant()).Distinct().ToArray();
        if(links.Length!=1||hashes.Length!=1)
            throw new InvalidDataException($"Missing or ambiguous firmware delivery: {links.Length} candidate links, {hashes.Length} labelled MD5 values.");
        return new(links[0],hashes[0]);
    }
    public static async Task<XiaomiFirmwareDownload> DownloadAsync(string codename,string region,int android,string version,
        string cacheDirectory,string? trustedSha256=null,CancellationToken token=default)
    {
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.None};
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RomForge/1.0");
        return await DownloadWithClientAsync(http,codename,region,android,version,cacheDirectory,trustedSha256,token).ConfigureAwait(false);
    }
    /// <summary>Verify a manually acquired archive against the exact upstream catalog release.</summary>
    public static async Task<XiaomiFirmwareDownload> ImportLocalAsync(XiaomiFirmwareRequirement requirement,string path,
        string? trustedSha256=null,CancellationToken token=default)
    {
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All};
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(45)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RomForge/1.0");
        return await ImportLocalWithClientAsync(http,requirement,path,trustedSha256,token).ConfigureAwait(false);
    }
    internal static async Task<XiaomiFirmwareDownload> ImportLocalWithClientAsync(HttpClient http,XiaomiFirmwareRequirement requirement,
        string path,string? trustedSha256,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(requirement.ExactVersion))throw new ArgumentException("Exact firmware version required.");
        string? pin=NormalizePin(trustedSha256);
        var result=await XiaomiFirmwareCatalog.SearchWithClientAsync(http,requirement.Codename,requirement.Region,
            requirement.AndroidMajor,requirement.ExactVersion,token).ConfigureAwait(false);
        var candidate=result.Suggested??throw new InvalidDataException("No unambiguous exact firmware match.");
        var delivery=ParseDelivery(await XiaomiFirmwareCatalog.ReadPageAsync(http,candidate.DetailsUrl,token).ConfigureAwait(false));
        return await VerifyAsync(path,delivery.Md5,pin,candidate.Version,false,token).ConfigureAwait(false);
    }
    private static string? NormalizePin(string? trustedSha256)
    {
        string? pin=string.IsNullOrWhiteSpace(trustedSha256)?null:trustedSha256.Trim().ToLowerInvariant();
        if(pin!=null&&(pin.Length!=64||!pin.All(char.IsAsciiHexDigit)))throw new ArgumentException("Invalid trusted SHA-256.");
        return pin;
    }
    internal static async Task<XiaomiFirmwareDownload> DownloadWithClientAsync(HttpClient http,string codename,string region,int android,string version,
        string cacheDirectory,string? trustedSha256,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(version))throw new ArgumentException("Exact firmware version required.");
        string? pin=NormalizePin(trustedSha256);
        var result=await XiaomiFirmwareCatalog.SearchWithClientAsync(http,codename,region,android,version,token).ConfigureAwait(false);
        var candidate=result.Suggested??throw new InvalidDataException("No unambiguous exact firmware match.");
        var delivery=ParseDelivery(await XiaomiFirmwareCatalog.ReadPageAsync(http,candidate.DetailsUrl,token).ConfigureAwait(false));
        string cache=Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(cache);
        for(DirectoryInfo? d=new(cache);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked firmware cache directory.");
        string path=Path.Combine(cache,candidate.Codename+"-"+candidate.Version+"-"+delivery.Md5+".zip");
        string temp=path+".part",lockPath=path+".lock";
        if(File.Exists(lockPath))ImageWorkspace.Ordinary(lockPath);
        using var cacheLock=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        if(File.Exists(path))
        {
            // Validate the cached file itself before comparing an independently supplied pin.
            // A wrong user pin must not destroy a valid cached package.
            ImageWorkspace.Ordinary(path);
            XiaomiFirmwareDownload? cached=null;
            try
            {
                cached=await VerifyAsync(path,delivery.Md5,null,candidate.Version,true,token).ConfigureAwait(false);
            }
            catch(InvalidDataException)
            {
                token.ThrowIfCancellationRequested();
                File.Delete(path);
            }
            if(cached!=null)
            {
                if(pin!=null&&!cached.Sha256.Equals(pin,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Firmware trusted SHA-256 mismatch.");
                return cached with{TrustedSha256Matched=pin!=null};
            }
        }
        if(File.Exists(temp))ImageWorkspace.Ordinary(temp);
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            long offset=File.Exists(temp)?new FileInfo(temp).Length:0;
            if(offset>MaxBytes)throw new InvalidDataException("Partial firmware exceeds size limit.");
            // A complete partial may remain after cancellation during verification.
            if(offset>0)
            {
                try
                {
                    var existing=await VerifyAsync(temp,delivery.Md5,pin,candidate.Version,false,timeout.Token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();File.Move(temp,path,false);
                    return existing with{Path=path};
                }
                catch(InvalidDataException){}
            }
            using var first=await OpenDownloadAsync(http,delivery.DownloadUrl,offset,timeout.Token).ConfigureAwait(false);
            if(first.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                using var fresh=await OpenDownloadAsync(http,delivery.DownloadUrl,0,timeout.Token).ConfigureAwait(false);
                await ReceiveAsync(fresh,temp,0,timeout.Token).ConfigureAwait(false);
            }
            else await ReceiveAsync(first,temp,offset,timeout.Token).ConfigureAwait(false);
            var verified=await VerifyAsync(temp,delivery.Md5,pin,candidate.Version,false,timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp,path,false);
            return verified with{Path=path};
        }
        catch(FirmwareLandingPageException error)
        {
            // TransferRange rejects the response before opening the partial for writing.
            // Preserve any prior partial and attach the exact release page for manual recovery.
            throw new FirmwareLandingPageException(candidate.DetailsUrl,error);
        }
        catch(InvalidDataException)
        {
            if(File.Exists(temp))File.Delete(temp);
            throw;
        }
    }

    /// <summary>Validate server range metadata before any local append. HTTP 200 means restart.</summary>
    public static (long Start,long? Total) TransferRange(HttpResponseMessage response,long offset)
    {
        if(offset<0||offset>MaxBytes)throw new InvalidDataException("Invalid partial length.");
        if(response.Content.Headers.ContentType?.MediaType?.Contains("html",StringComparison.OrdinalIgnoreCase)==true)
            throw new FirmwareLandingPageException();
        if(response.Content.Headers.ContentEncoding.Any(x=>!x.Equals("identity",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Encoded firmware transport is unsupported.");
        long? length=response.Content.Headers.ContentLength;
        if(length is >MaxBytes or <=0)throw new InvalidDataException("Invalid firmware length.");
        if(response.StatusCode==HttpStatusCode.OK)
        {
            if(response.Content.Headers.ContentRange!=null)throw new InvalidDataException("Unexpected range in HTTP 200.");
            return(0,length);
        }
        if(response.StatusCode!=HttpStatusCode.PartialContent||offset==0)
            throw new InvalidDataException("Unexpected firmware transfer status.");
        var range=response.Content.Headers.ContentRange;
        if(range==null||range.Unit!="bytes"||range.From!=offset||range.Length is not long total||
            total<=offset||total>MaxBytes||range.To!=total-1||
            (length.HasValue&&length.Value!=total-offset))
            throw new InvalidDataException("Firmware Content-Range does not match the saved partial.");
        return(offset,total);
    }

    private static async Task ReceiveAsync(HttpResponseMessage response,string temp,long offset,CancellationToken token)
    {
        var plan=TransferRange(response,offset);
        using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output=new FileStream(temp,plan.Start==0?FileMode.Create:FileMode.Open,FileAccess.Write,FileShare.None,128*1024,true);
        if(plan.Start>0&&output.Length!=plan.Start)throw new InvalidDataException("Partial firmware changed before resume.");
        output.Position=plan.Start;
        byte[] buffer=new byte[128*1024];long total=plan.Start;int count;
        while((count=await input.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false))!=0)
        {
            total+=count;
            if(total>MaxBytes||(plan.Total.HasValue&&total>plan.Total.Value))throw new InvalidDataException("Firmware size limit exceeded.");
            await output.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
        }
        if(plan.Total.HasValue&&plan.Total.Value!=total)
            throw new IOException("Incomplete firmware transfer; partial retained for resume.");
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> OpenDownloadAsync(HttpClient http,Uri url,long offset,CancellationToken token)
    {
        for(int hops=0;hops<6;hops++)
        {
            if(url.Scheme!="https"||!url.IsDefaultPort||url.UserInfo.Length!=0||url.Host is not ("xmfirmwareupdater.com" or "xmfwdl.com" or "dl.xmfirmwareupdater.com"))
                throw new InvalidDataException("Firmware redirect host is not allowlisted: "+url.Host);
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            if(offset>0)request.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(offset,null);
            var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                using(response){url=new Uri(url,response.Headers.Location??throw new InvalidDataException("Missing redirect location."));}
                continue;
            }
            if(response.StatusCode==HttpStatusCode.OK||offset>0&&response.StatusCode is (HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable))
                return response;
            response.Dispose();throw new HttpRequestException("Firmware host did not return an acceptable transfer status.");
        }
        throw new InvalidDataException("Firmware redirect limit exceeded.");
    }

    public static async Task<XiaomiFirmwareDownload> VerifyAsync(string path,string expectedMd5,string? trustedSha256,string version,bool cacheHit,CancellationToken token=default)
    {
        ImageWorkspace.Ordinary(path);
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
