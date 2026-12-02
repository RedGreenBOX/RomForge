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
            try{await XiaomiFirmwareDownloader.VerifyAsync(path,new string('0',32),sha,r.ExactVersion,false);throw new Exception("Invalid archive accepted.");}
            catch(InvalidDataException){}
        }
        finally{dir.Delete(true);}
    }
}
