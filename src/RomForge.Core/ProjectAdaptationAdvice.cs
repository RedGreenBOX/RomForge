namespace RomForge.Core;

public sealed record AdaptationAdvice(string Area,string Priority,string Code,int Observations,
    string Recommendation);
public sealed record ProjectAdaptationAdviceReport(string Status,IReadOnlyList<AdaptationAdvice> Items,
    bool CompatibilityVerified,bool FlashEnabled);

/// <summary>Summarize observed mismatches and evidence gaps. Never change kernel, firmware, or security policy.</summary>
public static class ProjectAdaptationAdvice
{
    public static ProjectAdaptationAdviceReport Generate(CompatibilityReport report,
        IReadOnlyList<BootCompatibilityFinding> boot,IReadOnlyList<FinalScanOmission> omissions,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var rows=new List<AdaptationAdvice>();
        void Add(string area,string priority,string code,int count,string message)
        {
            token.ThrowIfCancellationRequested();
            if(count>0)rows.Add(new(area,priority,code,count,message));
        }
        int CountBoot(string area,string status)=>boot.Count(f=>f.Area==area&&f.Status==status);
        int Count(string area,params string[] statuses)=>report.Findings.Count(f=>f.Area==area&&statuses.Contains(f.Status,StringComparer.Ordinal));
        Add("kernel","high","filesystem-disabled",CountBoot("kernel-filesystem","disabled"),
            "Review target kernel filesystem support and select a compatible image format; confirm the target configuration before rebuilding.");
        Add("kernel","review","filesystem-support-unknown",CountBoot("kernel-filesystem","unknown")+CountBoot("kernel-filesystem","module"),
            "Obtain the target kernel configuration and confirm filesystem availability during early boot.");
        Add("boot","high","first-stage-format-mismatch",CountBoot("first-stage-mount","format-mismatch"),
            "Review the original first-stage mount mapping and final filesystem format together. Preserve verified boot and mount security settings.");
        Add("boot","review","mount-evidence-incomplete",CountBoot("first-stage-mount","mapping-unknown")+CountBoot("first-stage-mount","format-unknown"),
            "Collect an unambiguous target mount table and slot mapping.");
        Add("kernel","high","module-release-mismatch",CountBoot("module-release","release-mismatch"),
            "Use modules built for the corresponding target kernel and check release, exported symbols and ABI.");
        Add("kernel","high","module-architecture-mismatch",Count("kernel","architecture-mismatch"),
            "Review module architecture against the target platform.");
        Add("kernel","review","module-release-unknown",CountBoot("module-release","release-unknown"),
            "Collect kernel release evidence and corresponding module metadata.");
        var named=report.Modules.Where(m=>!string.IsNullOrWhiteSpace(m.Info.Name))
            .Select(m=>m.Info.Name!.Replace('-','_')).ToHashSet(StringComparer.Ordinal);
        int dependencies=report.Modules.Sum(m=>m.Info.Depends.Select(d=>d.Replace('-','_')).Distinct(StringComparer.Ordinal)
            .Count(d=>!named.Contains(d)));
        Add("kernel","review","module-dependency-not-observed",dependencies,
            "Check module dependencies against the complete target module inventory and built-in modules; absence from the scan is not proof of failure.");
        Add("hal","high","hal-requirements-not-observed",report.Hal.Sum(h=>h.Report.Missing),
            "Review required and provided HAL versions and instances using the target framework/device manifests and full VINTF validation.");
        Add("hal","review","hal-evidence-incomplete",report.Hal.Sum(h=>h.Report.Unknown)+Count("hal","coverage-incomplete","providers-unknown","role-review"),
            "Collect missing manifests and compatibility matrices; resolve merge and FCM selection before judging compatibility.");
        Add("selinux","review","policy-evidence-incomplete",Count("selinux","mapping-not-observed","type-not-observed","version-unknown","policy-unknown"),
            "Validate the matching platform/vendor policy and mappings with standard SELinux tooling; retain enforcing policy.");
        Add("coverage","review","partitions-not-scanned",omissions.Count,
            "Inspect excluded partitions and reference images separately; the static report has incomplete coverage.");
        rows.Add(new("runtime","required","runtime-unverified",1,
            "Confirm full platform compatibility, AVB trust, and actual device behavior independently. This report does not authorize installation."));
        return new("STATIC_ADAPTATION_REVIEW",rows.AsReadOnly(),false,false);
    }
}
