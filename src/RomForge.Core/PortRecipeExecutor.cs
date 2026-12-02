using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace RomForge.Core;

public sealed record PortSelection(string Partition,string Role,string Sha256);
public sealed record PortExecutionRecipe(int SchemaVersion,string Codename,long MaxBytes,IReadOnlyList<PortSelection> Partitions)
{
    public static PortExecutionRecipe ReadFile(string file)=>RecipeJson.Read<PortExecutionRecipe>(file);
}
public sealed record StagedPortPartition(string Partition,string Role,string File,long Bytes,string Sha256,ImageKind Kind);
public sealed record PortExecutionResult(string Status,bool FlashEnabled,string Directory,string Codename,
    long Bytes,IReadOnlyList<StagedPortPartition> Partitions,IReadOnlyList<PortIssue> Issues,StagedFirmwarePackage? Firmware=null);

/// <summary>Builds an offline review workspace from explicit, hash-pinned OS partition selections.</summary>
public static class PortRecipeExecutor
{
    public static async Task<PortExecutionResult> ExecuteAsync(PortProfile profile,PortAdapterPolicy? adapter,
        string baseDir,string donorDir,string stockDir,PortExecutionRecipe recipe,string output,CancellationToken token=default,XiaomiFirmwareBundle? firmware=null)
    {
        if(recipe.SchemaVersion!=1||recipe.Codename!=profile.Codename||recipe.MaxBytes<=0||
            recipe.Partitions==null||recipe.Partitions.Count is <1 or >128)
            throw new InvalidDataException("Invalid execution recipe.");
        var analysis=await PortPlanner.AnalyzeAsync(profile,baseDir,donorDir,stockDir,token,adapter);
        // An experimental output must still match the explicit device/version/ABI inputs.
        string[] invalid={"missing-property","property-mismatch","missing-properties","ambiguous-properties",
            "stock-version","empty-source","required-image"};
        if(analysis.Issues.Any(x=>invalid.Contains(x.Code,StringComparer.Ordinal)))
            throw new InvalidDataException("Source identity or required-partition checks failed; run port-adapt first.");
        if(firmware!=null&&XiaomiFirmwareArchive.RequireStock(analysis)!=firmware.Requirement)
            throw new InvalidDataException("Stock firmware requirement changed; analyze again.");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jobs=new List<(PortSelection Selection,PortImage Image,string Source)>();
        var candidates=analysis.Candidates.ToDictionary(c=>c.Partition,StringComparer.OrdinalIgnoreCase);
        var sourcePaths=new Dictionary<string,Dictionary<string,string>>(StringComparer.Ordinal);
        long total=0;
        foreach(var s in recipe.Partitions)
        {
            token.ThrowIfCancellationRequested();
            if(s==null||s.Partition==null||s.Partition.Length is <1 or >128||
                !s.Partition.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')||
                !seen.Add(s.Partition)||s.Role is not ("base" or "donor"))
                throw new InvalidDataException("Invalid, duplicate or non-OS selection. Stock firmware remains inventory-only.");
            var candidate=candidates.GetValueOrDefault(s.Partition);
            if(candidate==null||candidate.Status!="review"||candidate.Role!=s.Role||candidate.Image==null)
                throw new InvalidDataException("Selection is outside current adapter policy: "+s.Partition);
            var image=candidate.Image;
            if(!image.Sha256.Equals(SuperBuildRecipe.Digest(s.Sha256),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Selection SHA-256 differs from fresh inventory.");
            if(image.Bytes<=0||image.Bytes>recipe.MaxBytes-total)throw new InvalidDataException("Port workspace size limit exceeded.");
            bool boot=s.Partition.Equals("boot",StringComparison.OrdinalIgnoreCase)||s.Partition.Equals("init_boot",StringComparison.OrdinalIgnoreCase);
            bool vendorBoot=s.Partition.Equals("vendor_boot",StringComparison.OrdinalIgnoreCase);
            bool dtbo=s.Partition.Equals("dtbo",StringComparison.OrdinalIgnoreCase);
            if(boot?image.Kind!=ImageKind.Boot:vendorBoot?image.Kind!=ImageKind.VendorBoot:
                !dtbo&&image.Kind is not (ImageKind.Ext4 or ImageKind.Erofs or ImageKind.Sparse))
                throw new InvalidDataException("Unexpected partition format: "+s.Partition);
            var dir=analysis.Sources.Single(x=>x.Role==s.Role).Directory;
            if(!sourcePaths.TryGetValue(dir,out var paths))
            {
                paths=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                int scanned=0;
                foreach(string path in Directory.EnumerateFiles(dir))
                {
                    token.ThrowIfCancellationRequested();
                    if(++scanned>10000)throw new InvalidDataException("Source directory entry limit exceeded.");
                    if(!Path.GetExtension(path).Equals(".img",StringComparison.OrdinalIgnoreCase))continue;
                    if(!paths.TryAdd(Path.GetFileNameWithoutExtension(path),path))
                        throw new InvalidDataException("Duplicate source image after inventory.");
                }
                sourcePaths.Add(dir,paths);
            }
            if(!paths.TryGetValue(image.Name,out string? source)||
                !Path.GetFileNameWithoutExtension(source).Equals(image.Name,StringComparison.Ordinal))
                throw new InvalidDataException("Source image changed after inventory.");
            ImageWorkspace.Ordinary(source);
            jobs.Add((s,image,source));total+=image.Bytes;
        }
        output=PipelinePaths.NewDirectory(output,analysis.Sources.Select(s=>s.Directory).ToArray());
        var parent=Directory.GetParent(output)??throw new IOException("Missing output parent.");
        if(!parent.Exists)throw new DirectoryNotFoundException(parent.FullName);
        foreach(var source in analysis.Sources)
        {
            string rel=Path.GetRelativePath(source.Directory,output);
            if(!Path.IsPathRooted(rel)&&rel!=".."&&!rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Output must be outside every input directory.");
        }
        string stage=Path.Combine(parent.FullName,".romforge-port-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        byte[]? rented=null;
        try
        {
            string images=Directory.CreateDirectory(Path.Combine(stage,"partitions")).FullName;
            var rows=new List<StagedPortPartition>();const int bufferSize=1024*1024;
            var buffer=rented=ArrayPool<byte>.Shared.Rent(bufferSize);
            foreach(var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                string name=job.Selection.Partition.ToLowerInvariant()+".img";
                string dest=Path.Combine(images,name);
                ImageWorkspace.Ordinary(job.Source);
                await using var input=new FileStream(job.Source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
                if(input.Length!=job.Image.Bytes)throw new InvalidDataException("Source size changed.");
                if(job.Selection.Partition.Equals("dtbo",StringComparison.OrdinalIgnoreCase))_ = DtboReader.Read(input);
                else if(job.Image.Kind is ImageKind.Boot or ImageKind.VendorBoot)_ = BootImageReader.Read(input);
                input.Position=0;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using(var sink=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous))
                {
                    long left=input.Length;
                    while(left>0)
                    {
                        token.ThrowIfCancellationRequested();
                        int n=(int)Math.Min(left,bufferSize);
                        await input.ReadExactlyAsync(buffer.AsMemory(0,n),token);
                        hash.AppendData(buffer,0,n);await sink.WriteAsync(buffer.AsMemory(0,n),token);left-=n;
                    }
                    if(input.ReadByte()!=-1||Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(job.Selection.Sha256))
                        throw new InvalidDataException("Source changed during staging.");
                    sink.Flush(true);
                }
                rows.Add(new(job.Selection.Partition,job.Selection.Role,"partitions/"+name,job.Image.Bytes,job.Image.Sha256,job.Image.Kind));
            }
            StagedFirmwarePackage? firmwarePackage=null;
            if(firmware!=null)
            {
                firmwarePackage=await XiaomiFirmwareArchive.StageAsync(firmware,Path.Combine(stage,"firmware"),recipe.MaxBytes-total,token);
                total+=firmwarePackage.Bytes;
            }
            var result=new PortExecutionResult("REVIEW_WORKSPACE",false,output,profile.Codename,total,rows.AsReadOnly(),analysis.Issues,firmwarePackage);
            using(var file=File.Create(Path.Combine(stage,"port-manifest.json")))
                JsonSerializer.Serialize(file,result,RecipeJson.Options);
            token.ThrowIfCancellationRequested();Directory.Move(stage,output);return result;
        }
        finally{if(rented!=null)ArrayPool<byte>.Shared.Return(rented);if(Directory.Exists(stage))Directory.Delete(stage,true);}
    }
}
internal static class RecipeJson
{
    internal static readonly JsonSerializerOptions Options=new(JsonSerializerDefaults.Web)
    {MaxDepth=16,WriteIndented=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    internal static T Read<T>(string file)
    {
        ImageWorkspace.Ordinary(file);
        using var input=File.OpenRead(file);
        if(input.Length>1024*1024)throw new InvalidDataException("Recipe too large.");
        using var document=JsonDocument.Parse(input,new JsonDocumentOptions{MaxDepth=16});
        void Unique(JsonElement e)
        {
            if(e.ValueKind==JsonValueKind.Object)
            {
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var p in e.EnumerateObject())
                {if(!seen.Add(p.Name))throw new InvalidDataException("Duplicate recipe field.");Unique(p.Value);}
            }
            else if(e.ValueKind==JsonValueKind.Array)foreach(var item in e.EnumerateArray())Unique(item);
        }
        Unique(document.RootElement);
        return document.RootElement.Deserialize<T>(Options)??throw new InvalidDataException("Empty recipe.");
    }
}
