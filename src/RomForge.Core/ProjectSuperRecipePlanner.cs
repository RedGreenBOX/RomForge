namespace RomForge.Core;

public sealed record ProjectSuperRecipePlan(string SourceSuper,PipelineRecipePreview Preview,
    IReadOnlyList<string> ImageOnlyPartitions,bool FlashEnabled);

/// <summary>Conservative automatic mapping of complete project workspaces to existing logical partitions.
/// Produces a review recipe only; never rebuilds or approves a firmware.</summary>
public static class ProjectSuperRecipePlanner
{
    public static async Task<ProjectSuperRecipePlan> GenerateAsync(ProjectWorkspaceSet set,string sourceSuper,
        long maxSuperBytes,ulong reserveBytes=0,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(set.Status!="REVIEW_WORKSPACES"||set.FlashEnabled||set.ContentBytes<0||
            set.Partitions.Count is <1 or >128||maxSuperBytes<=0||!Path.IsPathFullyQualified(sourceSuper))
            throw new InvalidDataException("Invalid project workspace set or Super limit.");
        sourceSuper=Path.GetFullPath(sourceSuper);
        ImageWorkspace.Ordinary(sourceSuper);
        using var source=new FileStream(sourceSuper,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(source.Length<=0||source.Length>maxSuperBytes)
            throw new InvalidDataException("Source Super exceeds limit.");
        var geo=SuperGeometryReader.Read(source);
        if(geo.BackupUsed||geo.MetadataSlotCount is <1 or >8||geo.MetadataMaxSize>16*1024*1024)
            throw new InvalidDataException("Unsupported Super geometry.");
        byte[] prefix=new byte[12288];source.Position=0;source.ReadExactly(prefix);
        if(!prefix.AsSpan(4096,52).SequenceEqual(prefix.AsSpan(8192,52)))
            throw new InvalidDataException("Super geometry copies differ.");
        var metadata=SuperMetadataReader.Read(source,0);
        if(metadata.BackupUsed||metadata.Devices.Count!=1||metadata.Devices[0].SizeBytes!=(ulong)source.Length)
            throw new InvalidDataException("Healthy full single-device RAW Super required.");
        for(uint i=0;i<geo.MetadataSlotCount;i++)
        {
            token.ThrowIfCancellationRequested();
            if(SuperMetadataReader.Read(source,i).BackupUsed)
                throw new InvalidDataException("Degraded Super metadata slot.");
            foreach(long offset in new[]{12288L+(long)i*geo.MetadataMaxSize,
                12288L+(long)(geo.MetadataSlotCount+i)*geo.MetadataMaxSize})
                if(!await BinaryImageIO.EqualRangesAsync(source,12288,source,offset,geo.MetadataMaxSize,token))
                    throw new InvalidDataException("Distinct Super metadata copies: select the layout manually.");
        }
        source.Position=0;
        string originalHash=PipelinePaths.HashStream(source,token);
        var jobs=new List<PipelineJobDraft>();
        var skipped=new List<string>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapped=new HashSet<string>(StringComparer.Ordinal);
        var caps=new Dictionary<string,ulong>(StringComparer.Ordinal);
        long total=0;
        foreach(var row in set.Partitions)
        {
            token.ThrowIfCancellationRequested();
            string name=row.Partition.ToLowerInvariant();
            if(name.Length is <1 or >64||!name.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                !names.Add(name)||row.Role is not ("base" or "donor"))
                throw new InvalidDataException("Invalid or duplicate project partition.");
            if(row.Status=="image-only"&&name is ("boot" or "init_boot" or "vendor_boot" or "dtbo"))
            {
                skipped.Add(name);continue;
            }
            if(row.Status!="workspace-complete"||row.Workspace!=name||row.ManifestSha256==null||
                row.ContentBytes<0||row.ContentBytes>set.ContentBytes-total)
                throw new InvalidDataException("Incomplete workspace: "+name);
            var candidates=metadata.Partitions.Where(p=>p.SizeBytes>0&&
                (p.Name==name||p.Name==name+"_a"||p.Name==name+"_b")).ToArray();
            if(candidates.Length!=1)
                throw new InvalidDataException("Missing or ambiguous populated Super partition: "+name);
            var target=candidates[0];
            if(!mapped.Add(target.Name)||target.SizeBytes<4096||target.SizeBytes%4096!=0||
                target.SizeBytes>(ulong)maxSuperBytes)
                throw new InvalidDataException("Unsupported partition capacity: "+target.Name);
            string workspace=Path.Combine(Path.GetFullPath(set.Directory),name);
            string pin=SuperBuildRecipe.Digest(row.ManifestSha256);
            var manifest=ImageWorkspace.ReadManifest(workspace,pin,token);
            if(manifest.Format!=row.Format||manifest.ContentBytes!=row.ContentBytes)
                throw new InvalidDataException("Workspace evidence changed: "+name);
            string format=manifest.Format=="EROFS"?"erofs":"ext4";
            jobs.Add(new(target.Name,workspace,format,"/"+name,row.ContentBytes,
                checked((long)target.SizeBytes),format=="erofs"?"lz4":"none",null,
                format=="erofs"?"native-erofs":"native-ext4"));
            caps.Add(target.Name,target.SizeBytes);
            total=checked(total+row.ContentBytes);
        }
        if(jobs.Count is <1 or >32||total!=set.ContentBytes)
            throw new InvalidDataException("Invalid aggregate project workspace set.");
        // The current target sizes are conservative upper bounds, not a promise that rebuilt images fit.
        _=SuperExtentAllocator.Allocate(metadata,caps,reserveBytes);
        var preview=PipelineRecipeGenerator.Generate(new(sourceSuper,0,maxSuperBytes,reserveBytes,total,jobs),
            new ToolRegistry(1,Array.Empty<RegisteredTool>()),token);
        if(!preview.MaximumSizeBudget.AggregateFits||preview.Recipe.SourceSha256!=originalHash)
            throw new InvalidDataException("Super budget or source digest changed.");
        foreach(var job in preview.Recipe.Partitions)
        {
            var row=set.Partitions.Single(x=>Path.Combine(Path.GetFullPath(set.Directory),x.Partition.ToLowerInvariant())==job.Workspace);
            if(job.Rebuild.ManifestSha256!=SuperBuildRecipe.Digest(row.ManifestSha256!))
                throw new InvalidDataException("Workspace digest changed during planning.");
        }
        return new(sourceSuper,preview,skipped.AsReadOnly(),false);
    }
}
