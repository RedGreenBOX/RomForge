using System.IO.Compression;
using System.Text;
using RomForge.Core;
internal static class XiaomiFirmwareEvidenceChecks
{
    public static void Run()
    {
        var requirement=new XiaomiFirmwareRequirement("onyx","MI",16,"OS3.0.304.0.WOLMIXM");
        XiaomiFirmwareEvidence Read(params (string Path,string Content)[] rows)
        {
            using var buffer=new MemoryStream();
            using(var zip=new ZipArchive(buffer,ZipArchiveMode.Create,true))
                foreach(var row in rows)
                {
                    using var output=zip.CreateEntry(row.Path).Open();
                    output.Write(Encoding.UTF8.GetBytes(row.Content));
                }
            buffer.Position=0;
            using var input=new ZipArchive(buffer,ZipArchiveMode.Read,true);
            return XiaomiFirmwareEvidenceReader.Read(input,requirement);
        }
        void Reject(params (string Path,string Content)[] rows)
        {
            try{Read(rows);throw new Exception("Invalid firmware declaration accepted.");}
            catch(InvalidDataException){}
        }
        const string metadata="META-INF/com/android/metadata";
        string version=requirement.ExactVersion;
        var evidence=Read((metadata,"pre-device=onyx_global|onyx\npost-build-incremental="+version+"\n"),("anti_version.txt","4\n"));
        if(evidence.IdentityStatus!="declared-match"||evidence.DeclaredAntiVersion!=4||
            evidence.RollbackStatus!="device-counter-and-oem-verification-required"||evidence.FlashApproved)
            throw new Exception("Firmware evidence mismatch.");
        if(Read().IdentityStatus!="not-declared"||Read().DeclaredAntiVersion!=null||Read().FlashApproved)
            throw new Exception("Missing firmware declarations misclassified.");
        Reject((metadata,"pre-device=onyx_eea_global\npost-build-incremental="+version));
        Reject((metadata,"pre-device=other\n"));
        Reject((metadata,"post-build-incremental=OS3.0.303.0.WOLMIXM"));
        Reject((metadata,"pre-device=onyx\npre-device=onyx\n"));
        Reject(("anti_version.txt","4"),("images/anti_version.txt","5"));
        Reject(("anti_version.txt","-1"));
        Reject(("anti_version.txt","4"),("ANTI_VERSION.TXT","4"));
        if(XiaomiFirmwareEvidenceReader.CompareDeclaredCounter(4,5)!="declared-downgrade"||
            XiaomiFirmwareEvidenceReader.CompareDeclaredCounter(5,5)!="declared-nondecreasing-not-approval"||
            XiaomiFirmwareEvidenceReader.CompareDeclaredCounter(6,null)!="unknown")
            throw new Exception("Rollback comparison mismatch.");
    }
}
