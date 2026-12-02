using System.Globalization;
using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record XiaomiFirmwareRequirement(string Codename,string Region,int AndroidMajor,string ExactVersion);
public static class XiaomiFirmwareMetadata
{
    public static XiaomiFirmwareRequirement Read(BuildProperties props)
    {
        if(props.Conflicts.Count!=0||props.UnresolvedDirectives.Count!=0)
            throw new InvalidDataException("Resolve conflicting or imported stock properties first.");
        string Required(string key)=>AndroidSourceIdentity.Value(props,key) is {Length:>0} v?v:throw new InvalidDataException("Missing stock property: "+key);
        string version=Required("ro.build.version.incremental"),device=Required("ro.product.device");
        var m=Regex.Match(version,@"\A(?:OS|V)[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.([P-Z])[A-Z]{2}([A-Z]{2})XM\z",RegexOptions.CultureInvariant);
        if(!m.Success)throw new InvalidDataException("Stock Xiaomi release version required.");
        string region=m.Groups[2].Value;
        foreach(var alias in new[]{("_eea_global","EU"),("_in_global","IN"),("_ru_global","RU"),("_id_global","ID"),("_tr_global","TR"),("_tw_global","TW"),("_jp_global","JP"),("_global","MI")})
        {
            if(!device.EndsWith(alias.Item1,StringComparison.Ordinal))continue;
            if(region!=alias.Item2)throw new InvalidDataException("Device suffix conflicts with release region.");
            device=device[..^alias.Item1.Length];break;
        }
        if(!int.TryParse(Required("ro.build.version.release"),NumberStyles.None,CultureInfo.InvariantCulture,out int android)||
            android!=9+m.Groups[1].Value[0]-'P')throw new InvalidDataException("Android version conflicts with Xiaomi release code.");
        _=XiaomiFirmwareCatalog.Select(device,region,android,version,[]);
        return new(device,region,android,version);
    }
    public static async Task<XiaomiFirmwareSearch> SearchAsync(string path,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var reader=File.OpenText(path);
        var r=Read(BuildPropertyReader.Read(reader));
        return await XiaomiFirmwareCatalog.SearchAsync(r.Codename,r.Region,r.AndroidMajor,r.ExactVersion,token).ConfigureAwait(false);
    }
}
