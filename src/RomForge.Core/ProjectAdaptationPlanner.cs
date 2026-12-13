using System.Security.Cryptography;
using System.Text;
namespace RomForge.Core;

public sealed record ProjectAdaptationFinding(string Partition,string Path,string Code,string Message);
public sealed record ProjectAdaptationChoice(string Partition,string Path,string Kind,string Key,string Before,string After);
public sealed record ProjectAdaptationPreview(ProjectSuperRecipePlan Plan,int Files,int Changes,
    IReadOnlyList<ProjectAdaptationFinding> Findings,bool CompatibilityVerified,bool FlashEnabled,
    IReadOnlyList<ProjectAdaptationChoice>? Choices=null);

/// <summary>Propose bounded offline text edits, preserving verification and security flags.
/// Does not modify the source workspaces or certify hardware compatibility.</summary>
public static class ProjectAdaptationPlanner
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly string[] IdentityKeys=["ro.product.model","ro.product.brand",
        "ro.product.manufacturer","ro.product.name","ro.product.device"];
    private static readonly string[] Mounts=["/system","/vendor","/product","/system_ext","/odm"];
    private static readonly string[] SafeMountFlags=["ro","noatime","nosuid","nodev","noexec"];

    public static ProjectAdaptationPreview Generate(ProjectWorkspaceSet set,ProjectSuperRecipePlan plan,
        BuildProperties? baseProperties,long maxContentBytes,CancellationToken token=default,
        IReadOnlyCollection<ProjectAdaptationChoice>? selection=null)
    {
        token.ThrowIfCancellationRequested();
        var recipe=plan.Preview.Recipe;
        if(set.Status!="REVIEW_WORKSPACES"||set.FlashEnabled||plan.FlashEnabled||
            recipe.Partitions.Count is <1 or >32||recipe.Partitions.Any(j=>j.Patch!=null)||
            maxContentBytes<recipe.MaxTotalContentBytes)
            throw new InvalidDataException("A fresh unpatched review recipe is required.");
        var mounts=recipe.Partitions.Where(j=>Mounts.Contains(j.Rebuild.MountPoint,StringComparer.Ordinal))
            .ToDictionary(j=>j.Rebuild.MountPoint,j=>j.Rebuild.Format,StringComparer.Ordinal);
        var findings=new List<ProjectAdaptationFinding>();
        var choices=new List<ProjectAdaptationChoice>();
        var selected=selection?.ToHashSet();
        if(selection!=null&&(selection.Count==0||selection.Count>4096||selected!.Count!=selection.Count))
            throw new InvalidDataException("Select distinct adaptation proposals.");
        var jobs=new List<PipelinePartition>();
        int files=0,changes=0,scanned=0;long total=0;
        foreach(var job in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            string workspace=Path.GetFullPath(job.Workspace);
            var row=set.Partitions.SingleOrDefault(r=>r.Workspace!=null&&
                Path.Combine(Path.GetFullPath(set.Directory),r.Partition.ToLowerInvariant())==workspace);
            if(row==null||row.Status!="workspace-complete"||row.Workspace!=row.Partition.ToLowerInvariant()||
                row.Role is not ("base" or "donor")||row.ManifestSha256!=job.Rebuild.ManifestSha256)
                throw new InvalidDataException("Workspace mapping changed: "+job.Partition);
            var manifest=ImageWorkspace.ReadManifest(workspace,job.Rebuild.ManifestSha256,token);
            if(manifest.ContentBytes!=row.ContentBytes||manifest.ContentBytes>job.Rebuild.MaxContentBytes)
                throw new InvalidDataException("Workspace budget changed: "+job.Partition);
            var edits=new List<WorkspaceFileEdit>();long growth=0;
            void Note(string path,string code,string message)
            {
                if(findings.Count>=4096)throw new InvalidDataException("Adaptation finding limit exceeded.");
                findings.Add(new(job.Partition,path,code,message));
            }
            foreach(var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                string path=entry.Path,name=path.Split('/').Last();
                bool property=row.Role=="donor"&&path is ("/build.prop" or "/system/build.prop" or "/etc/build.prop");
                bool fstab=row.Role=="base"&&(path.StartsWith("/etc/",StringComparison.Ordinal)||
                    path.StartsWith("/vendor/etc/",StringComparison.Ordinal)||path.StartsWith("/odm/etc/",StringComparison.Ordinal))&&
                    (name=="fstab"||name.StartsWith("fstab.",StringComparison.Ordinal));
                if(!property&&!fstab)continue;
                if(++scanned>256)throw new InvalidDataException("Adaptation file limit exceeded.");
                if(entry.Node.Type!=0x8000||entry.ContentStatus!="exported"||entry.Node.Size>1024*1024||
                    entry.Blob==null||entry.Blob.Length!=12||!entry.Blob.EndsWith(".bin",StringComparison.Ordinal)||
                    !entry.Blob[..8].All(char.IsAsciiDigit)||entry.Sha256==null||
                    manifest.Entries.Count(e=>e.Node.Id==entry.Node.Id)!=1)
                {Note(path,"manual-review","Not a unique bounded regular text file; unchanged.");continue;}
                string blob=Path.Combine(workspace,"blobs",entry.Blob);
                ImageWorkspace.Ordinary(blob);
                byte[] data;
                using(var input=File.OpenRead(blob))
                {
                    if((ulong)input.Length!=entry.Node.Size)throw new InvalidDataException("Text blob size mismatch.");
                    data=new byte[(int)input.Length];input.ReadExactly(data);
                }
                if(Convert.ToHexStringLower(SHA256.HashData(data))!=SuperBuildRecipe.Digest(entry.Sha256))
                    throw new InvalidDataException("Text blob digest mismatch.");
                var props=new List<PropertyChange>();var fs=new List<FstabChange>();
                try
                {
                    string content=Utf8.GetString(data);
                    if(property)
                    {
                        var parsed=BuildPropertyReader.Read(new StringReader(content));
                        if(parsed.Conflicts.Count!=0||parsed.UnresolvedDirectives.Count!=0)
                        {Note(path,"ambiguous-properties","Conflicting values or imports; unchanged.");continue;}
                        foreach(string key in IdentityKeys)
                        {
                            string? before=parsed.Get(key),after=baseProperties?.Get(key);
                            if(string.IsNullOrEmpty(before)||string.IsNullOrEmpty(after)||before==after)continue;
                            if(after.Length>256||after.Any(char.IsControl)||after.Trim()!=after)
                            {Note(path,"identity-review",key+" requires review.");continue;}
                            props.Add(new(key,before,after));
                        }
                    }
                    else
                    {
                        var parsed=FstabReader.Read(new StringReader(content));
                        foreach(var mount in mounts)
                        {
                            var rows=parsed.Where(r=>r.MountPoint==mount.Key).ToArray();
                            if(rows.Length==0||rows.Any(r=>r.FileSystem==mount.Value))continue;
                            string part=mount.Key[1..];
                            if(rows.Length!=1||!rows[0].Logical||rows[0].FirstStage||
                                (rows[0].Source!=part&&rows[0].Source!="/dev/block/mapper/"+part)||
                                rows[0].FileSystem is not ("ext4" or "erofs")||
                                !rows[0].MountFlags.Contains("ro")||
                                rows[0].MountFlags.Any(f=>!SafeMountFlags.Contains(f,StringComparer.Ordinal)))
                            {Note(path,"mount-review",mount.Key+" has ambiguous mapping, first-stage or filesystem-specific flags; unchanged.");continue;}
                            fs.Add(new(rows[0].Source,mount.Key,rows[0].FileSystem,mount.Value));
                        }
                    }
                }
                catch(Exception e) when(e is InvalidDataException or DecoderFallbackException)
                {Note(path,"text-review","Unsupported or malformed text; unchanged.");continue;}
                bool Include(ProjectAdaptationChoice choice)
                {
                    if(selected!=null&&!selected.Contains(choice))return false;
                    choices.Add(choice);return true;
                }
                props=props.Where(p=>Include(new(job.Partition,path,"property",p.Key,p.Expected,p.Replacement))).ToList();
                fs=fs.Where(f=>Include(new(job.Partition,path,"fstab",f.MountPoint,f.ExpectedFileSystem,f.ReplacementFileSystem))).ToList();
                if(props.Count==0&&fs.Count==0)continue;
                // Preview pins both byte digests; preserve every existing fstab flag.
                var preview=WorkspaceTextEditor.Preview(workspace,path,property?"build.prop":"fstab",
                    property?props:null,fstab?fs:null,manifest.ContentBytes,token);
                if(preview.Recipe.ManifestSha256!=job.Rebuild.ManifestSha256||
                    preview.Text.Recipe.SourceSha256!=entry.Sha256)
                    throw new InvalidDataException("Adaptation source changed.");
                long delta=(long)Utf8.GetByteCount(preview.Text.Edited)-data.Length;
                growth=checked(growth+Math.Max(0,delta));
                edits.AddRange(preview.Recipe.Edits);files++;changes+=preview.Text.Changes;
                foreach(var p in props)Note(path,"proposed-property",p.Key+": "+p.Expected+" → "+p.Replacement);
                foreach(var f in fs)Note(path,"proposed-fstab",f.MountPoint+": "+f.ExpectedFileSystem+" → "+f.ReplacementFileSystem+"; flags unchanged.");
            }
            long limit=checked(Math.Max(manifest.ContentBytes,job.Rebuild.MaxContentBytes)+growth);
            if(limit>maxContentBytes-total)throw new InvalidDataException("Adapted content exceeds project limit.");
            total+=limit;
            jobs.Add(edits.Count==0?job:job with
            {
                Patch=new WorkspacePatchRecipe(1,job.Rebuild.ManifestSha256,limit,edits.AsReadOnly()),
                Rebuild=job.Rebuild with{MaxContentBytes=limit}
            });
        }
        if(selected!=null&&(choices.Count!=selected.Count||!selected.SetEquals(choices)))
            throw new InvalidDataException("Selected adaptation evidence changed; generate a new preview.");
        findings.Add(new("project","/","compatibility-pending",
            "HAL, VINTF, SELinux, kernel ABI, init, first-stage mounts and AVB require independent review."));
        var adapted=recipe with{Partitions=jobs.AsReadOnly(),MaxTotalContentBytes=total};
        var result=plan with{Preview=plan.Preview with{Recipe=adapted}};
        return new(result,files,changes,findings.AsReadOnly(),false,false,choices.AsReadOnly());
    }
}
