using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;

internal static class SuperMetadataChecks
{
    public static async Task Run()
    {
        var image = CreateImage();
        using var stream = new MemoryStream(image);
        var metadata = SuperMetadataReader.Read(stream, 1);
        var group = metadata.Groups.Single();
        var partition = metadata.Partitions.Single();
        if (metadata.BackupUsed || metadata.Slot != 1 || metadata.HeaderFlags != 1 ||
            group is not { Name: "test", UsedBytes: 4096, FreeBytes: 4096, OverLimit: false } ||
            partition is not { Name: "system_a", Group: "test", SizeBytes: 4096 } ||
            partition.Extents.Single().TargetSector != 40)
            throw new Exception("Super metadata fields do not match the fixture.");

        image[40 * 512] = 0x5a;
        image[41 * 512 + 511] = 0xa5;
        var mixed = partition with
        {
            SizeBytes = 1536,
            Extents = [new(1, 0, 40, 0), new(1, 1, 0, 0), new(1, 0, 41, 0)]
        };
        using var output = new MemoryStream();
        await SuperPartitionExtractor.CopyAsync(stream, mixed, output);
        var expected = new byte[1536];
        expected[0] = 0x5a;
        expected[^1] = 0xa5;
        if (!output.ToArray().AsSpan().SequenceEqual(expected))
            throw new Exception("Linear and zero extents were copied incorrectly.");

        var combined=partition with{SizeBytes=2560,Extents=[new(1,0,40,0),new(1,0,41,0),new(1,1,0,0),new(1,1,0,0),new(1,0,40,0)]};
        using(var shortInput=new ShortReadStream(image))
        using(var merged=new MemoryStream())
        {
            await SuperPartitionExtractor.CopyAsync(shortInput,combined,merged);
            var expectedMerged=new byte[2560];
            image.AsSpan(40*512,1024).CopyTo(expectedMerged);
            image.AsSpan(40*512,512).CopyTo(expectedMerged.AsSpan(2048));
            if(!merged.ToArray().SequenceEqual(expectedMerged))throw new Exception("Merged Super extents changed bytes.");
        }

        await RejectCopy(stream, mixed with { SizeBytes = 512, Extents = [new(1, 0, 64, 0)] });
        await RejectCopy(stream, mixed with { SizeBytes = 1024, Extents = [new(1, 0, 40, 0), new(1, 0, 41, 1)] });

        image[13312 + 256] ^= 1;
        if (!SuperMetadataReader.Read(stream, 1).BackupUsed)
            throw new Exception("A corrupt primary copy did not fall back to the backup.");

        image[15360 + 256] ^= 1;
        try { SuperMetadataReader.Read(stream, 1); }
        catch (InvalidDataException)
        {
            Console.WriteLine("Super metadata checks passed");
            return;
        }
        throw new Exception("Two corrupt metadata copies were accepted.");
    }

    private static async Task RejectCopy(Stream source, SuperPartition partition)
    {
        using var output = new MemoryStream();
        try { await SuperPartitionExtractor.CopyAsync(source, partition, output); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            if (output.Length == 0)
                return;
            throw new Exception("Invalid extents produced partial output.", error);
        }
        throw new Exception("Invalid extents were accepted.");
    }

    internal static byte[] CreateImage()
    {
        var image = new byte[32768];
        var geometry = image.AsSpan(4096, 52);
        Put32(geometry, 0, 0x616c4467);
        Put32(geometry, 4, 52);
        Put32(geometry, 40, 1024);
        Put32(geometry, 44, 2);
        Put32(geometry, 48, 4096);
        SHA256.HashData(geometry).CopyTo(geometry[8..]);
        geometry.CopyTo(image.AsSpan(8192));

        var header = image.AsSpan(13312, 256);
        var tables = image.AsSpan(13312 + 256, 188);
        Put32(header, 0, 0x414c5030);
        Put32(header, 4, 0x0002000a);
        Put32(header, 8, 256);
        Put32(header, 44, (uint)tables.Length);
        Put32(header, 128, 1);
        var start = 0u;
        uint[] entrySizes = [52, 24, 48, 64];
        for (var i = 0; i < entrySizes.Length; i++)
        {
            var descriptor = 80 + i * 12;
            Put32(header, descriptor, start);
            Put32(header, descriptor + 4, 1);
            Put32(header, descriptor + 8, entrySizes[i]);
            start += entrySizes[i];
        }

        "system_a"u8.CopyTo(tables);
        Put32(tables, 36, 1);
        Put32(tables, 44, 1);
        Put64(tables, 52, 8);
        Put64(tables, 64, 40);
        "test"u8.CopyTo(tables[76..]);
        Put64(tables, 116, 8192);
        Put64(tables, 124, 40);
        Put64(tables, 140, (ulong)image.Length);
        "super"u8.CopyTo(tables[148..]);

        SHA256.HashData(tables).CopyTo(header[48..]);
        SHA256.HashData(header).CopyTo(header[12..]);
        image.AsSpan(13312, 444).CopyTo(image.AsSpan(15360));
        return image;
    }

    private static void Put32(Span<byte> bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..], value);
    private static void Put64(Span<byte> bytes, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[offset..], value);
}
