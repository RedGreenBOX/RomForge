using System.Text;
using System.Text.Json;
namespace RomForge.Core;

public sealed record OnyxPartitionDraft(string Partition,string SourcePartition,string SourceSha256,
    long MaxContentBytes,long MaxImageBytes,IReadOnlyList<string> PropertyFiles,IReadOnlyList<string> FstabFiles);
public sealed record OnyxAdaptationRecipe(int SchemaVersion,string ProfileFile,string ProfileSha256,string AdapterFile,
    string AdapterSha256,string BaseDirectory,string DonorDirectory,string StockDirectory,string SourceSuper,
    string SourceSuperSha256,uint Slot,long MaxSuperBytes,ulong ReserveBytes,long MaxTotalContentBytes,
    IReadOnlyList<OnyxPartitionDraft> Partitions,OnyxDiagnosticOptions? Diagnostics=null)
{
    public static OnyxAdaptationRecipe ReadFile(string path)=>RecipeJson.Read<OnyxAdaptationRecipe>(path);
}
public sealed record OnyxDiagnosticOptions(long MaxElfBytes,long MaxEvidenceBytes,string? KernelConfigFile,string? KernelConfigSha256,string? ExpectedKernelRelease,bool ScanSymbols=false);
public sealed record OnyxAdaptationFinding(string Partition,string Path,string Code,string Message);
public sealed record OnyxAdaptationPartition(string Partition,string SourcePartition,string Role,string SourceSha256,
    string Format,string Workspace,string ManifestSha256,int EditedFiles,int TextChanges);
public sealed record OnyxAdaptationResult(string Directory,string Status,string PipelineRecipe,
    IReadOnlyList<OnyxAdaptationPartition> Partitions,IReadOnlyList<OnyxAdaptationFinding> Findings,
    IReadOnlyList<PortIssue> OutstandingIssues,bool CompatibilityVerified,bool FlashEnabled,string? CompatibilityReport=null);

