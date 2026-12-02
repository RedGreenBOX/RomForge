using System.Globalization;
using System.IO.Compression;
using System.Text;
namespace RomForge.Core;

public sealed record XiaomiFirmwareEvidence(string? DeclaredDevices,string? DeclaredIncremental,
    ulong? DeclaredAntiVersion,string IdentityStatus,string RollbackStatus,string ProvenanceStatus,
    bool FlashApproved=false);

/// <summary>Observes optional archive declarations, never executes scripts or equates AVB and Xiaomi anti-rollback counters.</summary>
public static class XiaomiFirmwareEvidenceReader
{
    private const int TextLimit=64*1024;
    private static readonly string[] AntiFiles=["anti_version.txt","images/anti_version.txt","firmware-update/anti_version.txt"];

    public static XiaomiFirmwareEvidence Read(ZipArchive zip,XiaomiFirmwareRequirement requirement,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(zip.Entries.Count>4096)throw new InvalidDataException("Firmware archive entry limit exceeded.");
        string? ReadOptional(string name)
        {
            token.ThrowIfCancellationRequested();
            var matches=zip.Entries.Where(e=>e.FullName.Equals(name,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if(matches.Length==0)return null;
            if(matches.Length!=1||matches[0].FullName!=name)throw new InvalidDataException("Ambiguous firmware metadata entry: "+name);
            var entry=matches[0];
            int mode=(entry.ExternalAttributes>>16)&0xf000;
            if((mode!=0&&mode!=0x8000)||(entry.ExternalAttributes&0x410)!=0||
                entry.Length<=0||entry.Length>TextLimit)throw new InvalidDataException("Invalid firmware metadata entry: "+name);
            byte[] data=new byte[(int)entry.Length];
            using var input=entry.Open();
            input.ReadExactly(data);
            if(input.ReadByte()!=-1||~SparseConverter.UpdateCrc(uint.MaxValue,data)!=entry.Crc32)
                throw new InvalidDataException("Firmware metadata CRC or length mismatch: "+name);
            string content=new UTF8Encoding(false,true).GetString(data);
            if(content.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))
                throw new InvalidDataException("Invalid firmware metadata text: "+name);
            return content;
        }

        string? devices=null,incremental=null;
        string? text=ReadOptional("META-INF/com/android/metadata");
        if(text!=null)
        {
            var fields=new Dictionary<string,string>(StringComparer.Ordinal);
            using var lines=new StringReader(text);
            string? line;
            while((line=lines.ReadLine())!=null)
            {
                token.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(line))continue;
                int eq=line.IndexOf('=');
                if(eq<=0||!fields.TryAdd(line[..eq],line[(eq+1)..].Trim()))
                    throw new InvalidDataException("Malformed or duplicate OTA metadata.");
            }
            devices=fields.GetValueOrDefault("pre-device");
            incremental=fields.GetValueOrDefault("post-build-incremental");
            if(devices!=null)
            {
                string[] declared=devices.Split('|',StringSplitOptions.TrimEntries);
                if(declared.Length==0||declared.Any(d=>!MatchesDevice(d,requirement)))
                    throw new InvalidDataException("Archive declares a different device or region.");
            }
            if(incremental!=null&&!incremental.Equals(requirement.ExactVersion,StringComparison.Ordinal))
                throw new InvalidDataException("Archive declares a different exact stock version.");
        }
        ulong? anti=null;
        foreach(string name in AntiFiles)
        {
            string? value=ReadOptional(name);
            if(value==null)continue;
            if(!ulong.TryParse(value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out ulong number)||
                (anti.HasValue&&anti.Value!=number))
                throw new InvalidDataException("Invalid or conflicting declared Xiaomi anti-version.");
            anti=number;
        }
        return new(devices,incremental,anti,devices!=null&&incremental!=null?"declared-match":devices!=null||incremental!=null?"partial-declaration":"not-declared",
            anti.HasValue?"device-counter-and-oem-verification-required":"package-counter-not-declared",
            "oem-signature-not-verified");
    }

    private static bool MatchesDevice(string value,XiaomiFirmwareRequirement requirement)
    {
        if(value==requirement.Codename)return true;
        string? suffix=requirement.Region switch
        {
            "MI"=>"_global","EU"=>"_eea_global","IN"=>"_in_global","RU"=>"_ru_global","ID"=>"_id_global",
            "TR"=>"_tr_global","TW"=>"_tw_global","JP"=>"_jp_global",_=>null
        };
        return suffix!=null&&value==requirement.Codename+suffix;
    }

    /// <summary>Numeric diagnostic only; callers must independently establish both values and identical counter domains.</summary>
    public static string CompareDeclaredCounter(ulong? packageCounter,ulong? deviceCounter)
        =>packageCounter.HasValue&&deviceCounter.HasValue
            ?packageCounter.Value<deviceCounter.Value?"declared-downgrade":"declared-nondecreasing-not-approval"
            :"unknown";
}
