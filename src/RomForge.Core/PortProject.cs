using System.Text.Json;
namespace RomForge.Core;

public sealed record PortProject(int SchemaVersion,string Name,string ProfileFile,string AdapterFile,string BaseDirectory,
    string DonorDirectory,string StockDirectory,string OutputDirectory,long MaxBytes,bool AutoFirmware=false,string? FirmwareSha256=null,string? FirmwareArchive=null)
{
    public static PortProject ReadFile(string filename)=>Validate(RecipeJson.Read<PortProject>(filename));
    public static PortProject Validate(PortProject p)
    {
        if(p.SchemaVersion!=1||string.IsNullOrWhiteSpace(p.Name)||p.Name.Length>128||p.Name.Any(char.IsControl)||p.MaxBytes<=0)
            throw new InvalidDataException("Invalid project configuration.");
        string Full(string value)
        {
            if(string.IsNullOrWhiteSpace(value)||!Path.IsPathFullyQualified(value))
                throw new InvalidDataException("Project paths must be absolute.");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        string? firmwarePin=string.IsNullOrWhiteSpace(p.FirmwareSha256)?null:SuperBuildRecipe.Digest(p.FirmwareSha256.Trim());
        string? archive=string.IsNullOrWhiteSpace(p.FirmwareArchive)?null:Full(p.FirmwareArchive.Trim());
        if(!p.AutoFirmware&&(firmwarePin!=null||archive!=null))throw new InvalidDataException("Firmware options require firmware preparation.");
        if(archive!=null&&!Path.GetExtension(archive).Equals(".zip",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Firmware archive must be a ZIP file.");
        var result=p with{FirmwareArchive=archive,FirmwareSha256=firmwarePin,ProfileFile=string.IsNullOrWhiteSpace(p.ProfileFile)?"":Full(p.ProfileFile),AdapterFile=string.IsNullOrWhiteSpace(p.AdapterFile)?"":Full(p.AdapterFile),
            BaseDirectory=Full(p.BaseDirectory),DonorDirectory=Full(p.DonorDirectory),
            StockDirectory=Full(p.StockDirectory),OutputDirectory=Full(p.OutputDirectory)};
        var inputs=new[]{result.BaseDirectory,result.DonorDirectory,result.StockDirectory};
        if(inputs.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=3)
            throw new InvalidDataException("Three distinct input directories required.");
        foreach(string input in inputs)
        {
            string relative=Path.GetRelativePath(input,result.OutputDirectory);
            if(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new InvalidDataException("Output must be outside input directories.");
        }
        return result;
    }
    public void SaveNew(string filename)=>ProjectFiles.WriteNew(filename,Validate(this));
}

public sealed record ProjectAnalysis(PortProject Project,string ProfileSha256,string AdapterSha256,PortAnalysis Analysis);

/// <summary>Project configuration and explicit recipe generation, with optional exact stock firmware preparation.</summary>
public static class ProjectPlanner
{
    private static readonly string[] IdentityBlockers=["missing-property","property-mismatch","missing-properties",
        "ambiguous-properties","stock-version","empty-source","required-image"];
    public static async Task<ProjectAnalysis> AnalyzeAsync(PortProject project,CancellationToken token=default)
    {
        project=PortProject.Validate(project);
        var (profile,adapter,ph,ah)=ReadInputs(project,token);
        var analysis=profile==null
            ?await PortPlanner.AnalyzeAutoAsync(project.BaseDirectory,project.DonorDirectory,project.StockDirectory,token,adapter)
            :await PortPlanner.AnalyzeAsync(profile,project.BaseDirectory,project.DonorDirectory,project.StockDirectory,token,adapter);
        if(OptionalHash(project.ProfileFile,token)!=ph||OptionalHash(project.AdapterFile,token)!=ah)
            throw new InvalidDataException("Profile or adapter changed during analysis.");
        return new(project,ph,ah,analysis);
    }
    public static bool CanPrepare(ProjectAnalysis a)=>!a.Analysis.Issues.Any(x=>IdentityBlockers.Contains(x.Code,StringComparer.Ordinal));
    public static bool Eligible(PortCandidate candidate)=>candidate.Status=="review"&&
        candidate.Role is "base" or "donor"&&candidate.Image!=null&&PortPlanner.SupportsReviewFormat(candidate.Partition,candidate.Image.Kind);
    public static PortExecutionRecipe CreateRecipe(ProjectAnalysis snapshot,IEnumerable<string> selected)
    {
        if(!CanPrepare(snapshot))throw new InvalidDataException("Resolve source identity blockers before preparing a recipe.");
        var names=selected.ToArray();
        if(names.Length is <1 or >128||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)
            throw new InvalidDataException("Select distinct eligible OS partitions.");
        var candidates=snapshot.Analysis.Candidates.ToDictionary(x=>x.Partition,StringComparer.OrdinalIgnoreCase);
        var rows=new List<PortSelection>();long bytes=0;
        foreach(string name in names.Order(StringComparer.Ordinal))
        {
            if(!candidates.TryGetValue(name,out var candidate)||!Eligible(candidate))
                throw new InvalidDataException("Ineligible selection: "+name);
            var image=candidate.Image!;
            if(image.Bytes<=0||image.Bytes>snapshot.Project.MaxBytes-bytes)
                throw new InvalidDataException("Selection exceeds project size limit.");
            bytes+=image.Bytes;
            rows.Add(new(candidate.Partition,candidate.Role,SuperBuildRecipe.Digest(image.Sha256)));
        }
        foreach(string required in new[]{"boot","vendor","system"})
            if(!rows.Any(r=>r.Partition.Equals(required,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Required review partition not selected: "+required);
        return new(1,snapshot.Analysis.Profile.Codename,snapshot.Project.MaxBytes,rows.AsReadOnly());
    }
    public static void SaveRecipe(ProjectAnalysis snapshot,IEnumerable<string> selected,string filename)
        =>ProjectFiles.WriteNew(filename,CreateRecipe(snapshot,selected));
    public static async Task<PortExecutionResult> ExecuteAsync(ProjectAnalysis snapshot,IEnumerable<string> selected,CancellationToken token=default)
    {
        var recipe=CreateRecipe(snapshot,selected);
        var p=PortProject.Validate(snapshot.Project);
        var (profile,adapter,ph,ah)=ReadInputs(p,token);
        if(ph!=snapshot.ProfileSha256||ah!=snapshot.AdapterSha256)
            throw new InvalidDataException("Profile or adapter changed; analyze again.");
        XiaomiFirmwareBundle? firmware=null;
        if(p.AutoFirmware)
        {
            var requirement=XiaomiFirmwareArchive.RequireStock(snapshot.Analysis);
            XiaomiFirmwareDownload downloaded;
            if(p.FirmwareArchive!=null)
                downloaded=await XiaomiFirmwareDownloader.ImportLocalAsync(requirement,p.FirmwareArchive,p.FirmwareSha256,token);
            else
            {
                string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if(string.IsNullOrWhiteSpace(local))throw new IOException("Local application data path unavailable.");
                string cache=Path.Combine(local,"RomForge","FirmwareCache");
                downloaded=await XiaomiFirmwareDownloader.DownloadAsync(requirement.Codename,requirement.Region,
                    requirement.AndroidMajor,requirement.ExactVersion,cache,p.FirmwareSha256,token);
            }
            firmware=new(requirement,downloaded);
        }
        // Executor performs fresh analysis and checks all selected image and firmware digests.
        return await PortRecipeExecutor.ExecuteAsync(profile??snapshot.Analysis.Profile,adapter,p.BaseDirectory,p.DonorDirectory,
            p.StockDirectory,recipe,p.OutputDirectory,token,firmware);
    }
    private static string OptionalHash(string path,CancellationToken token)=>path.Length==0?"":PipelinePaths.Hash(path,token);
    private static (PortProfile? Profile,PortAdapterPolicy? Adapter,string ProfileHash,string AdapterHash)
        ReadInputs(PortProject p,CancellationToken token)
    {
        string ph=OptionalHash(p.ProfileFile,token),ah=OptionalHash(p.AdapterFile,token);
        PortProfile? profile=null;
        if(p.ProfileFile.Length!=0){using var f=File.OpenRead(p.ProfileFile);profile=PortProfile.Read(f);}
        var adapter=p.AdapterFile.Length==0?null:PortAdapterPolicy.ReadFile(p.AdapterFile);
        if(OptionalHash(p.ProfileFile,token)!=ph||OptionalHash(p.AdapterFile,token)!=ah)
            throw new InvalidDataException("Profile or adapter changed while reading.");
        return(profile,adapter,ph,ah);
    }
}
internal static class ProjectFiles
{
    internal static void WriteNew<T>(string filename,T value)
    {
        string path=Path.GetFullPath(filename);
        if(Path.Exists(path))throw new IOException("File already exists. Choose a new filename.");
        var parent=Directory.GetParent(path)??throw new IOException("Missing parent directory.");
        if(!parent.Exists)throw new DirectoryNotFoundException(parent.FullName);
        for(var d=parent;d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked destination directory.");
        string temp=path+"."+Guid.NewGuid().ToString("N")+".partial";bool created=false;
        try
        {
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;JsonSerializer.Serialize(file,value,RecipeJson.Options);file.Flush(true);}
            File.Move(temp,path,false);created=false;
        }
        finally{if(created)File.Delete(temp);}
    }
}
