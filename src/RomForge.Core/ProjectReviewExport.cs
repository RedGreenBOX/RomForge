using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace RomForge.Core;

public sealed record ProjectExportFile(string File,long Bytes,string Sha256,string Role);
public sealed record ProjectExportPartition(string Name,ulong Bytes,string Sha256,bool Rebuilt);
public sealed record ProjectExportManifest(int SchemaVersion,string Status,string Codename,string SourceSuperSha256,
    uint Slot,IReadOnlyList<ProjectExportFile> Files,IReadOnlyList<ProjectExportPartition> Partitions,
    IReadOnlyList<PortIssue> SourceIssues,IReadOnlyList<string> Limitations,bool IntegrityVerified,
    bool CompatibilityVerified,bool FlashEnabled);
public sealed record ProjectExportResult(string Archive,long Bytes,string Sha256,ProjectExportManifest Manifest);

/// <summary>Independent readback and transactional archive of offline experimental review artifacts.
/// The archive is not an OTA, fastboot package or installation authorization.</summary>
public static class ProjectReviewExport
{
    public static async Task<ProjectExportResult> ExportAsync(PortExecutionResult review,ProjectSuperRecipePlan plan,
        PortPipelineResult built,string destination,CancellationToken token=default,
        Action<int,int,string>? progress=null,bool includeFinalDiagnostics=false)
    {
        token.ThrowIfCancellationRequested();
        var recipe=plan.Preview.Recipe;
        if(review.Status!="REVIEW_WORKSPACE"||review.FlashEnabled||plan.FlashEnabled||built.FlashEnabled||
            built.Status!="EXPERIMENTAL_SUPER"||built.SuperFile!="super.img"||
            built.SuperBytes<=0||built.SuperBytes>recipe.MaxSuperBytes||
            recipe.Partitions.Count is <1 or >32||review.Partitions.Count is <1 or >128||
            !Path.IsPathFullyQualified(destination)||!Path.GetExtension(destination).Equals(".zip",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A completed experimental Super build and a new ZIP path are required.");
        destination=PipelinePaths.NewDirectory(destination);
        string source=Path.GetFullPath(plan.SourceSuper);
        string super=Path.Combine(Path.GetFullPath(built.Directory),built.SuperFile);
        string sourceHash=SuperBuildRecipe.Digest(recipe.SourceSha256),builtHash=SuperBuildRecipe.Digest(built.SuperSha256);
        if(PipelinePaths.Hash(source,token)!=sourceHash||new FileInfo(super).Length!=built.SuperBytes||
            PipelinePaths.Hash(super,token)!=builtHash)
            throw new InvalidDataException("Source or rebuilt Super digest mismatch.");
        var expected=recipe.Partitions.ToDictionary(j=>j.Partition,StringComparer.Ordinal);
        var observed=built.Partitions.ToDictionary(p=>p.Partition,StringComparer.Ordinal);
        if(expected.Count!=observed.Count||expected.Keys.Any(k=>!observed.ContainsKey(k))||
            observed.Values.Any(p=>p.SignedImage!=null||p.Signing!=null))
            throw new InvalidDataException("Unexpected build partition set or signing state.");
        int stages=includeFinalDiagnostics?5:4;
        progress?.Invoke(0,stages,"super-readback");
        var compare=await SuperImageOperations.CompareAsync(source,super,recipe.Slot,recipe.MaxSuperBytes,token);
        var before=compare.Stock;var after=compare.Rebuilt;
        if(before.Metadata.BackupUsed||after.Metadata.BackupUsed||before.Metadata.Geometry.BackupUsed||
            after.Metadata.Geometry.BackupUsed||before.Partitions.Count!=after.Partitions.Count||
            !before.Partitions.Keys.SequenceEqual(after.Partitions.Keys,StringComparer.Ordinal)||
            !SuperBudgetPlanner.Analyze(after.Metadata,new Dictionary<string,ulong>(),recipe.ReserveBytes).AggregateFits)
            throw new InvalidDataException("Super layout or capacity mismatch.");
        foreach(var name in expected.Keys)
            if(!after.Partitions.ContainsKey(name))throw new InvalidDataException("Missing rebuilt partition: "+name);
        var partitions=new List<ProjectExportPartition>();
        foreach(var (name,digest) in after.Partitions)
        {
            token.ThrowIfCancellationRequested();
            var old=before.Metadata.Partitions.Single(p=>p.Name==name);
            var current=after.Metadata.Partitions.Single(p=>p.Name==name);
            if(old.Group!=current.Group||old.Attributes!=current.Attributes)
                throw new InvalidDataException("Partition attributes changed: "+name);
            bool rebuilt=observed.TryGetValue(name,out var part);
            if(rebuilt)
            {
                if(part!.ImageBytes<=0||digest.Bytes!=(ulong)part.ImageBytes||
                    digest.Sha256!=SuperBuildRecipe.Digest(part.ImageSha256))
                    throw new InvalidDataException("Rebuilt partition digest mismatch: "+name);
            }
            else if(before.Partitions[name]!=digest)
                throw new InvalidDataException("Unselected partition changed: "+name);
            partitions.Add(new(name,digest.Bytes,digest.Sha256,rebuilt));
        }
        if(PipelinePaths.Hash(source,token)!=sourceHash||PipelinePaths.Hash(super,token)!=builtHash)
            throw new InvalidDataException("Super changed during readback.");
        progress?.Invoke(1,stages,"reference-images");
        var inputs=new List<(string Source,ProjectExportFile File)>
        {
            (super,new("review/super.img",built.SuperBytes,builtHash,"experimental-super"))
        };
        var imageOnly=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string name in plan.ImageOnlyPartitions)
        {
            token.ThrowIfCancellationRequested();
            if(name is not ("boot" or "init_boot" or "vendor_boot" or "dtbo")||!imageOnly.Add(name))
                throw new InvalidDataException("Invalid reference image selection.");
            var row=review.Partitions.Single(p=>p.Partition.Equals(name,StringComparison.OrdinalIgnoreCase));
            if(row.Role!="base"||row.File!="partitions/"+name+".img"||row.Bytes<=0||row.Bytes>review.Bytes)
                throw new InvalidDataException("Invalid staged reference image.");
            string path=Path.Combine(Path.GetFullPath(review.Directory),row.File);
            string pin=SuperBuildRecipe.Digest(row.Sha256);
            if(new FileInfo(path).Length!=row.Bytes||PipelinePaths.Hash(path,token)!=pin)
                throw new InvalidDataException("Reference image changed: "+name);
            inputs.Add((path,new("reference/"+name+".img",row.Bytes,pin,"unchanged-reference")));
        }
        byte[]? diagnosticBytes=null;ProjectExportFile? diagnosticFile=null;
        if(includeFinalDiagnostics)
        {
            progress?.Invoke(2,stages,"final-diagnostics");
            var diagnostic=await ProjectFinalCompatibility.AnalyzeAsync(review,plan,built,
                Math.Min(recipe.MaxSuperBytes,512L*1024*1024),Math.Min(recipe.MaxSuperBytes,256L*1024*1024),token);
            diagnosticBytes=JsonSerializer.SerializeToUtf8Bytes(diagnostic,RecipeJson.Options);
            diagnosticFile=new("reports/final-compatibility.json",diagnosticBytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(diagnosticBytes)),"static-final-image-review");
        }
        var files=inputs.Select(x=>x.File).ToList();
        if(diagnosticFile!=null)files.Add(diagnosticFile);
        var limitations=new string[]{
            "Experimental offline review archive; not an OTA or flashing package.",
            "Static integrity readback does not establish hardware or runtime compatibility.",
            "AVB chain, kernel, first-stage mounts, SELinux and device testing remain unverified.",
            "Reference images are unchanged, not rebuilt; stock firmware and flashing tools are excluded.",
            includeFinalDiagnostics?"Final static diagnostics cover rebuilt and supported unambiguous unchanged OS partitions; reference boot structure is observed separately. Omitted partitions, kernel release/configuration and runtime checks remain unverified.":
                "Final static diagnostics not included; only integrity verification performed."
        };
        var manifest=new ProjectExportManifest(1,"EXPERIMENTAL_REVIEW_ARCHIVE",review.Codename,sourceHash,
            recipe.Slot,files.AsReadOnly(),partitions.AsReadOnly(),review.Issues,
            limitations,true,false,false);
        byte[] manifestBytes=JsonSerializer.SerializeToUtf8Bytes(manifest,RecipeJson.Options);
        string manifestHash=Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        byte[] readme=Encoding.UTF8.GetBytes(string.Join("\n",limitations)+"\n");
        string readmeHash=Convert.ToHexStringLower(SHA256.HashData(readme));
        byte[] checksums=Encoding.UTF8.GetBytes(string.Join("\n",files.Select(x=>x.Sha256+"  "+x.File)
            .Append(manifestHash+"  manifest.json").Append(readmeHash+"  README.txt"))+"\n");
        string checksumHash=Convert.ToHexStringLower(SHA256.HashData(checksums));
        string temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        bool created=false;
        try
        {
            progress?.Invoke(stages-2,stages,"zip-write");
            await using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                created=true;
                using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true))
                {
                    foreach(var item in inputs)
                    {
                        token.ThrowIfCancellationRequested();
                        ImageWorkspace.Ordinary(item.Source);
                        await using var input=new FileStream(item.Source,FileMode.Open,FileAccess.Read,FileShare.Read);
                        if(input.Length!=item.File.Bytes)throw new InvalidDataException("Export input size changed.");
                        await using var entry=zip.CreateEntry(item.File.File,CompressionLevel.NoCompression).Open();
                        await input.CopyToAsync(entry,1024*1024,token);
                    }
                    void Write(string name,byte[] content)
                    {
                        token.ThrowIfCancellationRequested();
                        using var entry=zip.CreateEntry(name,CompressionLevel.Optimal).Open();entry.Write(content);
                    }
                    if(diagnosticFile!=null)Write(diagnosticFile.File,diagnosticBytes!);
                    Write("manifest.json",manifestBytes);Write("README.txt",readme);Write("SHA256SUMS.txt",checksums);
                }
                file.Flush(true);
                file.Position=0;
                progress?.Invoke(stages-1,stages,"zip-readback");
                using(var zip=new ZipArchive(file,ZipArchiveMode.Read,true))
                {
                    var all=files.Append(new("manifest.json",manifestBytes.Length,manifestHash,"report"))
                        .Append(new("README.txt",readme.Length,readmeHash,"notice"))
                        .Append(new("SHA256SUMS.txt",checksums.Length,checksumHash,"checksums")).ToArray();
                    if(zip.Entries.Count!=all.Length)throw new InvalidDataException("ZIP entry count mismatch.");
                    foreach(var expectedFile in all)
                    {
                        token.ThrowIfCancellationRequested();
                        var entry=zip.GetEntry(expectedFile.File)??throw new InvalidDataException("ZIP entry missing.");
                        await using var input=entry.Open();
                        if(entry.Length!=expectedFile.Bytes||
                            Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token))!=expectedFile.Sha256)
                            throw new InvalidDataException("ZIP readback mismatch: "+expectedFile.File);
                    }
                }
                file.Position=0;
                string hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(file,token));
                long bytes=file.Length;
                file.Dispose();
                token.ThrowIfCancellationRequested();
                File.Move(temporary,destination,false);created=false;
                return new(destination,bytes,hash,manifest);
            }
        }
        finally{if(created)File.Delete(temporary);}
    }
}
