using System.Text.RegularExpressions;
namespace RomForge.Core;

public sealed record PipelineJobDraft(string Partition,string Workspace,string Format,string MountPoint,long MaxContentBytes,
    long MaxImageBytes,string Compression,string? PatchFile,string Backend="external",long TimestampSeconds=0,bool MetadataChecksums=false,bool WideDescriptors=false,bool SparseFiles=false,bool CompactIndexes=false,bool InlineTails=false);
public sealed record PipelineDraft(string SourceSuper,uint Slot,long MaxSuperBytes,ulong ReserveBytes,long MaxTotalContentBytes,
    IReadOnlyList<PipelineJobDraft> Jobs,int MaxParallelPartitions=1);
public sealed record PipelineRecipePreview(PortPipelineRecipe Recipe,SuperBudgetReport MaximumSizeBudget,IReadOnlyList<string> Notes);

/// <summary>Generate a pinned experimental pipeline recipe from explicit user-selected workspaces and tools.</summary>
public static class PipelineRecipeGenerator
{
    public static PipelineRecipePreview Generate(PipelineDraft draft,ToolRegistry registry,CancellationToken token=default)
    {
        registry=ToolRegistry.Validate(registry);
        if(!Path.IsPathFullyQualified(draft.SourceSuper)||draft.MaxSuperBytes<=0||draft.MaxTotalContentBytes<0||
            draft.Jobs==null||draft.Jobs.Count is <1 or >32||draft.MaxParallelPartitions is <1 or >2)throw new InvalidDataException("Invalid pipeline draft.");
        string source=Path.GetFullPath(draft.SourceSuper);ImageWorkspace.Ordinary(source);
        if(new FileInfo(source).Length<=0||new FileInfo(source).Length>draft.MaxSuperBytes)
            throw new InvalidDataException("Source Super exceeds limit.");
        string sourceHash=PipelinePaths.Hash(source,token);
        SuperMetadata metadata;
        using(var input=File.OpenRead(source))metadata=SuperMetadataReader.Read(input,draft.Slot);
        var names=new HashSet<string>(StringComparer.Ordinal);
        var jobs=new List<PipelinePartition>();var sizes=new Dictionary<string,ulong>(StringComparer.Ordinal);
        var verifiedTools=new HashSet<string>(StringComparer.Ordinal);
        ToolSpec Tool(string id)
        {
            var spec=registry.Require(id);
            if(verifiedTools.Add(id)&&PipelinePaths.Hash(spec.Executable,token)!=spec.Sha256)
                throw new InvalidDataException("Tool hash mismatch: "+id);
            return spec;
        }
        long total=0;
        foreach(var job in draft.Jobs)
        {
            token.ThrowIfCancellationRequested();
            if(!Regex.IsMatch(job.Partition,@"\A(?:system|system_ext|product|vendor|odm|vendor_dlkm|odm_dlkm|system_dlkm|my_[a-z0-9_]+)(?:_[ab])?\z",RegexOptions.CultureInvariant)||
                !names.Add(job.Partition)||!metadata.Partitions.Any(p=>p.Name==job.Partition)||!Path.IsPathFullyQualified(job.Workspace)||
                job.Format is not ("ext4" or "erofs")||job.Backend is not ("external" or "native-erofs" or "native-ext4")||
                ((job.MetadataChecksums||job.WideDescriptors||job.SparseFiles)&&job.Backend!="native-ext4")||
                (job.CompactIndexes&&(job.Backend!="native-erofs"||job.Compression!="lz4"))||
                (job.InlineTails&&job.Backend!="native-erofs")||
                (job.Backend=="native-erofs"&&(job.Format!="erofs"||job.Compression=="lz4hc"||job.TimestampSeconds<0))||
                (job.Backend=="native-ext4"&&(job.Format!="ext4"||job.TimestampSeconds is <0 or >int.MaxValue))||job.MountPoint.Length is <2 or >65||job.MountPoint[0]!='/'||
                !job.MountPoint[1..].All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                job.MaxContentBytes<0||job.MaxContentBytes>draft.MaxTotalContentBytes-total||
                job.MaxImageBytes<4096||job.MaxImageBytes%4096!=0||job.MaxImageBytes>draft.MaxSuperBytes||
                (job.Format=="ext4"?job.Compression!="none":job.Compression is not ("none" or "lz4" or "lz4hc")))
                throw new InvalidDataException("Invalid explicit partition settings: "+job.Partition);
            total+=job.MaxContentBytes;
            string workspace=Path.GetFullPath(job.Workspace),manifestFile=Path.Combine(workspace,"workspace.json");
            string sha=PipelinePaths.Hash(manifestFile,token);var manifest=ImageWorkspace.ReadManifest(workspace);
            if(!manifest.TraversalComplete||manifest.ContentBytes>job.MaxContentBytes||
                manifest.Entries.Any(e=>e.XattrStatus!="read"||e.Xattrs==null))
                throw new InvalidDataException("Incomplete or over-budget workspace: "+job.Partition);
            if(job.Backend is "native-erofs" or "native-ext4")
            {
                if(manifest.Format!=(job.Backend=="native-erofs"?"EROFS":"EXT")||manifest.Entries.Any(e=>e.Node.Type switch
                    {0x4000=>e.ContentStatus!="directory",0x8000=>e.ContentStatus!="exported",0xa000=>e.ContentStatus!="link-recorded",_=>true}))
                    throw new NotSupportedException("Native backend needs complete same-format ledger with regular files/directories/links.");
            }
            else
            {
                if(manifest.Entries.Any(e=>e.Node.Type is not (0x4000 or 0x8000)||
                    (e.Node.Type==0x8000?e.ContentStatus!="exported":e.ContentStatus!="directory"))||
                    manifest.Entries.Select(e=>e.Node.Id).Distinct().Count()!=manifest.Entries.Count)
                    throw new NotSupportedException("External backend cannot restore links or incomplete content.");
                var metadataAssessment=AndroidMetadataExporter.Assess(manifest,job.MountPoint,token);
                if(!metadataAssessment.Representable)
                    throw new InvalidDataException("Metadata not representable for "+job.Partition+": "+
                        string.Join("; ",metadataAssessment.Issues.Take(8).Select(x=>x.Path+" "+x.Code)));
            }
            WorkspacePatchRecipe? patch=null;
            if(!string.IsNullOrWhiteSpace(job.PatchFile))
            {
                if(!Path.IsPathFullyQualified(job.PatchFile))throw new InvalidDataException("Absolute patch path required.");
                patch=WorkspacePatchRecipe.ReadFile(job.PatchFile);
                if(patch.SchemaVersion!=1||patch.Edits==null||patch.Edits.Count is <1 or >1000||
                    SuperBuildRecipe.Digest(patch.ManifestSha256)!=sha||patch.MaxBytes<0||patch.MaxBytes>job.MaxContentBytes)
                    throw new InvalidDataException("Patch recipe does not match workspace or budget.");
            }
            var rebuild=new PartitionRebuildRecipe(1,job.Partition,sha,job.Format,job.MountPoint,job.MaxContentBytes,
                job.MaxImageBytes,job.Compression,job.Backend!="external"?null:Tool(job.Format=="erofs"?"mkfs.erofs":"mke2fs"),
                job.Backend=="external"&&job.Format=="ext4"?Tool("e2fsdroid"):null,job.Backend,job.TimestampSeconds,job.MetadataChecksums,job.WideDescriptors,job.SparseFiles,job.CompactIndexes,job.InlineTails);
            if(PipelinePaths.Hash(manifestFile,token)!=sha)throw new InvalidDataException("Workspace manifest changed.");
            jobs.Add(new(job.Partition,workspace,patch,rebuild));sizes.Add(job.Partition,(ulong)job.MaxImageBytes);
        }
        var budget=SuperBudgetPlanner.Analyze(metadata,sizes,draft.ReserveBytes);
        if(PipelinePaths.Hash(source,token)!=sourceHash)throw new InvalidDataException("Source Super changed.");
        var notes=new List<string>{"Maximum-size arithmetic is not actual rebuilt size or a slot/AVB compatibility verdict.",
            "Manifest hashes and tool digests are pinned; full blob and metadata checks are deferred to the executor.",
            "The source/workspace mappings are explicit user choices, not automatic compatibility decisions."};
        if(!budget.AggregateFits)notes.Add("Maximum requested sizes exceed aggregate/group limits; actual smaller images might fit. Reduce limits or review before execution.");
        return new(new(1,sourceHash,draft.Slot,draft.MaxSuperBytes,draft.ReserveBytes,draft.MaxTotalContentBytes,jobs.AsReadOnly(),draft.MaxParallelPartitions),budget,notes.AsReadOnly());
    }
    public static void SaveRecipe(string path,PipelineRecipePreview preview)=>ProjectFiles.WriteNew(path,preview.Recipe);
}