/// <summary>Prepare reviewable same-format onyx workspace edits from explicitly pinned images.
/// Does not install ROMs or assert hardware compatibility.</summary>
public static class OnyxAdaptationPlanner
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] IdentityKeys=["ro.product.model","ro.product.brand","ro.product.manufacturer","ro.product.name","ro.product.device"];
    private static readonly HashSet<string> ReadOnlyMounts=new(StringComparer.Ordinal)
        {"/system","/system_ext","/product","/vendor","/odm"};
    private sealed record Selected(OnyxPartitionDraft Draft,PortCandidate Candidate,string Image,string Format,string Mount);
    public static async Task<OnyxAdaptationResult> PrepareAsync(OnyxAdaptationRecipe recipe,string output,CancellationToken token=default)
    {
        if(recipe.SchemaVersion!=1||recipe.MaxSuperBytes<=0||recipe.MaxTotalContentBytes<0||
            recipe.Partitions==null||recipe.Partitions.Count is <1 or >32||
            new[]{recipe.ProfileFile,recipe.AdapterFile,recipe.BaseDirectory,recipe.DonorDirectory,recipe.StockDirectory,recipe.SourceSuper}
                .Any(p=>!Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("Invalid onyx adaptation recipe.");
        void Pin(string path,string sha)
        {
            if(PipelinePaths.Hash(path,token)!=SuperBuildRecipe.Digest(sha))
                throw new InvalidDataException("Input SHA-256 mismatch: "+Path.GetFileName(path));
        }
        Pin(recipe.ProfileFile,recipe.ProfileSha256);Pin(recipe.AdapterFile,recipe.AdapterSha256);Pin(recipe.SourceSuper,recipe.SourceSuperSha256);
        PortProfile profile;
        using(var stream=File.OpenRead(recipe.ProfileFile))profile=PortProfile.Read(stream);
        if(profile.Codename!="onyx"||profile.Abi!="arm64-v8a")
            throw new NotSupportedException("This adapter is limited to the onyx ARM64 profile.");
        var adapter=PortAdapterPolicy.ReadFile(recipe.AdapterFile);
        var analysis=await PortPlanner.AnalyzeAsync(profile,recipe.BaseDirectory,recipe.DonorDirectory,recipe.StockDirectory,token,adapter);
        string[] invalid=["missing-property","property-mismatch","missing-properties","ambiguous-properties","stock-version","empty-source","required-image"];
        if(analysis.Issues.Any(x=>invalid.Contains(x.Code,StringComparer.Ordinal)))
            throw new InvalidDataException("Source identity or required-partition checks failed. Inspect port-adapt report.");
        // External build.prop is not enough evidence for automatic identity edits.
        foreach(var source in analysis.Sources)
            if(source.Properties==null||source.PropertyOrigin==null||
                !source.PropertyOrigin.StartsWith("system.img:",StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Raw system image identity evidence required for "+source.Role+"; remove external build.prop override.");
        var baseIdentity=analysis.Sources.Single(x=>x.Role=="base").Properties!;
        SuperMetadata super;
        using(var input=File.OpenRead(recipe.SourceSuper))
        {
            if(input.Length<=0||input.Length>recipe.MaxSuperBytes)throw new InvalidDataException("Super size limit exceeded.");
            super=SuperMetadataReader.Read(input,recipe.Slot);
        }
        var chosen=new List<Selected>();var names=new HashSet<string>(StringComparer.Ordinal);
        var sourceNames=new HashSet<string>(StringComparer.Ordinal);long reserved=0;
        foreach(var draft in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            if(draft.SourcePartition is not ("system" or "system_ext" or "product" or "vendor" or "odm" or "vendor_dlkm" or "odm_dlkm" or "system_dlkm")&&
                !(draft.SourcePartition.StartsWith("my_",StringComparison.Ordinal)&&draft.SourcePartition.Length>3&&draft.SourcePartition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')))
                throw new InvalidDataException("Unsupported logical source partition.");
            string expected=draft.SourcePartition;
            if((draft.Partition!=expected&&draft.Partition!=expected+"_a"&&draft.Partition!=expected+"_b")||
                !names.Add(draft.Partition)||!sourceNames.Add(expected)||!super.Partitions.Any(p=>p.Name==draft.Partition)||
                draft.MaxContentBytes<0||draft.MaxContentBytes>recipe.MaxTotalContentBytes-reserved||
                draft.MaxImageBytes<4096||draft.MaxImageBytes%4096!=0||draft.MaxImageBytes>recipe.MaxSuperBytes||
                draft.PropertyFiles==null||draft.FstabFiles==null||draft.PropertyFiles.Count+draft.FstabFiles.Count>64||
                draft.PropertyFiles.Concat(draft.FstabFiles).Distinct(StringComparer.Ordinal).Count()!=draft.PropertyFiles.Count+draft.FstabFiles.Count)
                throw new InvalidDataException("Invalid explicit partition mapping or budget: "+draft.Partition);
            reserved+=draft.MaxContentBytes;
            var candidate=analysis.Candidates.SingleOrDefault(c=>c.Partition==expected);
            if(candidate==null||candidate.Status!="review"||candidate.Image==null||candidate.Role is not ("base" or "donor")||
                candidate.Image.Kind is not (ImageKind.Ext4 or ImageKind.Erofs)||
                candidate.Image.Sha256!=SuperBuildRecipe.Digest(draft.SourceSha256))
                throw new InvalidDataException("No matching raw, pinned adapter candidate: "+expected);
            if(draft.PropertyFiles.Count>0&&candidate.Role!="donor"||draft.FstabFiles.Count>0&&candidate.Role!="base")
                throw new InvalidDataException("Only donor property edits and base fstab edits are allowed.");
            string dir=analysis.Sources.Single(s=>s.Role==candidate.Role).Directory;
            string image=Directory.EnumerateFiles(dir).Single(p=>Path.GetExtension(p).Equals(".img",StringComparison.OrdinalIgnoreCase)&&
                Path.GetFileNameWithoutExtension(p)==candidate.Image.Name);
            chosen.Add(new(draft,candidate,image,candidate.Image.Kind==ImageKind.Erofs?"erofs":"ext4","/"+expected));
        }
        if(!sourceNames.Contains("system"))throw new InvalidDataException("Donor system mapping required.");
        output=PipelinePaths.NewDirectory(output,recipe.BaseDirectory,recipe.DonorDirectory,recipe.StockDirectory);
        string stage=output+"."+Guid.NewGuid().ToString("N")+".partial";Directory.CreateDirectory(stage);
        try
        {
            var findings=new List<OnyxAdaptationFinding>();
            var results=new List<OnyxAdaptationPartition>();var drafts=new List<PipelineJobDraft>();
            var mountFormats=chosen.Where(s=>ReadOnlyMounts.Contains(s.Mount)).ToDictionary(s=>s.Mount,s=>s.Format,StringComparer.Ordinal);
            foreach(var job in chosen)
            {
                token.ThrowIfCancellationRequested();var d=job.Draft;
                string relative="workspaces/"+d.Partition,workspace=Path.Combine(stage,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(workspace)!);
                Pin(job.Image,d.SourceSha256);
                WorkspaceManifest manifest;
                using(var input=File.OpenRead(job.Image))manifest=ImageWorkspace.Export(input,workspace,d.MaxContentBytes,token);
                Pin(job.Image,d.SourceSha256);
                string manifestSha=PipelinePaths.Hash(Path.Combine(workspace,"workspace.json"),token);
                if(!manifest.TraversalComplete||manifest.Entries.Any(e=>e.XattrStatus!="read"||e.Xattrs==null||
                    (e.Node.Type switch{0x4000=>e.ContentStatus!="directory",0x8000=>e.ContentStatus!="exported",0xa000=>e.ContentStatus!="link-recorded",_=>true})))
                    throw new NotSupportedException("Incomplete workspace or unsupported metadata: "+d.Partition);
                var byPath=manifest.Entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
                var edits=new List<WorkspaceFileEdit>();int changes=0;
                void Note(string path,string code,string message)=>findings.Add(new(d.Partition,path,code,message));
                string ReadText(string path)
                {
                    if(!byPath.TryGetValue(path,out var e)||e.Node.Type!=0x8000||e.ContentStatus!="exported"||
                        e.Blob==null||e.Blob.Length!=12||!e.Blob.EndsWith(".bin",StringComparison.Ordinal)||
                        !e.Blob[..8].All(char.IsAsciiDigit)||e.Node.Size>16*1024*1024)
                        throw new InvalidDataException("Expected bounded exported text file: "+path);
                    string file=Path.Combine(workspace,"blobs",e.Blob);
                    Pin(file,e.Sha256!);
                    byte[] data=File.ReadAllBytes(file);
                    if((ulong)data.Length!=e.Node.Size||data.Length>16*1024*1024)
                        throw new InvalidDataException("Text blob size mismatch.");
                    return Utf8.GetString(data);
                }
                void Add(WorkspaceTextPreview preview)
                {
                    if(preview.Recipe.ManifestSha256!=manifestSha)throw new InvalidDataException("Workspace changed during adaptation.");
                    edits.AddRange(preview.Recipe.Edits);changes+=preview.Text.Changes;
                }
                foreach(string path in d.PropertyFiles)
                {
                    if(path.Split('/').Last()!="build.prop")throw new InvalidDataException("Explicit build.prop path required.");
                    var properties=BuildPropertyReader.Read(new StringReader(ReadText(path)));
                    if(properties.Conflicts.Count!=0||properties.UnresolvedDirectives.Count!=0)
                        throw new InvalidDataException("Ambiguous build.prop: "+path);
                    var patch=new List<PropertyChange>();
                    foreach(string key in IdentityKeys)
                    {
                        string? before=properties.Get(key),after=baseIdentity.Get(key);
                        if(before==null||string.IsNullOrEmpty(after)){Note(path,"identity-unmapped",key+" absent or ambiguous; unchanged.");continue;}
                        if(before!=after)patch.Add(new(key,before,after));
                    }
                    if(patch.Count!=0)Add(WorkspaceTextEditor.Preview(workspace,path,"build.prop",patch,null,d.MaxContentBytes,token));
                    else Note(path,"identity-no-change","No eligible existing identity value needs replacement.");
                }
                foreach(string path in d.FstabFiles)
                {
                    if(!path.Split('/').Last().StartsWith("fstab",StringComparison.Ordinal))throw new InvalidDataException("Explicit fstab path required.");
                    var rows=FstabReader.Read(new StringReader(ReadText(path)));var patch=new List<FstabChange>();
                    foreach(var mount in mountFormats)
                    {
                        var matching=rows.Where(r=>r.MountPoint==mount.Key).ToArray();
                        if(matching.Length==0){Note(path,"mount-unmapped",mount.Key+" absent; unchanged.");continue;}
                        if(matching.Any(r=>r.FileSystem==mount.Value))continue;
                        string partition=mount.Key[1..];
                        if(matching.Length!=1||!matching[0].Logical||
                            (matching[0].Source!=partition&&matching[0].Source!="/dev/block/mapper/"+partition)||
                            matching[0].FileSystem is not ("ext4" or "erofs")||
                            !matching[0].MountFlags.Contains("ro")||matching[0].MountFlags.Contains("rw"))
                        {Note(path,"mount-review",mount.Key+" requires manual mapping/flags review; unchanged.");continue;}
                        // Existing flags are retained exactly. Filesystem-specific options
                        // and first-stage/kernel/AVB semantics still require manual review.
                        var row=matching[0];patch.Add(new(row.Source,row.MountPoint,row.FileSystem,mount.Value));
                        Note(path,"mount-flags-review",mount.Key+" type change proposed; existing flags and AVB retained.");
                    }
                    if(patch.Count!=0)Add(WorkspaceTextEditor.Preview(workspace,path,"fstab",null,patch,d.MaxContentBytes,token));
                }
                if(job.Candidate.Role=="donor"&&d.PropertyFiles.Count==0)Note("/","no-property-selection","No donor identity files selected.");
                if(job.Candidate.Role=="base"&&d.FstabFiles.Count==0)Note("/","no-fstab-selection","No base fstab selected; first-stage and ramdisk mounts require review.");
                string? patchFile=null;
                if(edits.Count!=0)
                {
                    patchFile=Path.Combine(stage,d.Partition+".patch.json");
                    ProjectFiles.WriteNew(patchFile,new WorkspacePatchRecipe(1,manifestSha,d.MaxContentBytes,edits.AsReadOnly()));
                }
                drafts.Add(new(d.Partition,workspace,job.Format,job.Mount,d.MaxContentBytes,d.MaxImageBytes,
                    job.Format=="erofs"?"lz4":"none",patchFile,job.Format=="erofs"?"native-erofs":"native-ext4"));
                results.Add(new(d.Partition,d.SourcePartition,job.Candidate.Role,d.SourceSha256,job.Format,relative,manifestSha,edits.Count,changes));
            }
            var preview=PipelineRecipeGenerator.Generate(new(recipe.SourceSuper,recipe.Slot,recipe.MaxSuperBytes,recipe.ReserveBytes,
                recipe.MaxTotalContentBytes,drafts.AsReadOnly()),new ToolRegistry(1,Array.Empty<RegisteredTool>()),token);
            if(preview.Recipe.SourceSha256!=SuperBuildRecipe.Digest(recipe.SourceSuperSha256))
                throw new InvalidDataException("Super changed during preparation.");
            // Persist final workspace paths, not the temporary staging paths.
            var finalRecipe=preview.Recipe with{Partitions=preview.Recipe.Partitions.Select(p=>p with
                {Workspace=Path.Combine(output,"workspaces",p.Partition)}).ToArray()};
            ProjectFiles.WriteNew(Path.Combine(stage,"port-pipeline.json"),finalRecipe);
            ProjectFiles.WriteNew(Path.Combine(stage,"super-budget.json"),preview.MaximumSizeBudget);
            if(!preview.MaximumSizeBudget.AggregateFits)findings.Add(new("super","/","budget-review","Maximum-size budget does not fit; review actual output sizes."));
            string? diagnosticFile=null;
            if(recipe.Diagnostics is { } options)
            {
                // Analyze patched copies, not unmodified workspaces. Keep the
                // original pipeline recipe and its pinned inputs unchanged.
                string diagnosticRoot=Directory.CreateDirectory(Path.Combine(stage,"diagnostic-workspaces")).FullName;
                var diagnosticInputs=new List<CompatibilityWorkspace>();
                foreach(var part in preview.Recipe.Partitions)
                {
                    token.ThrowIfCancellationRequested();
                    string workspace=part.Workspace,sha=part.Rebuild.ManifestSha256;
                    if(part.Patch!=null)
                    {
                        var patched=WorkspacePatchExecutor.Apply(workspace,Path.Combine(diagnosticRoot,part.Partition),part.Patch,token);
                        workspace=patched.Directory;sha=patched.ManifestSha256;
                    }
                    string role=results.Single(x=>x.Partition==part.Partition).Role=="donor"?"framework":"device";
                    diagnosticInputs.Add(new(part.Partition,role,workspace,sha));
                }
                var diagnostic=FirmwareCompatibility.Analyze(new(1,diagnosticInputs,options.MaxElfBytes,
                    options.MaxEvidenceBytes,options.KernelConfigFile,options.KernelConfigSha256,options.ExpectedKernelRelease,options.ScanSymbols,true),token);
                diagnosticFile="compatibility-report.json";
                ProjectFiles.WriteNew(Path.Combine(stage,diagnosticFile),diagnostic);
                Directory.Delete(diagnosticRoot,true);
            }
            Pin(recipe.ProfileFile,recipe.ProfileSha256);Pin(recipe.AdapterFile,recipe.AdapterSha256);
            foreach(var s in analysis.Sources)
            {
                var system=s.Images.Single(x=>x.Name.Equals("system",StringComparison.OrdinalIgnoreCase));
                string path=Directory.EnumerateFiles(s.Directory).Single(p=>Path.GetExtension(p).Equals(".img",StringComparison.OrdinalIgnoreCase)&&Path.GetFileNameWithoutExtension(p)==system.Name);
                Pin(path,system.Sha256);
            }
            var result=new OnyxAdaptationResult(output,"EXPERIMENTAL_ADAPTATION_REVIEW","port-pipeline.json",results.AsReadOnly(),
                findings.AsReadOnly(),analysis.Issues,false,false,diagnosticFile);
            ProjectFiles.WriteNew(Path.Combine(stage,"adaptation-report.json"),result);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
