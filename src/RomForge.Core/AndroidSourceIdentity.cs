using System.Globalization;
namespace RomForge.Core;

/// <summary>Resolves common Android property namespaces without guessing a device or manufacturer.</summary>
public static class AndroidSourceIdentity
{
    private static readonly string[] Namespaces=["system","product","vendor","odm","system_ext"];
    public static string? Value(BuildProperties? properties,string key)
    {
        if(properties==null)return null;
        if(properties.Conflicts.Any(c=>c.Key==key))return null;
        string? direct=properties.Get(key);
        if(!string.IsNullOrWhiteSpace(direct))return direct;
        string[] aliases=key switch
        {
            "ro.product.device"=>Namespaces.Select(n=>"ro.product."+n+".device").ToArray(),
            "ro.product.cpu.abi"=>Namespaces.Select(n=>"ro."+n+".product.cpu.abi").ToArray(),
            "ro.build.version.release"=>Namespaces.Select(n=>"ro."+n+".build.version.release").ToArray(),
            "ro.build.version.incremental"=>Namespaces.Select(n=>"ro."+n+".build.version.incremental").ToArray(),
            "ro.product.manufacturer"=>Namespaces.Select(n=>"ro.product."+n+".manufacturer").ToArray(),
            "ro.product.model"=>Namespaces.Select(n=>"ro.product."+n+".model").ToArray(),
            _=>[]
        };
        if(aliases.Any(a=>properties.Conflicts.Any(c=>c.Key==a)))return null;
        var values=aliases.Select(properties.Get).Where(v=>!string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return values.Length==1?values[0]:null;
    }
    public static int? AndroidMajor(BuildProperties? properties)
    {
        string? release=Value(properties,"ro.build.version.release");
        if(release==null)return null;
        // Android 12L and dotted historical release numbers denote the same major.
        if(release=="12L")return 12;
        string[] parts=release.Split('.');
        if(parts.Length>3||parts.Any(p=>p.Length==0||!p.All(char.IsAsciiDigit)))return null;
        return int.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out int major)&&major is >=1 and <=99?major:null;
    }
}
