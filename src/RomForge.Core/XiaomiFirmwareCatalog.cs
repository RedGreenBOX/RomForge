using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace RomForge.Core;

public sealed record XiaomiFirmwareCandidate(string Codename,string Region,int AndroidMajor,string Version,
    Uri DetailsUrl);
public sealed record XiaomiFirmwareSearch(string Codename,string Region,int AndroidMajor,string? RequiredVersion,
    XiaomiFirmwareCandidate[] Candidates,XiaomiFirmwareCandidate? Suggested,bool ArchiveRead,string? ArchiveWarning,
    bool FlashApproved=false);

/// <summary>Read-only discovery. Catalog matches are not compatibility or rollback approval.</summary>
public static class XiaomiFirmwareCatalog
{
    private const string Host="xmfirmwareupdater.com";
    private const int PageLimit=8*1024*1024;
    private static readonly Regex DevicePattern=new(@"\A[a-z0-9][a-z0-9_]{0,63}\z",RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern=new(@"\A(?:OS|V)(?<number>[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})\.(?<android>[P-Z])(?<product>[A-Z]{2})(?<region>[A-Z]{2})XM\z",RegexOptions.CultureInvariant);
    private static readonly Regex LinkPattern=new("""\bhref\s*=\s*["'](?<url>[^"'<>]{1,512})["']""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
    private static readonly HashSet<string> Regions=new(StringComparer.Ordinal){"MI","EU","CN","IN","RU","ID","TR","TW","JP","KR"};
    private static string Device(string value)
    {
        string normalized=value.Trim().ToLowerInvariant();
        return DevicePattern.IsMatch(normalized)?normalized:throw new ArgumentException("Invalid device codename.");
    }
    private static string Region(string value)
    {
        string normalized=value.Trim().ToUpperInvariant();
        normalized=normalized switch{"GLOBAL"=>"MI","EEA"=>"EU","CHINA"=>"CN","INDIA"=>"IN","RUSSIA"=>"RU",_=>normalized};
        return Regions.Contains(normalized)?normalized:throw new ArgumentException("Unknown firmware region; specify a region explicitly.");
    }
    private static void ValidateAndroid(int major)
    {
        if(major<9||major>19)throw new ArgumentException("Unsupported Android version for Xiaomi release-code matching.");
    }
    public static XiaomiFirmwareCandidate[] Parse(string codename,string html)
    {
        string device=Device(codename);
        if(html.Length>PageLimit)throw new InvalidDataException("Firmware catalog is too large.");
        var candidates=new Dictionary<string,XiaomiFirmwareCandidate>(StringComparer.Ordinal);
        foreach(Match link in LinkPattern.Matches(html))
        {
            if(!Uri.TryCreate(new Uri("https://"+Host+"/"),WebUtility.HtmlDecode(link.Groups["url"].Value),out Uri? uri)||
               uri.Scheme!="https"||!uri.IsDefaultPort||uri.Host!=Host||uri.UserInfo.Length!=0||
               uri.Query.Length!=0||uri.Fragment.Length!=0)continue;
            string[] parts=uri.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(parts.Length!=4||parts[0]!="firmware"||parts[1]!=device||parts[2]!="stable")continue;
            Match version=VersionPattern.Match(parts[3]);
            if(!version.Success||!Regions.Contains(version.Groups["region"].Value))continue;
            int android=9+version.Groups["android"].Value[0]-'P';
            // Android skipped the letters after Z; only explicitly supported codes are accepted here.
            candidates.TryAdd(parts[3],new(device,version.Groups["region"].Value,android,parts[3],
                new Uri("https://"+Host+"/firmware/"+device+"/stable/"+parts[3]+"/")));
        }
        return candidates.Values.ToArray();
    }
    public static XiaomiFirmwareSearch Select(string codename,string region,int androidMajor,string? requiredVersion,
        IEnumerable<XiaomiFirmwareCandidate> candidates,bool archiveRead=false,string? archiveWarning=null)
    {
        string device=Device(codename),market=Region(region);
        ValidateAndroid(androidMajor);
        string? exact=string.IsNullOrWhiteSpace(requiredVersion)?null:requiredVersion.Trim().ToUpperInvariant();
        if(exact!=null&&!VersionPattern.IsMatch(exact))throw new ArgumentException("Invalid exact firmware version.");
        var filtered=candidates.Where(c=>c.Codename==device&&c.Region==market&&c.AndroidMajor==androidMajor&&
            (exact==null||c.Version==exact)).DistinctBy(c=>c.Version)
            .OrderByDescending(c=>Version.Parse(VersionPattern.Match(c.Version).Groups["number"].Value))
            .ThenBy(c=>c.Version,StringComparer.Ordinal).ToArray();
        // Do not rank different product identities against each other.
        var identities=filtered.Select(c=>VersionPattern.Match(c.Version).Groups["product"].Value).Distinct().Count();
        return new(device,market,androidMajor,exact,filtered,identities==1?filtered.FirstOrDefault():null,archiveRead,archiveWarning);
    }
    public static async Task<XiaomiFirmwareSearch> SearchAsync(string codename,string region,int androidMajor,
        string? requiredVersion=null,CancellationToken token=default)
    {
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All};
        using var http=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(30)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RomForge/1.0");
        return await SearchWithClientAsync(http,codename,region,androidMajor,requiredVersion,token).ConfigureAwait(false);
    }
    internal static async Task<XiaomiFirmwareSearch> SearchWithClientAsync(HttpClient http,string codename,string region,int androidMajor,
        string? requiredVersion,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string device=Device(codename);
        _=Select(device,region,androidMajor,requiredVersion,[]);
        var latest=Parse(device,await ReadPageAsync(http,new Uri("https://"+Host+"/firmware/"+device+"/"),token).ConfigureAwait(false));
        var all=latest;
        bool archiveRead=false;
        string? warning=null;
        try
        {
            var archive=Parse(device,await ReadPageAsync(http,new Uri("https://"+Host+"/archive/firmware/"+device+"/"),token).ConfigureAwait(false));
            archiveRead=archive.Length>0;
            if(!archiveRead)warning="Archive returned no recognized release links; historical coverage is unknown.";
            all=latest.Concat(archive).ToArray();
        }
        catch(HttpRequestException ex){warning="Archive unavailable: "+ex.Message;}
        catch(InvalidDataException ex){warning=ex.Message;}
        catch(OperationCanceledException) when(!token.IsCancellationRequested){warning="Archive request timed out.";}
        if(all.Length==0)throw new InvalidDataException("No recognized stable release links; device or catalog format may be unsupported.");
        return Select(device,region,androidMajor,requiredVersion,all,archiveRead,warning);
    }
    internal static async Task<string> ReadPageAsync(HttpClient http,Uri uri,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentLength>PageLimit)throw new InvalidDataException("Firmware page exceeds size limit.");
        using var input=await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var data=new MemoryStream();
        byte[] buffer=new byte[32768];
        int n;
        while((n=await input.ReadAsync(buffer.AsMemory(),deadline.Token).ConfigureAwait(false))!=0)
        {
            if(data.Length+n>PageLimit)throw new InvalidDataException("Firmware page exceeds size limit.");
            data.Write(buffer,0,n);
        }
        return Encoding.UTF8.GetString(data.ToArray());
    }
}
