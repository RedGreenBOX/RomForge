namespace RomForge.Core;

public sealed record AdaptationFindingDelta(string Area,string Status,int Before,int After);
public sealed record AdaptationDiagnosticComparison(string Status,ProjectCompatibilityResult Before,
    ProjectCompatibilityResult After,IReadOnlyList<AdaptationFindingDelta> Counts,
    int AddedObservations,int NoLongerObserved,bool CompatibilityVerified,bool FlashEnabled);

/// <summary>Review diagnostics on original and selected text-patched copies. No installation verdict.</summary>
public static class ProjectAdaptationReview
{
    public static AdaptationDiagnosticComparison Compare(ProjectWorkspaceSet set,
        ProjectSuperRecipePlan original,ProjectAdaptationPreview selected,long maxElfBytes,long maxEvidenceBytes,
        CancellationToken token=default,Action<int,int,string>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        var a=original.Preview.Recipe;var b=selected.Plan.Preview.Recipe;
        if(original.FlashEnabled||selected.FlashEnabled||selected.Plan.FlashEnabled||
            selected.Choices is not {Count:>0}||a.Partitions.Any(j=>j.Patch!=null)||
            !b.Partitions.Any(j=>j.Patch!=null)||a.SourceSha256!=b.SourceSha256||
            original.SourceSuper!=selected.Plan.SourceSuper||a.Slot!=b.Slot||
            a.Partitions.Count!=b.Partitions.Count)
            throw new InvalidDataException("A fresh original and selected text adaptation are required.");
        for(int i=0;i<a.Partitions.Count;i++)
        {
            var x=a.Partitions[i];var y=b.Partitions[i];
            if(x.Partition!=y.Partition||x.Workspace!=y.Workspace||
                x.Rebuild!=(y.Rebuild with{MaxContentBytes=x.Rebuild.MaxContentBytes})||
                y.Patch?.Edits.Any(e=>e.Text==null||e.Bytes!=null)==true)
                throw new InvalidDataException("Adaptation changed the reviewed build mapping.");
        }
        progress?.Invoke(0,2,"before");
        var before=ProjectCompatibility.Analyze(set,original,maxElfBytes,maxEvidenceBytes,token);
        progress?.Invoke(1,2,"after");
        var after=ProjectCompatibility.Analyze(set,selected.Plan,maxElfBytes,maxEvidenceBytes,token);
        // Keep observations, not an inferred compatibility score. A disappearance can be a coverage change.
        Dictionary<(string Area,string Status),int> Counts(ProjectCompatibilityResult r)
        {
            var result=new Dictionary<(string,string),int>();
            void Add(string area,string status,int count=1)
            {var key=(area,status);result[key]=checked(result.GetValueOrDefault(key)+count);}
            foreach(var f in r.Report.Findings){token.ThrowIfCancellationRequested();Add(f.Area,f.Status);}
            foreach(var h in r.Report.Hal)
            foreach(var f in h.Report.Hals){token.ThrowIfCancellationRequested();Add("hal-matrix",f.Status);}
            if(r.Report.Elf!=null)
            {
                foreach(var f in r.Report.Elf.Dependencies){token.ThrowIfCancellationRequested();Add("elf",f.Status);}
                Add("elf-coverage",r.Report.Elf.ScanComplete?"complete":"incomplete");
            }
            if(r.Report.Init!=null)
                foreach(var f in r.Report.Init.Findings){token.ThrowIfCancellationRequested();Add("init",f.Code);}
            return result;
        }
        var xCounts=Counts(before);var yCounts=Counts(after);
        var counts=xCounts.Keys.Union(yCounts.Keys).OrderBy(k=>k.Area,StringComparer.Ordinal)
            .ThenBy(k=>k.Status,StringComparer.Ordinal)
            .Select(k=>new AdaptationFindingDelta(k.Area,k.Status,xCounts.GetValueOrDefault(k),yCounts.GetValueOrDefault(k))).ToArray();
        var beforeFindings=before.Report.Findings.ToHashSet();
        var afterFindings=after.Report.Findings.ToHashSet();
        token.ThrowIfCancellationRequested();
        progress?.Invoke(2,2,"complete");
        return new("STATIC_BEFORE_AFTER_REVIEW",before,after,counts,
            afterFindings.Count(f=>!beforeFindings.Contains(f)),beforeFindings.Count(f=>!afterFindings.Contains(f)),false,false);
    }

    public static void SaveSession(string output,ProjectSuperRecipePlan original,ProjectAdaptationPreview selected,
        AdaptationDiagnosticComparison comparison,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(original.FlashEnabled||selected.FlashEnabled||comparison.FlashEnabled||comparison.CompatibilityVerified||
            comparison.Status!="STATIC_BEFORE_AFTER_REVIEW"||comparison.Before.PatchedInputs||!comparison.After.PatchedInputs||
            comparison.Before.SourceSuperSha256!=original.Preview.Recipe.SourceSha256||
            comparison.After.SourceSuperSha256!=selected.Plan.Preview.Recipe.SourceSha256)
            throw new InvalidDataException("Invalid adaptation review session.");
        output=PipelinePaths.NewDirectory(output);
        string temporary=output+"."+Guid.NewGuid().ToString("N")+".partial";
        Directory.CreateDirectory(temporary);
        try
        {
            PipelineRecipeGenerator.SaveRecipe(Path.Combine(temporary,"original-recipe.json"),original.Preview);
            token.ThrowIfCancellationRequested();
            PipelineRecipeGenerator.SaveRecipe(Path.Combine(temporary,"selected-recipe.json"),selected.Plan.Preview);
            ProjectFiles.WriteNew(Path.Combine(temporary,"selected-proposals.json"),selected.Choices);
            token.ThrowIfCancellationRequested();
            ProjectFiles.WriteNew(Path.Combine(temporary,"before-after.json"),comparison);
            token.ThrowIfCancellationRequested();
            Directory.Move(temporary,output);
        }
        finally{if(Directory.Exists(temporary))Directory.Delete(temporary,true);}
    }
}
