using System.IO.Compression;
using System.Security.Cryptography;
using RomForge.Core;
internal static class XiaomiFirmwareTransferChecks
{
    public static async Task Run()
    {
        var p=BuildPropertyReader.Read(new StringReader("ro.product.device=onyx_global\nro.build.version.incremental=OS3.0.304.0.WOLMIXM\nro.build.version.release=16\n"));
        var r=XiaomiFirmwareMetadata.Read(p);
        if(r!=new XiaomiFirmwareRequirement("onyx","MI",16,"OS3.0.304.0.WOLMIXM"))throw new Exception("Metadata mismatch.");
        try{XiaomiFirmwareMetadata.Read(BuildPropertyReader.Read(new StringReader("ro.product.device=onyx\nro.build.version.incremental=custom\nro.build.version.release=17")));throw new Exception("Custom build accepted.");}
        catch(InvalidDataException){}
        var link=XiaomiFirmwareDownloader.ParseDelivery("<a href='/go/f13857-oYM_20Mk0o/'>Download</a> MD5 e944ea4ba8597a274ca5dfbea41c934b");
        if(link.DownloadUrl.Host!="xmfirmwareupdater.com"||link.Md5!="e944ea4ba8597a274ca5dfbea41c934b")throw new Exception("Delivery mismatch.");
        using(var response=new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent))
        {
            response.Content=new ByteArrayContent(new byte[50]);
            response.Content.Headers.ContentRange=new System.Net.Http.Headers.ContentRangeHeaderValue(50,99,100);
            if(XiaomiFirmwareDownloader.TransferRange(response,50)!=(50L,(long?)100))throw new Exception("Valid resume range rejected.");
            try{XiaomiFirmwareDownloader.TransferRange(response,49);throw new Exception("Wrong resume range accepted.");}
            catch(InvalidDataException){}
        }
        using(var response=new HttpResponseMessage(System.Net.HttpStatusCode.OK))
        {
            response.Content=new ByteArrayContent(new byte[100]);
            if(XiaomiFirmwareDownloader.TransferRange(response,50)!=(0L,(long?)100))throw new Exception("HTTP 200 restart failed.");
        }
        var dir=Directory.CreateTempSubdirectory("romforge-fw-");
        try
        {
            string path=Path.Combine(dir.FullName,"test.zip");
            using(var zip=ZipFile.Open(path,ZipArchiveMode.Create))
            using(var stream=zip.CreateEntry("firmware-update/example.bin").Open())stream.WriteByte(42);
            byte[] data=await File.ReadAllBytesAsync(path);
            string md5=Convert.ToHexString(MD5.HashData(data)),sha=Convert.ToHexString(SHA256.HashData(data));
            var check=await XiaomiFirmwareDownloader.VerifyAsync(path,md5,sha,r.ExactVersion,true);
            if(!check.CacheHit||!check.TrustedSha256Matched||check.FlashApproved)throw new Exception("Verification state mismatch.");
            string extracted=Path.Combine(dir.FullName,"firmware");
            var staged=await XiaomiFirmwareArchive.StageAsync(new(r,check),extracted,1024);
            if(staged.Files.Count!=1||staged.Bytes!=1||staged.FlashApproved||staged.Evidence?.IdentityStatus!="not-declared"||File.ReadAllBytes(Path.Combine(extracted,"example.bin"))[0]!=42)
                throw new Exception("Firmware staging mismatch.");
            try{await XiaomiFirmwareArchive.StageAsync(new(r,check with{Sha256=new string('0',64)}),Path.Combine(dir.FullName,"invalid"),1024);throw new Exception("Changed archive accepted.");}
            catch(InvalidDataException){}
            if(Directory.Exists(Path.Combine(dir.FullName,"invalid")))throw new Exception("Invalid firmware output published.");
            try{await XiaomiFirmwareArchive.StageAsync(new(r,check),Path.Combine(dir.FullName,"budget"),0);throw new Exception("Zero extraction budget accepted.");}
            catch(InvalidDataException){}
            try{await XiaomiFirmwareDownloader.VerifyAsync(path,new string('0',32),sha,r.ExactVersion,false);throw new Exception("Invalid archive accepted.");}
            catch(InvalidDataException){}
        }
        finally{dir.Delete(true);}
    }
}
