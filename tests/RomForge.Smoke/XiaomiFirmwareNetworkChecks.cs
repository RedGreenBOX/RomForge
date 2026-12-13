using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using RomForge.Core;

internal static class XiaomiFirmwareNetworkChecks
{
    private const string Version="OS3.0.304.0.WOLMIXM";
    private const string Device="onyx";
    private sealed class Server(byte[] zip,string md5,string scenario):HttpMessageHandler
    {
        public int Transfers,Redirects;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri=request.RequestUri!;
            HttpResponseMessage response;
            if(uri.Host=="xmfirmwareupdater.com"&&uri.AbsolutePath is "/firmware/onyx/" or "/archive/firmware/onyx/")
                response=new(HttpStatusCode.OK){Content=new StringContent("<a href='/firmware/onyx/stable/"+Version+"/'>Release</a>")};
            else if(uri.Host=="xmfirmwareupdater.com"&&uri.AbsolutePath=="/firmware/onyx/stable/"+Version+"/")
                response=new(HttpStatusCode.OK){Content=new StringContent("<a href='/go/test/'>Download</a> MD5 "+md5)};
            else if(uri.Host=="xmfirmwareupdater.com"&&uri.AbsolutePath=="/go/test/")
            {
                Redirects++;
                response=new(HttpStatusCode.Found);
                response.Headers.Location=new(scenario switch
                {
                    "foreign"=>"https://example.invalid/fw.zip",
                    "lookalike"=>"https://dl.xmfirmwareupdater.com.example.invalid/test.zip",
                    "insecure"=>"http://dl.xmfirmwareupdater.com/test.zip",
                    "new-host" or "new-host-resume" or "new-host-foreign"=>"https://dl.xmfirmwareupdater.com/test.zip",
                    _=>"https://xmfwdl.com/test.zip"
                });
            }
            else if(uri.Host=="dl.xmfirmwareupdater.com"&&scenario=="new-host-foreign")
            {
                Redirects++;
                response=new(HttpStatusCode.Found);
                response.Headers.Location=new("https://example.invalid/fw.zip");
            }
            else if(uri.Host is "xmfwdl.com" or "dl.xmfirmwareupdater.com")
            {
                Transfers++;
                long start=request.Headers.Range?.Ranges.Single().From??0;
                if(scenario is "html" or "html-resume")
                    response=new(HttpStatusCode.OK){Content=new StringContent("<html>landing</html>",System.Text.Encoding.UTF8,"text/html")};
                else if(scenario=="416"&&start>0)
                    response=new(HttpStatusCode.RequestedRangeNotSatisfiable);
                else if(start>0&&scenario!="restart")
                {
                    int offset=checked((int)start);
                    response=new(HttpStatusCode.PartialContent){Content=new ByteArrayContent(zip[offset..])};
                    response.Content.Headers.ContentRange=new ContentRangeHeaderValue(scenario=="wrong-range"?start-1:start,zip.Length-1,zip.Length);
                }
                else response=new(HttpStatusCode.OK){Content=new ByteArrayContent(scenario=="corrupt"?new byte[zip.Length]:zip)};
            }
            else throw new Exception("Unexpected network request: "+uri);
            return Task.FromResult(response);
        }
    }

    public static async Task Run()
    {
        byte[] zip;
        using(var data=new MemoryStream())
        {
            using(var archive=new ZipArchive(data,ZipArchiveMode.Create,true))
            using(var entry=archive.CreateEntry("firmware-update/modem.img").Open())entry.Write(new byte[4096]);
            zip=data.ToArray();
        }
        string md5=Convert.ToHexStringLower(MD5.HashData(zip)),sha=Convert.ToHexStringLower(SHA256.HashData(zip));
        var root=Directory.CreateTempSubdirectory("romforge-fw-network-");
        try
        {
            foreach(string scenario in new[]{"fresh","resume","restart","416","complete","wrong-range","foreign","lookalike","insecure","new-host","new-host-resume","new-host-foreign","html","html-resume","corrupt"})
            {
                string cache=Directory.CreateDirectory(Path.Combine(root.FullName,scenario)).FullName;
                string path=Path.Combine(cache,Device+"-"+Version+"-"+md5+".zip");
                if(scenario is "resume" or "restart" or "416" or "wrong-range" or "new-host-resume" or "html-resume")
                    await File.WriteAllBytesAsync(path+".part",zip[..(zip.Length/2)]);
                else if(scenario=="complete")await File.WriteAllBytesAsync(path+".part",zip);
                using var server=new Server(zip,md5,scenario);
                using var client=new HttpClient(server);
                async Task<XiaomiFirmwareDownload> Download()=>await XiaomiFirmwareDownloader.DownloadWithClientAsync(client,Device,"MI",16,Version,cache,sha,default);
                if(scenario is "html" or "html-resume")
                {
                    byte[]? previous=File.Exists(path+".part")?await File.ReadAllBytesAsync(path+".part"):null;
                    try{await Download();throw new Exception("Landing page accepted.");}
                    catch(FirmwareLandingPageException error)
                    {
                        if(error.DetailsUrl?.AbsolutePath!="/firmware/onyx/stable/"+Version+"/")
                            throw new Exception("Missing exact release page.");
                    }
                    if(File.Exists(path)||File.Exists(path+".part")!=(previous!=null)||
                        (previous!=null&&!File.ReadAllBytes(path+".part").SequenceEqual(previous)))
                        throw new Exception("Landing response modified cached partial.");
                    string local=Path.Combine(cache,"manual.zip");
                    await File.WriteAllBytesAsync(local,zip);
                    int transfers=server.Transfers;
                    var imported=await XiaomiFirmwareDownloader.ImportLocalWithClientAsync(client,
                        new XiaomiFirmwareRequirement(Device,"MI",16,Version),local,sha,default);
                    if(!imported.TrustedSha256Matched||imported.FlashApproved||server.Transfers!=transfers)
                        throw new Exception("Manual import recovery failed.");
                    continue;
                }
                if(scenario is "wrong-range" or "foreign" or "lookalike" or "insecure" or "new-host-foreign" or "corrupt")
                {
                    try{await Download();throw new Exception("Invalid delivery accepted: "+scenario);}
                    catch(InvalidDataException){}
                    if(File.Exists(path))throw new Exception("Invalid firmware published.");
                    if((scenario is "foreign" or "lookalike" or "insecure" or "new-host-foreign")&&server.Transfers!=0)throw new Exception("Untrusted redirect followed.");
                    continue;
                }
                var result=await Download();
                if(result.CacheHit||result.FlashApproved||!result.TrustedSha256Matched||!File.ReadAllBytes(path).SequenceEqual(zip)||File.Exists(path+".part"))
                    throw new Exception("Firmware transfer mismatch: "+scenario);
                int expected=scenario=="complete"?0:scenario=="416"?2:1;
                if(server.Transfers!=expected)throw new Exception("Unexpected transfer count: "+scenario);
                var cached=await Download();
                if(!cached.CacheHit||server.Transfers!=expected)throw new Exception("Cache triggered a binary transfer.");
                if(scenario=="fresh")
                {
                    var requirement=new XiaomiFirmwareRequirement(Device,"MI",16,Version);
                    var imported=await XiaomiFirmwareDownloader.ImportLocalWithClientAsync(client,requirement,path,sha,default);
                    if(imported.Sha256!=cached.Sha256||!imported.TrustedSha256Matched||imported.FlashApproved||server.Transfers!=expected)
                        throw new Exception("Local import did not verify against the exact release.");
                    string corrupt=Path.Combine(cache,"corrupt.zip");
                    await File.WriteAllBytesAsync(corrupt,new byte[zip.Length]);
                    try{await XiaomiFirmwareDownloader.ImportLocalWithClientAsync(client,requirement,corrupt,sha,default);throw new Exception("Invalid local ZIP accepted.");}
                    catch(InvalidDataException){}
                    try
                    {
                        await XiaomiFirmwareDownloader.DownloadWithClientAsync(client,Device,"MI",16,Version,cache,new string('0',64),default);
                        throw new Exception("Wrong trusted pin accepted.");
                    }
                    catch(InvalidDataException){}
                    if(!File.Exists(path)||server.Transfers!=expected||!File.ReadAllBytes(path).SequenceEqual(zip))
                        throw new Exception("Wrong trusted pin modified valid cache.");
                    await File.WriteAllBytesAsync(path,new byte[zip.Length]);
                    var restored=await Download();
                    if(restored.CacheHit||!restored.TrustedSha256Matched||server.Transfers!=expected+1||
                        !File.ReadAllBytes(path).SequenceEqual(zip))
                        throw new Exception("Corrupt firmware cache was not repaired.");
                    var bundle=new XiaomiFirmwareBundle(requirement,restored);
                    var staged=await XiaomiFirmwareArchive.StageAsync(bundle,Path.Combine(cache,"staged"),4096);
                    if(staged.Files.Count!=1||staged.Bytes!=4096||staged.FlashApproved)throw new Exception("Downloaded firmware staging failed.");
                }
            }
        }
        finally{root.Delete(true);}
    }
}
