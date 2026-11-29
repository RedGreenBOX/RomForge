using System.Buffers.Binary;
using RomForge.Core;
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
FormatChecks.Run();
SparseWriterChecks.Run();
await SuperMetadataChecks.Run();
PayloadExtractionChecks.Run();
await RomArchiveChecks.Run();
FileSystemChecks.Run();
BootExtChecks.Run();
FstabChecks.Run();
CompatibilityChecks.Run();
await PortChecks.Run();
VirtualImageChecks.Run();
PatchCodecChecks.Run();
ErofsAdvancedChecks.Run();
AvbBudgetChecks.Run();
await FixedSuperChecks.Run();
Console.WriteLine("Smoke and format checks passed");

