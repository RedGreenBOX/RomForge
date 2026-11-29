using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace RomForge.Core;

public sealed record AndroidFsBuildRecipe(int SchemaVersion,string Format,string SourceDirectory,string OutputImage,
    string MountPoint,string FsConfig,string FileContexts,long MaxBytes,string Compression,ToolSpec Mkfs,ToolSpec? Populate);
public sealed record AndroidFsBuildResult(string Output,string Format,long Bytes,string Sha256,string Status,
    bool MetadataRoundtripVerified,bool FlashEnabled,IReadOnlyList<ToolResult> Tools);

/// <summary>Optional Android-compatible external build backend; not a native filesystem writer.</summary>
public static class AndroidFileSystemBuilder
{
    public static AndroidFsBuildRecipe ReadRecipe(string filename)
    {
        using var file=File.OpenRead(filename);
        if(file.Length>1024*1024)throw new InvalidDataException("Build recipe too large.");
        var options=new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,MaxDepth=12};
        return JsonSerializer.Deserialize<AndroidFsBuildRecipe>(file,options)??throw new InvalidDataException("Missing build recipe.");
    }
    public static async Task<AndroidFsBuildResult> BuildAsync(AndroidFsBuildRecipe r,CancellationToken token=default)
    {
        if(r.SchemaVersion!=1||r.Format is not ("erofs" or "ext4")||r.MaxBytes<4096||r.MaxBytes%4096!=0)
            throw new InvalidDataException("Invalid build settings.");
        if(r.MountPoint!="/"&&(!r.MountPoint.StartsWith('/')||r.MountPoint.Length>65||
            !r.MountPoint[1..].All(c=>char.IsAsciiLetterOrDigit(c)||c=='_')))
            throw new InvalidDataException("Invalid mount point.");
        if(r.Format=="ext4"?(r.Compression!="none"||r.Populate==null):r.Compression is not ("none" or "lz4" or "lz4hc"))
            throw new InvalidDataException("Unsupported compression or missing population tool.");
        string Full(string path)
        {
            if(!Path.IsPathFullyQualified(path))throw new ArgumentException("Explicit absolute paths required.");
            return Path.GetFullPath(path);
        }
        string source=Path.TrimEndingDirectorySeparator(Full(r.SourceDirectory)),dest=Full(r.OutputImage);
        string config=Full(r.FsConfig),contexts=Full(r.FileContexts);
        ImageWorkspace.Ordinary(config);ImageWorkspace.Ordinary(contexts);
        if(!Directory.Exists(source)||Path.Exists(dest))throw new IOException("Missing source or existing output.");
        if(Path.GetRelativePath(source,dest) is var relative&&!Path.IsPathRooted(relative)&&
            relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
            throw new InvalidDataException("Output must be outside the source tree.");
        // The backend only consumes ordinary files/directories in a trusted, stable tree.
        // Symlinks and special files require a future Linux-native metadata backend.
        long contentBytes=0;int count=0;
        var queue=new Stack<string>();queue.Push(source);
        for(DirectoryInfo? d=new(source);d!=null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Linked source directory.");
        while(queue.Count>0)
        {
            token.ThrowIfCancellationRequested();
            foreach(var path in Directory.EnumerateFileSystemEntries(queue.Pop()))
            {
                token.ThrowIfCancellationRequested();
                if(++count>250000)throw new InvalidDataException("Source entry limit exceeded.");
                var attr=File.GetAttributes(path);
                if((attr&FileAttributes.ReparsePoint)!=0)throw new NotSupportedException("Linked source entries are unsupported.");
                if((attr&FileAttributes.Directory)!=0)queue.Push(path);
                else
                {
                    long n=new FileInfo(path).Length;
                    if(n<0||n>r.MaxBytes-contentBytes)throw new InvalidDataException("Source content exceeds budget.");
                    contentBytes+=n;
                }
            }
        }
        string parent=Directory.GetParent(dest)?.FullName??throw new IOException("Missing output parent.");
        if(!Directory.Exists(parent))throw new DirectoryNotFoundException(parent);
        string stage=Path.Combine(parent,".romforge-fs-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string image=Path.Combine(stage,"image.img");var results=new List<ToolResult>();
            async Task Run(ToolSpec tool,IReadOnlyList<string> args)
            {
                var result=await ToolRunner.RunAsync(tool,args,stage,token);results.Add(result);
                if(!result.Succeeded)throw new IOException("Image tool failed: "+result.ExitCode+" "+result.StandardError);
            }
            if(r.Format=="erofs")
            {
                var args=new List<string>{"-b","4096","--mount-point",r.MountPoint,"--fs-config-file",config,"--file-contexts",contexts};
                if(r.Compression!="none")args.AddRange(new[]{"-z",r.Compression});
                args.Add(image);args.Add(source);await Run(r.Mkfs,args);
            }
            else
            {
                using(File.Create(image)){}
                await Run(r.Mkfs,new[]{"-F","-t","ext4","-b","4096","-I","256","-m","0","-O","^has_journal","-M",r.MountPoint,image,
                    (r.MaxBytes/4096).ToString(CultureInfo.InvariantCulture)});
                await Run(r.Populate!,new[]{"-e","-C",config,"-S",contexts,"-f",source,"-a",r.MountPoint,image});
            }
            ImageWorkspace.Ordinary(image);
            long length;string sha;
            using(var input=File.OpenRead(image))
            {
                length=input.Length;
                if(length<=0||length>r.MaxBytes)throw new InvalidDataException("Generated image exceeds size limit.");
                var info=FileSystemInspector.Read(input);
                if(info.Format!=(r.Format=="erofs"?"EROFS":"EXT"))throw new InvalidDataException("Unexpected output filesystem.");
                input.Position=0;sha=Convert.ToHexStringLower(await SHA256.HashDataAsync(input,token));
            }
            token.ThrowIfCancellationRequested();File.Move(image,dest,false);
            return new(dest,r.Format,length,sha,"EXPERIMENTAL_IMAGE",false,false,results.AsReadOnly());
        }
        finally{Directory.Delete(stage,true);}
    }
}
