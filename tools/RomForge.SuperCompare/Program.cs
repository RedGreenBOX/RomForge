using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RomForge.Core;

var compatibility = args.Length > 0 && args[0] == "firmware-compat";
var onyxAdapt = args.Length > 0 && args[0] == "onyx-prepare";
var firmwarePipeline = args.Length > 0 && args[0] == "firmware-pipeline";
var avbSign = args.Length > 0 && args[0] == "avb-sign";
var avbKey = args.Length > 0 && args[0] == "avb-key-digest";
var avbVerify = args.Length > 0 && args[0] == "avb-verify";
var avbTree = args.Length > 0 && args[0] == "avb-tree";
var nativeExt4 = args.Length > 0 && args[0] == "native-ext4";
var ext4Layout = args.Length > 0 && args[0] == "ext4-layout";
var nativeErofs = args.Length > 0 && args[0] == "native-erofs";
var workspaceLinks = args.Length > 0 && args[0] == "workspace-links";
var ramdiskInspect = args.Length > 0 && args[0] == "ramdisk-inspect";
var ramdiskRepack = args.Length > 0 && args[0] == "ramdisk-repack";
var bootRepack = args.Length > 0 && args[0] == "boot-repack";
var bootExtract = args.Length > 0 && args[0] == "boot-extract";
var portPipeline = args.Length > 0 && args[0] == "port-pipeline";
var vintfCompare = args.Length > 0 && args[0] == "vintf-compare";
var elfResolve = args.Length > 0 && args[0] == "elf-resolve";
var workspacePatch = args.Length > 0 && args[0] == "workspace-patch";
var partitionRebuild = args.Length > 0 && args[0] == "partition-rebuild";
var superPrepare = args.Length > 0 && args[0] == "super-prepare";
var portExecute = args.Length > 0 && args[0] == "port-execute";
var textPatch = args.Length > 0 && args[0] == "text-patch";
var metadataExport = args.Length > 0 && args[0] == "metadata-export";
var workspaceCompare = args.Length > 0 && args[0] == "workspace-compare";
var portAdapt = args.Length > 0 && args[0] == "port-adapt";
var workspaceExport = args.Length > 0 && args[0] == "workspace-export";
var workspaceMaterialize = args.Length > 0 && args[0] == "workspace-materialize";
var fsBuild = args.Length > 0 && args[0] == "fs-build";
var superResize = args.Length > 0 && args[0] == "super-resize";
var superRepack = args.Length > 0 && args[0] == "super-repack";
var avbInspect = args.Length > 0 && args[0] == "avb-inspect";
var superBudget = args.Length > 0 && args[0] == "super-budget";
var erofsXattrs = args.Length > 0 && args[0] == "erofs-xattrs";
var erofsClusters = args.Length > 0 && args[0] == "erofs-clusters";
var treeCompare = args.Length > 0 && args[0] == "fs-compare";
var imageProps = args.Length > 0 && args[0] == "image-props";
var extXattrs = args.Length > 0 && args[0] == "ext-xattrs";
var portPlan = args.Length > 0 && args[0] == "port-plan";
var propInspect = args.Length > 0 && args[0] == "prop-inspect";
var kernelInspect = args.Length > 0 && args[0] == "kernel-inspect";
var vintfInspect = args.Length > 0 && args[0] == "vintf-inspect";
var elfInspect = args.Length > 0 && args[0] == "elf-inspect";
var contextsInspect = args.Length > 0 && args[0] == "contexts-inspect";
var fstabInspect = args.Length > 0 && args[0] == "fstab-inspect";
var bootInspect = args.Length > 0 && args[0] == "boot-inspect";
var dtboInspect = args.Length > 0 && args[0] == "dtbo-inspect";
var extList = args.Length > 0 && args[0] == "ext-list";
var fsInspect = args.Length > 0 && args[0] == "fs-inspect";
var erofsList = args.Length > 0 && args[0] == "erofs-list";
var import = args.Length > 0 && args[0] == "import";
var payload = args.Length > 0 && args[0] == "payload-extract";
var inspect = args.Length is > 0 and < 4 && args[0] == "inspect";
var extract = args.Length > 0 && args[0] == "extract";
var compare = args.Length is 4 or 5 && args[0] == "compare";
var valid = compatibility ? args.Length == 3
    : onyxAdapt ? args.Length == 3
    : firmwarePipeline ? args.Length == 4
    : avbSign ? args.Length == 5
    : avbKey ? args.Length == 2
    : avbVerify ? args.Length == 6 && long.TryParse(args[5],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : avbTree ? args.Length == 4
    : nativeExt4 ? args.Length == 4
    : ext4Layout ? args.Length == 3 && long.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : nativeErofs ? args.Length == 4
    : workspaceLinks ? args.Length == 4 && long.TryParse(args[3],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : ramdiskInspect ? args.Length == 3 && int.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : ramdiskRepack ? args.Length == 4
    : bootRepack ? args.Length == 5
    : bootExtract ? args.Length == 5 && long.TryParse(args[4],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : portPipeline ? args.Length == 4
    : vintfCompare ? args.Length >= 3
    : elfResolve ? args.Length >= 3 && long.TryParse(args[1],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : workspacePatch || partitionRebuild || superPrepare ? args.Length == 4
    : portExecute ? args.Length == 8
    : textPatch ? args.Length == 4
    : metadataExport ? args.Length == 4
    : workspaceCompare ? args.Length == 3
    : portAdapt ? args.Length == 6
    : workspaceExport ? args.Length == 4 && long.TryParse(args[3],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : workspaceMaterialize ? args.Length == 4 && long.TryParse(args[3],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : fsBuild ? args.Length == 2
    : superResize ? args.Length == 4
    : superRepack ? args.Length >= 9 && (args.Length-6)%3==0 && IsSlot(args,3) && long.TryParse(args[4],NumberStyles.None,CultureInfo.InvariantCulture,out _)
    : avbInspect ? args.Length == 2
    : superBudget ? args.Length >= 4 && IsSlot(args, 2) && ulong.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : erofsXattrs || erofsClusters ? args.Length == 3 && ulong.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : treeCompare ? args.Length == 5 && long.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : imageProps ? args.Length == 2
    : extXattrs ? args.Length == 3 && uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : portPlan ? args.Length == 5
    : propInspect || kernelInspect ? args.Length == 2
    : vintfInspect || elfInspect || contextsInspect ? args.Length == 2
    : fstabInspect ? args.Length == 2
    : bootInspect || dtboInspect ? args.Length == 2
    : extList ? args.Length == 2 || args.Length == 3 && uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : fsInspect ? args.Length == 2
    : erofsList ? args.Length == 2 || args.Length == 3 && ulong.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : import ? args.Length == 4 && long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : payload ? args.Length == 5 && long.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out _)
    : inspect ? args.Length is 2 or 3 && IsSlot(args, 2)
    : extract ? args.Length >= 4 && (args[3] != "--slot" || args.Length >= 6 && IsSlot(args, 4))
    : args.Length is 4 or 5 && IsSlot(args, 4);
if (!valid)
{
    Console.Error.WriteLine("Usage: RomForge.SuperCompare compare STOCK.img REBUILT.img REPORT.json [SLOT]");
    Console.Error.WriteLine("       RomForge.SuperCompare STOCK.img REBUILT.img TOOL_DIR REPORT.json [SLOT] (legacy)");
    Console.Error.WriteLine("       RomForge.SuperCompare inspect SUPER.img [SLOT]");
    Console.Error.WriteLine("       RomForge.SuperCompare extract SUPER.img OUTPUT_DIR [--slot N] PARTITION [...]");
    Console.Error.WriteLine("       RomForge.SuperCompare import ROM.zip|ROM.tgz|payload.bin|IMAGE.img OUTPUT_DIR MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare payload-extract payload.bin PARTITION OUTPUT.img MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare fs-inspect RAW.img");
    Console.Error.WriteLine("       RomForge.SuperCompare erofs-list RAW.img [NID]");
    Console.Error.WriteLine("       RomForge.SuperCompare boot-inspect BOOT.img");
    Console.Error.WriteLine("       RomForge.SuperCompare dtbo-inspect DTBO.img");
    Console.Error.WriteLine("       RomForge.SuperCompare ext-list RAW.img [INODE]");
    Console.Error.WriteLine("       RomForge.SuperCompare fstab-inspect FSTAB");
    Console.Error.WriteLine("       RomForge.SuperCompare vintf-inspect MANIFEST.xml");
    Console.Error.WriteLine("       RomForge.SuperCompare elf-inspect LIBRARY.so");
    Console.Error.WriteLine("       RomForge.SuperCompare contexts-inspect FILE_CONTEXTS");
    Console.Error.WriteLine("       RomForge.SuperCompare prop-inspect BUILD.prop");
    Console.Error.WriteLine("       RomForge.SuperCompare kernel-inspect KERNEL.config");
    Console.Error.WriteLine("       RomForge.SuperCompare port-plan PROFILE.json BASE_DIR DONOR_DIR STOCK_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare fs-compare BASE.img DONOR.img STOCK.img MAX_HASH_BYTES_PER_IMAGE");
    Console.Error.WriteLine("       RomForge.SuperCompare image-props SYSTEM.img");
    Console.Error.WriteLine("       RomForge.SuperCompare ext-xattrs RAW.img INODE");
    Console.Error.WriteLine("       RomForge.SuperCompare erofs-xattrs RAW.img NID");
    Console.Error.WriteLine("       RomForge.SuperCompare erofs-clusters RAW.img NID");
    Console.Error.WriteLine("       RomForge.SuperCompare avb-inspect RAW.img");
    Console.Error.WriteLine("       RomForge.SuperCompare super-budget SUPER.img SLOT RESERVE_BYTES [PARTITION=BYTES ...]");
    Console.Error.WriteLine("       RomForge.SuperCompare super-repack RAW_SUPER.img OUTPUT.img SLOT MAX_BYTES SOURCE_SHA256 PARTITION REPLACEMENT.img SHA256 [...]");
    Console.Error.WriteLine("       RomForge.SuperCompare super-resize RAW_SUPER.img OUTPUT.img RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare workspace-export RAW.img OUTPUT_DIR MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare workspace-materialize WORKSPACE OUTPUT_DIR MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare fs-build BUILD.json");
    Console.Error.WriteLine("       RomForge.SuperCompare metadata-export WORKSPACE MOUNT_POINT OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare workspace-compare BEFORE_WORKSPACE AFTER_WORKSPACE");
    Console.Error.WriteLine("       RomForge.SuperCompare port-adapt PROFILE.json ADAPTER.json BASE_DIR DONOR_DIR STOCK_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare port-execute PROFILE.json ADAPTER.json BASE_DIR DONOR_DIR STOCK_DIR RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare text-patch SOURCE OUTPUT RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare workspace-patch WORKSPACE RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare partition-rebuild WORKSPACE RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare super-prepare RAW_SUPER.img RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare port-pipeline RAW_SUPER.img RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare vintf-compare MATRIX.xml MANIFEST.xml [...]");
    Console.Error.WriteLine("       RomForge.SuperCompare elf-resolve MAX_SCAN_BYTES WORKSPACE [...]");
    Console.Error.WriteLine("       RomForge.SuperCompare ramdisk-inspect RAMDISK MAX_DECODED_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare ramdisk-repack RAMDISK OUTPUT RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare boot-extract BOOT.img SECTION OUTPUT MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare boot-repack BOOT.img RAMDISK OUTPUT.img RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare workspace-links WORKSPACE OUTPUT_DIR MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare native-erofs WORKSPACE OUTPUT.img RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare ext4-layout WORKSPACE MAX_IMAGE_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare native-ext4 WORKSPACE OUTPUT.img RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare avb-verify VBMETA.img PARTITION RAW.img TRUSTED_AVB_KEY_SHA256 MAX_BYTES");
    Console.Error.WriteLine("       RomForge.SuperCompare avb-tree RAW.img TREE.bin RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare avb-sign RAW.img OUTPUT.img PRIVATE.pem RECIPE.json");
    Console.Error.WriteLine("       RomForge.SuperCompare avb-key-digest KEY.pem");
    Console.Error.WriteLine("       RomForge.SuperCompare firmware-pipeline RECIPE.json PRIVATE.pem OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare onyx-prepare RECIPE.json OUTPUT_DIR");
    Console.Error.WriteLine("       RomForge.SuperCompare firmware-compat RECIPE.json REPORT.json");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    if(compatibility)
    {
        var result=FirmwareCompatibility.Analyze(CompatibilityRecipe.ReadFile(args[1]),cancellation.Token);
        string output=Path.GetFullPath(args[2]);
        using(var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            JsonSerializer.Serialize(file,result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
        Console.WriteLine(output);
        return 0;
    }
    if(onyxAdapt)
    {
        var result=await OnyxAdaptationPlanner.PrepareAsync(OnyxAdaptationRecipe.ReadFile(args[1]),args[2],cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(firmwarePipeline)
    {
        var result=await FirmwarePipeline.RunAsync(args[3],args[2],FirmwarePipelineRecipe.ReadFile(args[1]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(avbKey)
    {
        Console.WriteLine(AvbWriter.PublicKeyDigest(args[1]));
        return 0;
    }
    if(avbSign)
    {
        var result=AvbWriter.Build(args[1],args[2],args[3],AvbSigningRecipe.ReadFile(args[4]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(avbVerify)
    {
        var result=AvbVerifier.Verify(args[1],args[2],args[3],args[4],long.Parse(args[5],CultureInfo.InvariantCulture),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(avbTree)
    {
        var result=AvbHashTree.Generate(args[1],args[2],AvbTreeRecipe.ReadFile(args[3]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(nativeExt4)
    {
        var result=NativeExt4Writer.Build(args[1],args[2],NativeExt4Recipe.ReadFile(args[3]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(ext4Layout)
    {
        var report=Ext4LayoutPlanner.PlanWorkspace(args[1],long.Parse(args[2],CultureInfo.InvariantCulture),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(nativeErofs)
    {
        var result=NativeErofsWriter.Build(args[1],args[2],NativeErofsRecipe.ReadFile(args[3]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if(workspaceLinks)
    {
        var report=LinuxLinkMaterializer.Materialize(args[1],args[2],long.Parse(args[3],CultureInfo.InvariantCulture),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (ramdiskInspect || ramdiskRepack || bootRepack || bootExtract)
    {
        object report;
        if(ramdiskInspect)
            report=RamdiskEngine.Inspect(args[1],int.Parse(args[2],CultureInfo.InvariantCulture),cancellation.Token);
        else if(ramdiskRepack)
            report=RamdiskEngine.Repack(args[1],args[2],RamdiskEditRecipe.ReadFile(args[3]),cancellation.Token);
        else if(bootExtract)
            report=BootRepacker.Extract(args[1],args[2],args[3],long.Parse(args[4],CultureInfo.InvariantCulture),cancellation.Token);
        else report=BootRepacker.Repack(args[1],args[2],args[3],BootRepackRecipe.ReadFile(args[4]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (portPipeline || vintfCompare || elfResolve)
    {
        object report;
        if(portPipeline)
            report=await PortPipelineExecutor.RunAsync(args[1],args[3],PortPipelineRecipe.ReadFile(args[2]),cancellation.Token);
        else if(vintfCompare)
        {
            using var matrixInput=File.OpenRead(args[1]);
            var matrix=VintfInventory.Read(matrixInput);
            var providers=new List<VintfDocument>();
            foreach(var name in args.Skip(2))
            {
                using var manifestInput=File.OpenRead(name);providers.Add(VintfInventory.Read(manifestInput));
            }
            report=VintfCompatibility.Compare(matrix,providers);
        }
        else report=ElfDependencyResolver.Scan(args.Skip(2).ToArray(),long.Parse(args[1],CultureInfo.InvariantCulture),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (workspacePatch || partitionRebuild || superPrepare)
    {
        object report;
        if(workspacePatch)report=WorkspacePatchExecutor.Apply(args[1],args[3],WorkspacePatchRecipe.ReadFile(args[2]),cancellation.Token);
        else if(partitionRebuild)report=await PartitionRebuilder.BuildAsync(args[1],args[3],PartitionRebuildRecipe.ReadFile(args[2]),cancellation.Token);
        else report=await SuperRecipePreparer.PrepareAsync(args[1],args[3],SuperPreparationRecipe.ReadFile(args[2]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (portExecute || textPatch)
    {
        object report;
        if(portExecute)
        {
            using var targetProfile=File.OpenRead(args[1]);
            var policy=PortAdapterPolicy.ReadFile(args[2]);
            var recipe=PortExecutionRecipe.ReadFile(args[6]);
            report=await PortRecipeExecutor.ExecuteAsync(PortProfile.Read(targetProfile),policy,args[3],args[4],args[5],recipe,args[7],cancellation.Token);
        }
        else report=AndroidTextEditor.Apply(args[1],args[2],AndroidTextEditor.ReadRecipe(args[3]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (metadataExport || workspaceCompare || portAdapt)
    {
        object report;
        if(metadataExport)
            report=AndroidMetadataExporter.Export(ImageWorkspace.ReadManifest(args[1]),args[2],args[3],cancellation.Token);
        else if(workspaceCompare)
            report=WorkspaceRoundtrip.Compare(ImageWorkspace.ReadManifest(args[1]),ImageWorkspace.ReadManifest(args[2]));
        else
        {
            using var profileStream=File.OpenRead(args[1]);
            var policy=PortAdapterPolicy.ReadFile(args[2]);
            report=await PortPlanner.AnalyzeAsync(PortProfile.Read(profileStream),args[3],args[4],args[5],cancellation.Token,policy);
        }
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (workspaceExport || workspaceMaterialize || fsBuild)
    {
        object report;
        if(workspaceExport)
        {
            using var image=File.OpenRead(args[1]);
            report=ImageWorkspace.Export(image,args[2],long.Parse(args[3],CultureInfo.InvariantCulture),cancellation.Token);
        }
        else if(workspaceMaterialize)
            report=ImageWorkspace.Materialize(args[1],args[2],long.Parse(args[3],CultureInfo.InvariantCulture),cancellation.Token);
        else report=await AndroidFileSystemBuilder.BuildAsync(AndroidFileSystemBuilder.ReadRecipe(args[1]),cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (superResize)
    {
        var recipe=SuperBuildRecipe.ReadFile(args[3]);
        var result=await ResizedSuperBuilder.BuildAsync(args[1],args[2],recipe,cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (superRepack)
    {
        var replacements=new List<SuperReplacement>();
        for(int i=6;i<args.Length;i+=3)replacements.Add(new(args[i],args[i+1],args[i+2]));
        var result=await FixedSuperBuilder.BuildAsync(args[1],args[2],uint.Parse(args[3],CultureInfo.InvariantCulture),
            long.Parse(args[4],CultureInfo.InvariantCulture),args[5],replacements,cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (avbInspect || superBudget)
    {
        object report;
        if (avbInspect)
        {
            using var avbImage=File.OpenRead(args[1]);
            report=AvbInspector.Read(avbImage);
        }
        else
        {
            uint budgetSlot=uint.Parse(args[2],CultureInfo.InvariantCulture);
            ulong reserve=ulong.Parse(args[3],CultureInfo.InvariantCulture);
            var sizes=new Dictionary<string,ulong>(StringComparer.Ordinal);
            foreach(string item in args.Skip(4))
            {
                var pieces=item.Split('=');
                if(pieces.Length!=2||!ulong.TryParse(pieces[1],NumberStyles.None,CultureInfo.InvariantCulture,out ulong size)||!sizes.TryAdd(pieces[0],size))
                    throw new ArgumentException("Expected distinct PARTITION=BYTES.");
            }
            report=await WithRawImage(args[1],(image,_)=>Task.FromResult(SuperBudgetPlanner.Analyze(SuperMetadataReader.Read(image,budgetSlot),sizes,reserve)),cancellation.Token);
        }
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (erofsXattrs || erofsClusters)
    {
        using var image = File.OpenRead(args[1]);
        var fs = new ErofsFlatReader(image);
        ulong nid=ulong.Parse(args[2],CultureInfo.InvariantCulture);
        object report=erofsXattrs?(object)fs.ReadXattrs(nid):fs.ReadLegacyClusters(nid,cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (treeCompare || imageProps || extXattrs)
    {
        using var first=File.OpenRead(args[1]);
        object report;
        if(treeCompare)
        {
            using var donor=File.OpenRead(args[2]);using var stockImage=File.OpenRead(args[3]);
            long limit=long.Parse(args[4],CultureInfo.InvariantCulture);
            report=ImageTreeComparer.Compare(new VirtualImageReader(first).Inventory(limit,cancellation.Token),
                new VirtualImageReader(donor).Inventory(limit,cancellation.Token),new VirtualImageReader(stockImage).Inventory(limit,cancellation.Token));
        }
        else if(imageProps)report=new VirtualImageReader(first).ReadBuildProperties(cancellation.Token);
        else report=new Ext4Reader(first).ReadAllXattrs(uint.Parse(args[2],CultureInfo.InvariantCulture));
        Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true}));
        return 0;
    }
    if (portPlan || propInspect || kernelInspect)
    {
        object report;
        if (portPlan)
        {
            using var profile = File.OpenRead(args[1]);
            var target = PortProfile.Read(profile);
            report = await PortPlanner.AnalyzeAsync(target, args[2], args[3], args[4], cancellation.Token);
        }
        else
        {
            using var reader = File.OpenText(args[1]);
            report = propInspect ? (object)BuildPropertyReader.Read(reader) : KernelConfigReader.Read(reader);
        }
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (vintfInspect || elfInspect || contextsInspect)
    {
        using var stream = File.OpenRead(args[1]);
        object report;
        if (vintfInspect) report = VintfInventory.Read(stream);
        else if (elfInspect) report = ElfInspector.Read(stream);
        else { using var reader = new StreamReader(stream); report = FileContextsReader.Read(reader); }
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (fstabInspect)
    {
        using var reader = File.OpenText(args[1]);
        var entries = FstabReader.Read(reader);
        Console.WriteLine(JsonSerializer.Serialize(entries, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (bootInspect || dtboInspect || extList)
    {
        await using var image = File.OpenRead(args[1]);
        object report;
        if (bootInspect) report = BootImageReader.Read(image);
        else if (dtboInspect) report = DtboReader.Read(image);
        else report = new Ext4Reader(image).ListDirectory(args.Length == 3 ? uint.Parse(args[2], CultureInfo.InvariantCulture) : 2, cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (fsInspect || erofsList)
    {
        await using var image = File.OpenRead(args[1]);
        var info = FileSystemInspector.Read(image);
        object report = info;
        if (erofsList)
        {
            if (info.Format != "EROFS") throw new InvalidDataException("Expected raw EROFS.");
            var fs = new ErofsFlatReader(image);
            report = fs.ListDirectory(args.Length == 3 ? ulong.Parse(args[2], CultureInfo.InvariantCulture) : fs.RootNid, cancellation.Token);
        }
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (import)
    {
        var result = await RomArchiveImporter.ImportAsync(args[1], args[2],
            long.Parse(args[3], CultureInfo.InvariantCulture), cancellation.Token);
        Console.WriteLine($"Imported {result.Files.Count} file(s) to {result.Directory}");
        return 0;
    }
    if (payload)
    {
        var result = PayloadReader.ExtractFile(args[1], args[3], args[2],
            long.Parse(args[4], CultureInfo.InvariantCulture), cancellation.Token);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }
    if (inspect)
    {
        var slotNumber = args.Length == 3 ? uint.Parse(args[2], CultureInfo.InvariantCulture) : 0;
        var metadata = await WithRawImage(args[1], (image, _) => Task.FromResult(SuperMetadataReader.Read(image, slotNumber)),
            cancellation.Token);
        await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), metadata,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, cancellation.Token);
        Console.WriteLine();
        return 0;
    }

    if (extract)
    {
        var hasSlot = args[3] == "--slot";
        var slotNumber = hasSlot ? uint.Parse(args[4], CultureInfo.InvariantCulture) : 0;
        var names = args[(hasSlot ? 5 : 3)..];
        await WithRawImage(args[1], (image, _) => ExtractPartitions(image, slotNumber, args[2], names, cancellation.Token),
            cancellation.Token);
        return 0;
    }

    var stock = Path.GetFullPath(args[compare ? 1 : 0]);
    var rebuilt = Path.GetFullPath(args[compare ? 2 : 1]);
    var reportPath = Path.GetFullPath(args[3]);
    var slot = args.Length == 5 ? uint.Parse(args[4], CultureInfo.InvariantCulture) : 0;
    if (Path.Exists(reportPath))
        throw new IOException($"Report path already exists: {reportPath}");
    if (!File.Exists(stock) || !File.Exists(rebuilt))
        throw new FileNotFoundException("Both input images must exist.");

    var before = await ReadImage(stock, slot, cancellation.Token);
    var after = await ReadImage(rebuilt, slot, cancellation.Token);
    var differences = before.Partitions.Keys.Union(after.Partitions.Keys, StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .Select(name => new
        {
            name,
            stock = before.Partitions.GetValueOrDefault(name),
            rebuilt = after.Partitions.GetValueOrDefault(name)
        })
        .Where(partition => partition.stock != partition.rebuilt)
        .ToArray();
    var metadataMatches = ComparableMetadata(before.Metadata) == ComparableMetadata(after.Metadata);
    var matches = metadataMatches && differences.Length == 0;

    var stagingReport = reportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
        await using (var report = new FileStream(stagingReport, FileMode.CreateNew, FileAccess.Write))
        {
            await JsonSerializer.SerializeAsync(report, new
            {
                schemaVersion = 2,
                slot,
                matches,
                metadataMatches,
                stock = before,
                rebuilt = after,
                differences
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, cancellation.Token);
        }
        cancellation.Token.ThrowIfCancellationRequested();
        File.Move(stagingReport, reportPath);
    }
    finally
    {
        File.Delete(stagingReport);
    }

    Console.WriteLine(matches ? $"Images match for slot {slot}." : $"Differences found for slot {slot}.");
    Console.WriteLine(reportPath);
    return matches ? 0 : 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Operation cancelled.");
    return 130;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

static bool IsSlot(string[] arguments, int index) =>
    arguments.Length <= index || uint.TryParse(arguments[index], NumberStyles.None, CultureInfo.InvariantCulture, out _);

static async Task<T> WithRawImage<T>(string source, Func<Stream, ImageKind, Task<T>> operation, CancellationToken token)
{
    var kind = await ImageProbe.IdentifyFileAsync(source, token);
    if (kind == ImageKind.Super)
    {
        await using var image = File.OpenRead(source);
        return await operation(image, kind);
    }
    if (kind != ImageKind.Sparse)
        throw new InvalidDataException($"Expected a RAW or Sparse super image, found {kind}.");

    var work = Directory.CreateTempSubdirectory("romforge-read-super-");
    try
    {
        var raw = Path.Combine(work.FullName, "super.raw.img");
        SparseConverter.ExpandFile(source, raw, new DriveInfo(work.FullName).AvailableFreeSpace, token);
        await using var image = File.OpenRead(raw);
        return await operation(image, kind);
    }
    finally
    {
        work.Delete(recursive: true);
    }
}

static async Task<int> ExtractPartitions(Stream image, uint slot, string outputDirectory, string[] names,
    CancellationToken token)
{
    var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory));
    if (Path.Exists(destination))
        throw new IOException($"Output path already exists: {destination}");
    var parent = Directory.GetParent(destination)?.FullName;
    if (parent is null || !Directory.Exists(parent))
        throw new DirectoryNotFoundException("The parent of the output directory must already exist.");

    var metadata = SuperMetadataReader.Read(image, slot);
    var available = metadata.Partitions.ToDictionary(partition => partition.Name, StringComparer.Ordinal);
    var selected = new List<SuperPartition>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in names)
    {
        if (!available.TryGetValue(name, out var partition))
            throw new InvalidDataException($"Partition not found in slot {slot}: {name}");
        if (!seen.Add(name) || Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException($"Duplicate or reserved partition filename: {name}");
        selected.Add(partition);
    }

    var staging = Path.Combine(parent, $".romforge-extract-{Guid.NewGuid():N}");
    Directory.CreateDirectory(staging);
    try
    {
        foreach (var partition in selected)
        {
            token.ThrowIfCancellationRequested();
            await using var output = new FileStream(Path.Combine(staging, partition.Name + ".img"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            await SuperPartitionExtractor.CopyAsync(image, partition, output, token);
        }

        token.ThrowIfCancellationRequested();
        Directory.Move(staging, destination);
    }
    finally
    {
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
    }

    Console.WriteLine($"Extracted {selected.Count} partition(s) to {destination}");
    return selected.Count;
}

static Task<Image> ReadImage(string path, uint slot, CancellationToken token) =>
    WithRawImage(path, async (stream, kind) =>
    {
        var metadata = SuperMetadataReader.Read(stream, slot);
        if (metadata.Partitions.Count == 0)
            throw new InvalidDataException($"{path}: no dynamic partitions found.");

        var partitions = new SortedDictionary<string, Partition>(StringComparer.Ordinal);
        foreach (var partition in metadata.Partitions)
        {
            using var hash = SHA256.Create();
            await using var output = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write, leaveOpen: true);
            await SuperPartitionExtractor.CopyAsync(stream, partition, output, token);
            await output.FlushFinalBlockAsync(token);
            partitions.Add(partition.Name, new Partition(partition.SizeBytes, Convert.ToHexStringLower(hash.Hash!)));
        }

        return new Image(path, kind == ImageKind.Super ? "raw" : "sparse", metadata, partitions);
    }, token);

static string ComparableMetadata(SuperMetadata metadata) => JsonSerializer.Serialize(metadata with
{
    BackupUsed = false,
    Geometry = metadata.Geometry with { BackupUsed = false }
});

record Partition(ulong Bytes, string Sha256);
record Image(string Path, string Format, SuperMetadata Metadata, SortedDictionary<string, Partition> Partitions);
