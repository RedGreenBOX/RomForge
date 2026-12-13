namespace RomForge.Core;

public sealed record ProjectCompatibilityArea(string Area,int Findings,int ExplicitMismatches,
    IReadOnlyDictionary<string,int> StatusCounts);
public sealed record ProjectCompatibilityResult(string Status,string SourceSuperSha256,bool PatchedInputs,
    IReadOnlyList<string> ImageOnlyPartitions,IReadOnlyList<ProjectCompatibilityArea> Areas,
    CompatibilityReport Report,bool CompatibilityVerified,bool FlashEnabled,ComponentReviewReport? ComponentReview=null);

/// <summary>Inspect the reviewed project inputs, including selected text patches on temporary copies.
/// Static observations cannot establish runtime compatibility or installation safety.</summary>
public static class ProjectCompatibility
{
    public static ProjectCompatibilityResult Analyze(ProjectWorkspaceSet set,ProjectSuperRecipePlan plan,
        long maxElfBytes,long maxEvidenceBytes,CancellationToken token=default,
        Action<int,int,string>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        var recipe=plan.Preview.Recipe;
        if(set.Status!="REVIEW_WORKSPACES"||set.FlashEnabled||plan.FlashEnabled||
            recipe.Partitions.Count is <2 or >16||maxElfBytes<0||maxEvidenceBytes<=0)
            throw new InvalidDataException("A reviewed framework/device plan with bounded diagnostic inputs is required.");
        string root=Path.GetFullPath(set.Directory);
        string temporary=PipelinePaths.NewDirectory(Path.Combine(root,".diagnostics-"+Guid.NewGuid().ToString("N")));
        var inputs=new List<CompatibilityWorkspace>();
        bool patched=false;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(temporary);
        try
        {
            foreach(var job in recipe.Partitions)
            {
                token.ThrowIfCancellationRequested();
                string workspace=Path.GetFullPath(job.Workspace);
                var row=set.Partitions.SingleOrDefault(r=>r.Workspace!=null&&
                    r.Workspace==r.Partition.ToLowerInvariant()&&
                    Path.Combine(root,r.Workspace)==workspace);
                if(row==null||row.Status!="workspace-complete"||row.Role is not ("base" or "donor")||
                    !seen.Add(row.Partition)||row.ManifestSha256!=job.Rebuild.ManifestSha256||
                    job.Partition!=job.Rebuild.Partition)
                    throw new InvalidDataException("Diagnostic workspace mapping changed: "+job.Partition);
                string sha=SuperBuildRecipe.Digest(job.Rebuild.ManifestSha256);
                _=ImageWorkspace.ReadManifest(workspace,sha,token);
                progress?.Invoke(inputs.Count,recipe.Partitions.Count+1,job.Partition);
                if(job.Patch!=null)
                {
                    if(job.Patch.ManifestSha256!=sha||job.Patch.MaxBytes>job.Rebuild.MaxContentBytes)
                        throw new InvalidDataException("Diagnostic patch exceeds reviewed bounds.");
                    var copy=WorkspacePatchExecutor.Apply(workspace,Path.Combine(temporary,row.Workspace!),job.Patch,token);
                    workspace=copy.Directory;sha=copy.ManifestSha256;patched=true;
                }
                inputs.Add(new(job.Partition,row.Role=="donor"?"framework":"device",workspace,sha));
            }
            progress?.Invoke(inputs.Count,recipe.Partitions.Count+1,"static-analysis");
            // No guessed kernel version or configuration; these remain explicitly unknown.
            var report=FirmwareCompatibility.Analyze(new(1,inputs,maxElfBytes,maxEvidenceBytes,null,null,null,false,true),token);
            var areas=report.Findings.GroupBy(f=>f.Area,StringComparer.Ordinal).OrderBy(g=>g.Key,StringComparer.Ordinal)
                .Select(g=>new ProjectCompatibilityArea(g.Key,g.Count(),
                    g.Count(f=>f.Status is "architecture-mismatch" or "release-mismatch"),
                    g.GroupBy(f=>f.Status,StringComparer.Ordinal).ToDictionary(s=>s.Key,s=>s.Count(),StringComparer.Ordinal))).ToArray();
            token.ThrowIfCancellationRequested();
            return new("STATIC_PROJECT_REVIEW",recipe.SourceSha256,patched,plan.ImageOnlyPartitions,
                areas,report,false,false,ProjectComponentReview.Generate(report,inputs.Select(i=>i.Partition).ToArray(),token));
        }
        finally{Directory.Delete(temporary,true);}
    }
    public static void SaveReport(string path,ProjectCompatibilityResult report)=>ProjectFiles.WriteNew(path,report);
}
