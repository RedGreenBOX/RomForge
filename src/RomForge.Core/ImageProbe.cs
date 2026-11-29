using System.Buffers.Binary;
namespace RomForge.Core;
public enum ImageKind { Unknown, Payload, Sparse, Ext4, Erofs, Boot, VendorBoot, Super, Zip, Gzip }
public static class ImageProbe
{
    public static ImageKind Identify(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("CrAU"u8)) return ImageKind.Payload;
        if (bytes.StartsWith("ANDROID!"u8)) return ImageKind.Boot;
        if (bytes.StartsWith("VNDRBOOT"u8)) return ImageKind.VendorBoot;
        if (Magic32(bytes, 0, 0xed26ff3a)) return ImageKind.Sparse;
        if (Magic32(bytes, 4096, 0x616c4467) || Magic32(bytes, 8192, 0x616c4467)) return ImageKind.Super;
        if (Magic32(bytes, 1024, 0xe0f5e1e2)) return ImageKind.Erofs;
        if (bytes.Length >= 1082 && BinaryPrimitives.ReadUInt16LittleEndian(bytes[1080..]) == 0xef53) return ImageKind.Ext4;
        if (Magic32(bytes, 0, 0x04034b50) || Magic32(bytes, 0, 0x06054b50)) return ImageKind.Zip;
        if (bytes.Length >= 2 && bytes[0] == 0x1f && bytes[1] == 0x8b) return ImageKind.Gzip;
        return ImageKind.Unknown;
    }
    public static async Task<ImageKind> IdentifyFileAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var header = new byte[12288];
        int length = 0;
        while (length < header.Length)
        {
            int read = await stream.ReadAsync(header.AsMemory(length), cancellationToken);
            if (read == 0) break;
            length += read;
        }
        return Identify(header.AsSpan(0, length));
    }
    private static bool Magic32(ReadOnlySpan<byte> bytes, int offset, uint expected) =>
        bytes.Length >= offset + 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]) == expected;
}
