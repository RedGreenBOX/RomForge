namespace RomForge.Core;

public sealed record FinalPartitionEvidence(string Partition,string Role,long ImageBytes,string ImageSha256,
    long ContentBytes,int Entries,bool TraversalComplete,int IncompleteEntries);
public sealed record ProjectFinalCompatibilityReport(string Status,string SuperSha256,uint Slot,
    IReadOnlyList<FinalPartitionEvidence> Scanned,IReadOnlyList<string> NotScanned,
    CompatibilityReport Report,bool CompatibilityVerified,bool FlashEnabled,
    IReadOnlyList<ReferenceBootObservation>? Boot=null);

/// <summary>Static evidence from the actual logical filesystems inside a completed experimental Super.
/// Only explicitly mapped rebuilt partitions are examined. No runtime or flashing approval.</summary>
public static class ProjectFinalCompatibility
{
    public static async Task<ProjectFinalCompatibilityReport> AnalyzeAsync(PortExecutionResult review,
        ProjectSuperRecipePlan plan,PortPipelineResult built,long maxElfBytes,long maxEvidenceBytes,
        CancellationToken token=default,Action<int,int,string>? progress=null)
    {
        token.ThrowIfCancellationRequested();
        var recipe=plan.Preview.Recipe;
        if(review.Status!="REVIEW_WORKSPACE"||review.FlashEnabled||plan.FlashEnabled||built.FlashEnabled||
            built.Status!="EXPERIMENTAL_SUPER"||built.SuperFile!="super.img"||
            built.SuperBytes<=0||built.SuperBytes>recipe.MaxSuperBytes||
            recipe.Partitions.Count is <2 or >16||maxElfBytes<0||maxEvidenceBytes<=0)
            throw new InvalidDataException("A completed experimental Super with 2–16 mapped workspaces is required.");
        string directory=Path.GetFullPath(built.Directory),super=Path.Combine(directory,"super.img");
        string pin=SuperBuildRecipe.Digest(built.SuperSha256);
        ImageWorkspace.Ordinary(super);
        using var source=new FileStream(super,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length!=built.SuperBytes||PipelinePaths.HashStream(source,token)!=pin)
            throw new InvalidDataException("Final Super digest mismatch.");
        var metadata=SuperMetadataReader.Read(source,recipe.Slot);
        if(metadata.BackupUsed||metadata.Geometry.BackupUsed)
            throw new InvalidDataException("Degraded final Super metadata.");
        var results=built.Partitions.ToDictionary(p=>p.Partition,StringComparer.Ordinal);
        var selected=recipe.Partitions.Select(j=>j.Partition).ToHashSet(StringComparer.Ordinal);
        if(selected.Count!=recipe.Partitions.Count||results.Count!=selected.Count||
            results.Keys.Any(n=>!selected.Contains(n)))
            throw new InvalidDataException("Final partition mapping mismatch.");
        string temporary=PipelinePaths.NewDirectory(Path.Combine(directory,".final-diagnostics-"+Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(temporary);
        try
        {
            var inputs=new List<CompatibilityWorkspace>();var evidence=new List<FinalPartitionEvidence>();
            long exported=0;
            foreach(var job in recipe.Partitions)
            {
                token.ThrowIfCancellationRequested();
                string name=job.Partition;
                if(name.Length is <1 or >64||!name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                    job.Rebuild.Partition!=name||job.Rebuild.MaxContentBytes<0||
                    job.Rebuild.MaxContentBytes>recipe.MaxTotalContentBytes-exported)
                    throw new InvalidDataException("Invalid final scan partition or budget.");
                string mount=job.Rebuild.MountPoint;
                var original=review.Partitions.SingleOrDefault(r=>mount=="/"+r.Partition&&
                    (name==r.Partition||name==r.Partition+"_a"||name==r.Partition+"_b"));
                if(original==null||original.Role is not ("base" or "donor"))
                    throw new InvalidDataException("Final diagnostic role is not established: "+name);
                var part=metadata.Partitions.SingleOrDefault(p=>p.Name==name)
                    ??throw new InvalidDataException("Missing final partition: "+name);
                var expected=results[name];
                if(expected.Signing!=null||expected.SignedImage!=null||expected.ImageBytes<=0||
                    part.SizeBytes!=(ulong)expected.ImageBytes||part.SizeBytes>(ulong)job.Rebuild.MaxImageBytes)
                    throw new InvalidDataException("Final partition size or signing mismatch.");
                progress?.Invoke(evidence.Count,recipe.Partitions.Count+1,name);
                string extracted=Path.Combine(temporary,name+".img");
                await using(var file=new FileStream(extracted,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    await SuperPartitionExtractor.CopyAsync(source,part,file,token);
                string digest=PipelinePaths.Hash(extracted,token);
                if(digest!=SuperBuildRecipe.Digest(expected.ImageSha256))
                    throw new InvalidDataException("Final logical partition hash mismatch: "+name);
                string workspace=Path.Combine(temporary,name);
                WorkspaceManifest manifest;
                using(var input=File.OpenRead(extracted))
                    manifest=ImageWorkspace.Export(input,workspace,job.Rebuild.MaxContentBytes,token);
                File.Delete(extracted);
                if(manifest.Format!=(job.Rebuild.Format=="erofs"?"EROFS":"EXT"))
                    throw new InvalidDataException("Final filesystem format mismatch: "+name);
                exported=checked(exported+manifest.ContentBytes);
                int incomplete=manifest.Entries.Count(e=>e.XattrStatus!="read"||e.Xattrs==null||
                    (e.Node.Type switch{0x4000=>e.ContentStatus!="directory",0x8000=>e.ContentStatus!="exported",
                        0xa000=>e.ContentStatus!="link-recorded",_=>true}));
                string role=original.Role=="donor"?"framework":"device";
                string sha=PipelinePaths.Hash(Path.Combine(workspace,"workspace.json"),token);
                inputs.Add(new(name,role,workspace,sha));
                evidence.Add(new(name,role,expected.ImageBytes,digest,manifest.ContentBytes,manifest.Entries.Count,
                    manifest.TraversalComplete,incomplete));
            }
            progress?.Invoke(evidence.Count,recipe.Partitions.Count+1,"final-static-analysis");
            var report=FirmwareCompatibility.Analyze(new(1,inputs,maxElfBytes,maxEvidenceBytes,null,null,null,false,true),token);
            source.Position=0;
            if(source.Length!=built.SuperBytes||PipelinePaths.HashStream(source,token)!=pin)
                throw new InvalidDataException("Final Super changed during analysis.");
            var omitted=metadata.Partitions.Where(p=>!selected.Contains(p.Name)).Select(p=>p.Name)
                .Concat(plan.ImageOnlyPartitions).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var boot=ProjectBootEvidence.Analyze(review,plan.ImageOnlyPartitions,token);
            return new("STATIC_FINAL_IMAGE_REVIEW",pin,recipe.Slot,evidence.AsReadOnly(),omitted,report,false,false,boot);
        }
        finally{Directory.Delete(temporary,true);}
    }
}
