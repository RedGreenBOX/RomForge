namespace RomForge.Core;

public sealed record ComponentReviewTask(string Area,string Priority,string Partition,string Path,string Subject,
    string EvidenceStatus,string Recommendation,IReadOnlyList<string> Candidates);
public sealed record ComponentReviewReport(string Status,int TotalTasks,int HighPriority,int OmittedTasks,
    IReadOnlyList<ComponentReviewTask> Tasks,bool CompatibilityVerified,bool FlashEnabled);

/// <summary>Turn static observations into bounded, file-specific manual review tasks.
/// Missing evidence is not proof of failure; no executable, service or policy is modified.</summary>
public static class ProjectComponentReview
{
    public static ComponentReviewReport Generate(CompatibilityReport report,IReadOnlyList<string> partitionOrder,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(report.FlashEnabled||report.CompatibilityVerified||partitionOrder.Count!=report.Workspaces||
            partitionOrder.Count is <2 or >16||partitionOrder.Distinct(StringComparer.Ordinal).Count()!=partitionOrder.Count)
            throw new InvalidDataException("Invalid component review mapping.");
        var high=new List<ComponentReviewTask>();var other=new List<ComponentReviewTask>();
        const int limit=2000;
        int total=0,highTotal=0;
        void Add(string area,string priority,string partition,string path,string subject,string status,string recommendation,
            IReadOnlyList<string>? candidates=null)
        {
            token.ThrowIfCancellationRequested();
            total=checked(total+1);
            var target=priority=="high"?high:other;
            if(priority=="high")highTotal=checked(highTotal+1);
            if(target.Count<limit)target.Add(new(area,priority,partition,path,subject,status,recommendation,candidates??[]));
        }
        string Partition(int i)=>i>=0&&i<partitionOrder.Count?partitionOrder[i]:
            throw new InvalidDataException("ELF workspace index outside reviewed mapping.");
        if(report.Elf is { } elf)
        {
            if(elf.Workspaces!=partitionOrder.Count)throw new InvalidDataException("ELF workspace mapping mismatch.");
            foreach(var d in elf.Dependencies)
            {
                token.ThrowIfCancellationRequested();
                if(d.Status=="candidate-found")continue;
                string recommendation=d.Status switch
                {
                    "not-observed"=>"Review the corresponding ABI library inventory and the target linker namespace; a provider outside scanned inputs may exist.",
                    "multiple-candidates"=>"Resolve which matching provider is visible to this consumer under the target linker configuration.",
                    _=>"Collect missing dependency evidence and repeat the bounded scan."
                };
                var candidates=d.Candidates.Take(8).Select(c=>Partition(c.Workspace)+":"+c.Path).ToArray();
                Add("elf","review",Partition(d.Workspace),d.Consumer,d.Needed,d.Status,recommendation,candidates);
            }
            if(!elf.ScanComplete)
                Add("elf","review","all","/","dependency coverage","incomplete","Review scan issues and unsupported or omitted paths before interpreting absence.");
        }
        else Add("elf","review","all","/","dependency coverage","not-scanned","Run ELF diagnostics with a sufficient evidence budget.");
        if(report.Init is { } init)
        {
            foreach(var f in init.Findings)
            {
                token.ThrowIfCancellationRequested();
                string recommendation=f.Code switch
                {
                    "duplicate-service"=>"Compare the service declarations and import/load order, including override semantics.",
                    "executable-not-observed"=>"Verify the service executable in the matching target partition and its runtime mount mapping.",
                    "executable-mode-review"=>"Compare file type, executable mode and ownership with the corresponding target image.",
                    "executable-symlink"=>"Inspect the link target within the complete target filesystem; this scan does not follow links.",
                    "reference-not-observed"=>"Review the declared init reference against the complete service/interface/class inventory.",
                    "oplus-service-candidate"=>"Review vendor-specific service requirements and the matching target implementation; no automatic removal.",
                    "dynamic-reference" or "executable-dynamic"=>"Resolve the property-dependent declaration with target runtime evidence.",
                    _=>"Review the reported init declaration in the context of the target startup sequence."
                };
                Add("init","review",f.Partition,f.Path,"line "+f.Line+": "+f.Detail,f.Code,recommendation);
            }
        }
        else Add("init","review","all","/","init coverage","not-scanned","Collect init declarations and their matching target executables.");
        foreach(var matrix in report.Hal)
        foreach(var hal in matrix.Report.Hals)
        {
            token.ThrowIfCancellationRequested();
            if(hal.Status=="observed-match"||hal.Status=="optional-not-observed")continue;
            Add("hal",hal.Status=="name-not-observed"?"high":"review",matrix.Partition,matrix.Path,
                hal.Format+":"+hal.Name,hal.Status,
                "Review the corresponding target HAL declaration, implementation and matrix selection with full VINTF validation.",
                hal.Details.Take(8).ToArray());
        }
        foreach(var f in report.Findings)
        {
            token.ThrowIfCancellationRequested();
            if(f.Area=="hal"&&f.Status is ("coverage-incomplete" or "providers-unknown" or "role-review"))
                Add("hal","review",f.Partition,f.Path,f.Detail,f.Status,"Collect matching framework and device VINTF evidence.");
            else if(f.Area=="kernel"&&f.Status is ("architecture-mismatch" or "release-mismatch" or "release-unknown"))
                Add("kernel",f.Status=="release-unknown"?"review":"high",f.Partition,f.Path,f.Detail,f.Status,
                    "Compare the module with the target kernel architecture, release and ABI evidence.");
            else if(f.Area=="selinux"&&f.Status is ("mapping-not-observed" or "type-not-observed" or "version-unknown" or "policy-unknown"))
                Add("selinux","review",f.Partition,f.Path,f.Detail,f.Status,
                    "Validate the matching target policy and mappings with standard SELinux tooling; preserve enforcing policy.");
        }
        token.ThrowIfCancellationRequested();
        var tasks=high.Concat(other).Take(limit).ToArray();
        return new("MANUAL_COMPONENT_REVIEW",total,highTotal,total-tasks.Length,tasks,false,false);
    }
}
