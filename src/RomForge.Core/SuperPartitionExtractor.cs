using System.Buffers;
namespace RomForge.Core;

public static class SuperPartitionExtractor
{
    private const int SectorSize = 512;
    private const int BufferSize = BinaryImageIO.TransferBufferSize;

    public static async Task CopyAsync(Stream image, SuperPartition partition, Stream output,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(output);
        if (!image.CanRead || !image.CanSeek || !output.CanWrite || ReferenceEquals(image, output))
            throw new ArgumentException("Expected a seekable input and a separate writable output.");

        token.ThrowIfCancellationRequested();
        var imageLength = (ulong)image.Length;
        var remaining = partition.SizeBytes;
        foreach (var extent in partition.Extents)
        {
            token.ThrowIfCancellationRequested();
            if (extent.Sectors > remaining / SectorSize)
                throw new InvalidDataException($"{partition.Name}: extent length exceeds the partition size.");
            var bytes = extent.Sectors * SectorSize;
            remaining -= bytes;

            if (extent.Type == 1 && extent.TargetSector == 0 && extent.DeviceIndex == 0)
                continue;
            if (extent.Type != 0)
                throw new InvalidDataException($"{partition.Name}: invalid extent type or target.");
            if (extent.DeviceIndex != 0)
                throw new NotSupportedException($"{partition.Name}: data is on another super block device.");
            if (extent.TargetSector > imageLength / SectorSize || bytes > imageLength - extent.TargetSector * SectorSize)
                throw new InvalidDataException($"{partition.Name}: extent lies outside the source image.");
        }

        if (remaining != 0)
            throw new InvalidDataException($"{partition.Name}: extent lengths do not match the partition size.");
        if (partition.SizeBytes == 0)
            return;

        int capacity=(int)Math.Min((ulong)BufferSize,partition.SizeBytes);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
        for(int i=0;i<partition.Extents.Count;)
        {
            token.ThrowIfCancellationRequested();
            var extent=partition.Extents[i++];
            ulong sectors=extent.Sectors;
            while(i<partition.Extents.Count)
            {
                token.ThrowIfCancellationRequested();
                var next=partition.Extents[i];
                if(next.Type!=extent.Type||
                    (extent.Type==0&&next.TargetSector!=extent.TargetSector+sectors))break;
                sectors+=next.Sectors;i++;
            }
            ulong bytes=sectors*SectorSize;
            if(extent.Type==0)
            {
                image.Position=(long)(extent.TargetSector*SectorSize);
                await BinaryImageIO.CopyExactlyAsync(image,output,bytes,buffer.AsMemory(0,capacity),token);
            }
            else await BinaryImageIO.WriteZerosAsync(output,bytes,buffer.AsMemory(0,capacity),token);
        }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
