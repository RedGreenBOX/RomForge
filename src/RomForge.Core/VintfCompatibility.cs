using System.Globalization;
namespace RomForge.Core;
public sealed record HalComparison(string Name,string Format,string Status,IReadOnlyList<string> Details);
public sealed record VintfCompatibilityReport(int Requirements,int ObservedMatches,int Missing,int Unknown,
    bool CompatibilityVerified,IReadOnlyList<HalComparison> Hals);

/// <summary>Conservative explicit HAL matching, not the Android libvintf compatibility algorithm.</summary>
public static class VintfCompatibility
{
    public static VintfCompatibilityReport Compare(VintfDocument matrix,IReadOnlyList<VintfDocument> manifests)
    {
        if(matrix.Kind!="compatibility-matrix"||manifests.Count is <1 or >64||manifests.Any(m=>m.Kind!="manifest"))
            throw new InvalidDataException("A matrix and one or more manifests are required.");
        if(manifests.Sum(m=>(long)m.Hals.Count)>100000)throw new InvalidDataException("HAL inventory limit exceeded.");
        var providers=manifests.SelectMany(m=>m.Hals).ToLookup(h=>(h.Name,h.Format));
        var rows=new List<HalComparison>();
        foreach(var required in matrix.Hals)
        {
            var offered=providers[(required.Name,required.Format)].ToArray();
            var details=new List<string>();string status;
            if(required.Format is not ("aidl" or "hidl"))
                status="unsupported-format";
            else if(offered.Length==0)
            {
                // Optional semantics vary with matrix level/Android release.
                status=required.Optional==true?"optional-not-observed":"name-not-observed";
            }
            else if(offered.Length!=1||offered.Any(h=>h.Override)||required.Override)
                status="merge-required";
            else
            {
                var actual=offered[0];
                if(required.Versions.Count==0||actual.Versions.Count==0||
                    !required.Versions.All(v=>Parse(required.Format,v,out _,out _,out _))||
                    !actual.Versions.All(v=>Parse(required.Format,v,out _,out int lo,out int hi)&&lo==hi))
                    details.Add("Version declarations missing or unsupported.");
                else
                {
                    bool match=required.Versions.Any(r=>
                    {
                        Parse(required.Format,r,out int major,out int low,out int high);
                        return actual.Versions.Any(a=>
                        {
                            Parse(required.Format,a,out int m,out int l,out _);
                            // Observe explicit range membership only; do not infer
                            // HIDL minor-version inheritance or AIDL backwards compatibility.
                            return m==major&&l>=low&&l<=high;
                        });
                    });
                    if(!match)details.Add("No explicitly matching version observed.");
                }
                if(required.Instances.Count==0)details.Add("No explicit required instance.");
                foreach(string instance in required.Instances)
                {
                    if(instance.Contains("[regex]",StringComparison.Ordinal)||instance.StartsWith('@')||
                        instance.Count(c=>c=='/')!=1||instance.Any(char.IsWhiteSpace))
                        details.Add("Instance syntax requires libvintf: "+instance);
                    else if(!actual.Instances.Contains(instance,StringComparer.Ordinal))
                        details.Add("Exact instance not observed: "+instance);
                }
                if(required.Format=="hidl")details.Add("HIDL version/instance inheritance and FQName normalization not evaluated.");
                status=details.Count==0?"observed-match":"needs-review";
            }
            rows.Add(new(required.Name,required.Format,status,details.AsReadOnly()));
        }
        int matches=rows.Count(r=>r.Status=="observed-match"),missing=rows.Count(r=>r.Status=="name-not-observed");
        return new(rows.Count,matches,missing,rows.Count-matches-missing,false,rows.AsReadOnly());
    }
    private static bool Parse(string format,string value,out int major,out int low,out int high)
    {
        major=low=high=0;
        if(value.Length is <1 or >32)return false;
        string[] range=value.Split('-');if(range.Length>2)return false;
        bool Number(string s,out int n)=>int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out n)&&n>=0;
        if(format=="hidl")
        {
            var version=range[0].Split('.');
            if(version.Length!=2||!Number(version[0],out major)||!Number(version[1],out low))return false;
        }
        else if(format=="aidl"){if(!Number(range[0],out low)||low==0)return false;}
        else return false;
        high=low;return range.Length==1||Number(range[1],out high)&&high>=low;
    }
}
