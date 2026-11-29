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
Console.WriteLine("13 signature checks passed");
