namespace RomForge.Core;

public sealed record FinalPartitionEvidence(string Partition,string Role,long ImageBytes,string ImageSha256,
    long ContentBytes,int Entries,bool TraversalComplete,int IncompleteEntries,bool Rebuilt=true,string? Format=null);
public sealed record ProjectFinalCompatibilityReport(string Status,string SuperSha256,uint Slot,
    IReadOnlyList<FinalPartitionEvidence> Scanned,IReadOnlyList<string> NotScanned,
    CompatibilityReport Report,bool CompatibilityVerified,bool FlashEnabled,
    IReadOnlyList<ReferenceBootObservation>? Boot=null,IReadOnlyList<FinalScanOmission>? Omissions=null,
    IReadOnlyList<BootCompatibilityFinding>? BootFindings=null,ProjectAdaptationAdviceReport? AdaptationAdvice=null,
    ComponentReviewReport? ComponentReview=null);
public sealed record FinalScanOmission(string Partition,string Reason);

/// <summary>Static evidence from the actual logical filesystems inside a completed experimental Super.
/// Rebuilt and supported unambiguous unchanged OS partitions are examined. No runtime or flashing approval.</summary>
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
                    manifest.TraversalComplete,incomplete,true,manifest.Format));
            }
            var omissions=new List<FinalScanOmission>();
            string originalSuper=Path.GetFullPath(plan.SourceSuper);
            ImageWorkspace.Ordinary(originalSuper);
            using var originalStream=new FileStream(originalSuper,FileMode.Open,FileAccess.Read,FileShare.Read);
            string sourcePin=SuperBuildRecipe.Digest(recipe.SourceSha256);
            if(originalStream.Length>recipe.MaxSuperBytes||PipelinePaths.HashStream(originalStream,token)!=sourcePin)
                throw new InvalidDataException("Original Super digest mismatch.");
            var originalMetadata=SuperMetadataReader.Read(originalStream,recipe.Slot);
            if(originalMetadata.BackupUsed||originalMetadata.Geometry.BackupUsed)
                throw new InvalidDataException("Degraded original Super metadata.");
            string Canonical(string name)=>name.EndsWith("_a",StringComparison.Ordinal)||name.EndsWith("_b",StringComparison.Ordinal)?name[..^2]:name;
            foreach(var part in metadata.Partitions.Where(p=>!selected.Contains(p.Name)))
            {
                token.ThrowIfCancellationRequested();
                string name=part.Name,canonical=Canonical(name);
                string? role=canonical switch
                {
                    "system" or "system_ext" or "product" or "system_dlkm"=>"framework",
                    "vendor" or "odm" or "vendor_dlkm" or "odm_dlkm"=>"device",
                    _=>null
                };
                if(part.SizeBytes==0||role==null||metadata.Partitions.Count(p=>p.SizeBytes>0&&Canonical(p.Name)==canonical)!=1)
                {omissions.Add(new(name,"empty, unknown role or ambiguous slot"));continue;}
                if(inputs.Count>=16||part.SizeBytes>(ulong)Math.Max(0,recipe.MaxSuperBytes-exported))
                {omissions.Add(new(name,"diagnostic workspace or byte budget"));continue;}
                var originalPart=originalMetadata.Partitions.SingleOrDefault(p=>p.Name==name);
                if(originalPart==null||originalPart.SizeBytes!=part.SizeBytes)
                    throw new InvalidDataException("Unchanged partition size mismatch: "+name);
                using var hash=System.Security.Cryptography.SHA256.Create();
                await using(var sink=new System.Security.Cryptography.CryptoStream(Stream.Null,hash,System.Security.Cryptography.CryptoStreamMode.Write,true))
                {
                    await SuperPartitionExtractor.CopyAsync(originalStream,originalPart,sink,token);
                    await sink.FlushFinalBlockAsync(token);
                }
                string expected=Convert.ToHexStringLower(hash.Hash!);
                string extracted=Path.Combine(temporary,name+".img");
                await using(var file=new FileStream(extracted,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    await SuperPartitionExtractor.CopyAsync(source,part,file,token);
                string digest=PipelinePaths.Hash(extracted,token);
                if(digest!=expected)throw new InvalidDataException("Unchanged logical partition digest mismatch: "+name);
                string workspace=Path.Combine(temporary,name);
                try
                {
                    var kind=await ImageProbe.IdentifyFileAsync(extracted,token);
                    if(kind is not (ImageKind.Ext4 or ImageKind.Erofs))
                    {omissions.Add(new(name,"unsupported filesystem"));continue;}
                    WorkspaceManifest manifest;
                    using(var input=File.OpenRead(extracted))
                        manifest=ImageWorkspace.Export(input,workspace,recipe.MaxSuperBytes-exported,token);
                    exported=checked(exported+manifest.ContentBytes);
                    int incomplete=manifest.Entries.Count(e=>e.XattrStatus!="read"||e.Xattrs==null||
                        (e.Node.Type switch{0x4000=>e.ContentStatus!="directory",0x8000=>e.ContentStatus!="exported",
                            0xa000=>e.ContentStatus!="link-recorded",_=>true}));
                    inputs.Add(new(name,role,workspace,PipelinePaths.Hash(Path.Combine(workspace,"workspace.json"),token)));
                    evidence.Add(new(name,role,checked((long)part.SizeBytes),digest,manifest.ContentBytes,
                        manifest.Entries.Count,manifest.TraversalComplete,incomplete,false,manifest.Format));
                }
                catch(NotSupportedException)
                {omissions.Add(new(name,"filesystem reader does not support observed features"));}
                finally{File.Delete(extracted);}
            }
            originalStream.Position=0;
            if(PipelinePaths.HashStream(originalStream,token)!=sourcePin)
                throw new InvalidDataException("Original Super changed during analysis.");
            progress?.Invoke(recipe.Partitions.Count,recipe.Partitions.Count+1,"final-static-analysis");
            var report=FirmwareCompatibility.Analyze(new(1,inputs,maxElfBytes,maxEvidenceBytes,null,null,null,false,true),token);
            source.Position=0;
            if(source.Length!=built.SuperBytes||PipelinePaths.HashStream(source,token)!=pin)
                throw new InvalidDataException("Final Super changed during analysis.");
            var boot=ProjectBootEvidence.Analyze(review,plan.ImageOnlyPartitions,token);
            foreach(string name in plan.ImageOnlyPartitions)
                omissions.Add(new(name,"reference boot structure only; not included in filesystem compatibility scan"));
            var omitted=omissions.Select(o=>o.Partition).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var bootFindings=BootContentEvidence.Compare(boot,evidence,report,token);
            var advice=ProjectAdaptationAdvice.Generate(report,bootFindings,omissions,token);
            return new("STATIC_FINAL_IMAGE_REVIEW",pin,recipe.Slot,evidence.AsReadOnly(),omitted,report,false,false,
                boot,omissions.AsReadOnly(),bootFindings,advice,
                ProjectComponentReview.Generate(report,inputs.Select(i=>i.Partition).ToArray(),token));
        }
        finally{Directory.Delete(temporary,true);}
    }
}
