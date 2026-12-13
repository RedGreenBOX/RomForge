using System.Buffers.Binary;
using RomForge.Core;
if(args.Length==1&&args[0]=="--tool-test-wait")
{
    await Task.Delay(TimeSpan.FromSeconds(30));return 0;
}
static void Check(byte[] data, ImageKind expected)
{
    var result = ImageProbe.Identify(data);
    if (result != expected) throw new Exception($"Expected {expected}, got {result}");
}
static byte[] Magic(int offset, uint magic)
{
    var data = new byte[offset + 4];
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), magic);
    return data;
}
async Task ProbeAndToolChecks()
{
Check("CrAU"u8.ToArray(), ImageKind.Payload);
Check("ANDROID!"u8.ToArray(), ImageKind.Boot);
Check("VNDRBOOT"u8.ToArray(), ImageKind.VendorBoot);
Check(Magic(0, 0xed26ff3a), ImageKind.Sparse);
Check(Magic(4096, 0x616c4467), ImageKind.Super);
Check(Magic(8192, 0x616c4467), ImageKind.Super);
Check(Magic(1024, 0xe0f5e1e2), ImageKind.Erofs);
Check(Magic(1080, 0xef53), ImageKind.Ext4);
Check(Magic(0, 0x04034b50), ImageKind.Zip);
Check(Magic(0, 0x06054b50), ImageKind.Zip);
Check([0x1f,0x8b], ImageKind.Gzip);
Check([], ImageKind.Unknown);
Check([0x3a,0xff,0x26], ImageKind.Unknown);
var path = Path.GetTempFileName();
try
{
    await File.WriteAllBytesAsync(path, "CrAU"u8.ToArray());
    if (await ImageProbe.IdentifyFileAsync(path) != ImageKind.Payload) throw new Exception("Short file probe failed.");
    await File.WriteAllBytesAsync(path, []);
    if (await ImageProbe.IdentifyFileAsync(path) != ImageKind.Unknown) throw new Exception("Empty file probe failed.");
    try
    {
        await ToolRunner.RunAsync(new ToolSpec("relative.exe", new string('0',64)), [], Path.GetTempPath());
        throw new Exception("Relative executable unexpectedly accepted.");
    }
    catch (ArgumentException) { }
    try
    {
        await ToolRunner.RunAsync(new ToolSpec(path, "invalid"), [], Path.GetTempPath());
        throw new Exception("Invalid digest unexpectedly accepted.");
    }
    catch (ArgumentException) { }
    try
    {
        string executable=OperatingSystem.IsWindows()?path+".exe":path;
        await ToolRunner.RunAsync(new ToolSpec(executable,new string('0',64)),[],Path.GetTempPath(),new CancellationToken(true));
        throw new Exception("Canceled tool launch unexpectedly proceeded.");
    }
    catch(OperationCanceledException) { }
    try
    {
        ToolRegistry.Validate(new(1,[null!]));
        throw new Exception("Null tool registry row accepted.");
    }
    catch(InvalidDataException) { }
}
finally { File.Delete(path); }
}
static Func<Task> Sync(Action action)=>()=>{action();return Task.CompletedTask;};
(string Name,Func<Task> Run)[] groups=
[
    ("xiaomi-firmware",Sync(XiaomiFirmwareChecks.Run)),("xiaomi-firmware-transfer",XiaomiFirmwareTransferChecks.Run),("xiaomi-firmware-network",XiaomiFirmwareNetworkChecks.Run),("xiaomi-firmware-evidence",Sync(XiaomiFirmwareEvidenceChecks.Run)),("probe-tools",ProbeAndToolChecks),("formats",Sync(FormatChecks.Run)),
    ("sparse",Sync(SparseWriterChecks.Run)),("super-metadata",SuperMetadataChecks.Run),
    ("payload",Sync(PayloadExtractionChecks.Run)),("archive",RomArchiveChecks.Run),
    ("filesystem",Sync(FileSystemChecks.Run)),("boot-ext",Sync(BootExtChecks.Run)),
    ("fstab",Sync(FstabChecks.Run)),("compatibility",Sync(CompatibilityChecks.Run)),
    ("port",PortChecks.Run),("universal-project",UniversalProjectChecks.Run),("virtual-image",Sync(VirtualImageChecks.Run)),
    ("patch-codec",Sync(PatchCodecChecks.Run)),("erofs",Sync(ErofsAdvancedChecks.Run)),
    ("avb-budget",Sync(AvbBudgetChecks.Run)),("fixed-super",FixedSuperChecks.Run),
    ("native-writers",Sync(NativeWriterChecks.Run)),("super-desktop",SuperDesktopChecks.Run),("recipe-editor",Sync(RecipeEditorChecks.Run)),("operation-adapters",OperationAdapterChecks.Run),("sparse-virtual",SparseVirtualChecks.Run),("report-output",ReportOutputChecks.Run),("binary-transfer",BinaryTransferChecks.Run),("malformed-input",Sync(MalformedInputChecks.Run)),("filesystem-mutations",Sync(FileSystemMutationChecks.Run)),("container-mutations",Sync(ContainerMutationChecks.Run)),("tool-limits",ToolLimitChecks.Run),("real-image-harness",RealImageChecks.Smoke),("ui-operation",UiOperationChecks.Run)
];
if(args.Length==6&&args[0]=="--xiaomi-fw-live")
{
    int android=int.Parse(args[3],System.Globalization.CultureInfo.InvariantCulture);
    using var cancellation=new CancellationTokenSource(TimeSpan.FromMinutes(25));
    var req=new XiaomiFirmwareRequirement(args[1],args[2],android,args[4]);
    string cache=Path.GetFullPath(args[5]);
    try
    {
        var download=await XiaomiFirmwareDownloader.DownloadAsync(req.Codename,req.Region,req.AndroidMajor,req.ExactVersion,cache,null,cancellation.Token);
        var verified=await XiaomiFirmwareDownloader.DownloadAsync(req.Codename,req.Region,req.AndroidMajor,req.ExactVersion,cache,null,cancellation.Token);
        if(!verified.CacheHit||verified.Sha256!=download.Sha256||verified.FlashApproved)
            throw new InvalidDataException("Live cache verification failed.");
        var staged=await XiaomiFirmwareArchive.StageAsync(new(req,verified),Path.Combine(cache,"review-"+Guid.NewGuid().ToString("N")),4L*1024*1024*1024,cancellation.Token);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            status="ARCHIVE_DOWNLOADED_AND_VERIFIED",download,staged,
            archiveDownloaded=true,md5Verified=true,sha256Verified=download.TrustedSha256Matched,
            extractionCompleted=true,flashApproved=false
        },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        return 0;
    }
    catch(FirmwareLandingPageException error)
    {
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            status="MANUAL_ARCHIVE_REQUIRED",release=error.DetailsUrl?.AbsoluteUri,
            archiveDownloaded=false,md5Verified=false,sha256Verified=false,
            extractionCompleted=false,flashApproved=false,
            instruction="Download the exact release in a browser, then import the ZIP through the Local ZIP FW field. RomForge will verify the catalog MD5 and any independently supplied SHA-256."
        },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
        return 0;
    }
}
if(args.Length==2&&args[0]=="--reference-fixtures")
{
    await ReferenceImageChecks.Generate(args[1]);return 0;
}
if(args.Length==3&&args[0]=="--reference-read")
{
    await ReferenceImageChecks.Read(args[1],args[2]);return 0;
}
if(args.Length==3&&args[0]=="--real-image")
{
    using var cancellation=new CancellationTokenSource();
    ConsoleCancelEventHandler handler=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
    Console.CancelKeyPress+=handler;
    try{await RealImageChecks.RunFile(args[1],args[2],cancellation.Token);return 0;}
    finally{Console.CancelKeyPress-=handler;}
}
if(args.Length==3&&args[0]=="--real-project")
{
    using var cancellation=new CancellationTokenSource();
    ConsoleCancelEventHandler handler=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
    Console.CancelKeyPress+=handler;
    try{return await RealProjectChecks.RunFile(args[1],args[2],cancellation.Token);}
    finally{Console.CancelKeyPress-=handler;}
}
if(args.Length==2&&args[0]=="--benchmark")
{
    await PerformanceChecks.Run(args[1]);
    return 0;
}
if(args.Length==1&&args[0]=="--list")
{
    foreach(var group in groups)Console.WriteLine(group.Name);
    return 0;
}
if(args.Length!=0&&args.Any(a=>!groups.Any(g=>g.Name==a)))
{
    Console.Error.WriteLine("Unknown smoke group. Use --list.");return 2;
}
var selected=groups.Where(g=>args.Length==0||args.Contains(g.Name,StringComparer.Ordinal)).ToArray();
int failed=0;
foreach(var group in selected)
{
    Console.WriteLine($"[RUN] {group.Name}");
    try{await group.Run();Console.WriteLine($"[PASS] {group.Name}");}
    catch(Exception error){failed++;Console.Error.WriteLine($"[FAIL] {group.Name}: {error}");}
}
Console.WriteLine($"Smoke groups: {selected.Length-failed}/{selected.Length} passed, {failed} failed.");
return failed==0?0:1;

