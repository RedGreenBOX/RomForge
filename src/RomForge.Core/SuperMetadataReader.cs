using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RomForge.Core;

public sealed record SuperDevice(string Name, ulong SizeBytes, ulong FirstLogicalSector,
    uint AlignmentBytes, uint AlignmentOffsetBytes, uint Flags);
public sealed record SuperGroup(string Name, ulong MaximumBytes, ulong UsedBytes, uint Flags)
{
    public ulong? FreeBytes => MaximumBytes == 0 ? null : MaximumBytes - Math.Min(UsedBytes, MaximumBytes);
    public bool OverLimit => MaximumBytes != 0 && UsedBytes > MaximumBytes;
}
public sealed record SuperExtent(ulong Sectors, uint Type, ulong TargetSector, uint DeviceIndex);
public sealed record SuperPartition(string Name, string Group, uint Attributes, ulong SizeBytes,
    IReadOnlyList<SuperExtent> Extents);
public sealed record SuperMetadata(uint Slot, bool BackupUsed, ushort MajorVersion, ushort MinorVersion,
    uint HeaderFlags, SuperGeometry Geometry, IReadOnlyList<SuperDevice> Devices,
    IReadOnlyList<SuperGroup> Groups, IReadOnlyList<SuperPartition> Partitions);

public static class SuperMetadataReader
{
    private const int MetadataStart = 12288;
    private const int SectorSize = 512;
    private const int MaxTableBytes = 16 * 1024 * 1024;

    public static SuperMetadata Read(Stream input, uint slot = 0)
    {
        var geometry = SuperGeometryReader.Read(input);
        if (slot >= geometry.MetadataSlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), $"Expected a slot from 0 to {geometry.MetadataSlotCount - 1}.");

        var primary = MetadataStart + (long)geometry.MetadataMaxSize * slot;
        try
        {
            return ReadCopy(input, geometry, primary, slot, false);
        }
        catch (InvalidDataException primaryError)
        {
            var backup = primary + (long)geometry.MetadataMaxSize * geometry.MetadataSlotCount;
            try
            {
                return ReadCopy(input, geometry, backup, slot, true);
            }
            catch (InvalidDataException backupError)
            {
                throw new InvalidDataException(
                    $"Slot {slot}: invalid primary ({primaryError.Message}) and backup ({backupError.Message}) metadata.");
            }
        }
    }

    private static SuperMetadata ReadCopy(Stream input, SuperGeometry geometry, long offset, uint slot, bool backup)
    {
        Span<byte> header = stackalloc byte[256];
        input.Position = offset;
        input.ReadExactly(header[..128]);
        var major = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        var minor = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        if (U32(header, 0) != 0x414c5030 || major != 10 || minor > 2)
            throw new InvalidDataException("Unsupported metadata header.");

        var headerSize = minor == 2 ? 256 : 128;
        var tableSize = U32(header, 44);
        if (U32(header, 8) != headerSize || tableSize > MaxTableBytes ||
            (ulong)headerSize + tableSize > geometry.MetadataMaxSize)
            throw new InvalidDataException("Invalid metadata size.");
        if (minor == 2)
            input.ReadExactly(header[128..]);

        var expectedHeaderHash = header.Slice(12, 32).ToArray();
        header.Slice(12, 32).Clear();
        if (!SHA256.HashData(header[..headerSize]).AsSpan().SequenceEqual(expectedHeaderHash))
            throw new InvalidDataException("Header checksum mismatch.");

        var data = new byte[(int)tableSize];
        input.ReadExactly(data);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(header.Slice(48, 32)))
            throw new InvalidDataException("Table checksum mismatch.");

        var partitionTable = ReadTable(header[80..], 52, data.Length);
        var extentTable = ReadTable(header[92..], 24, data.Length);
        var groupTable = ReadTable(header[104..], 48, data.Length);
        var deviceTable = ReadTable(header[116..], 64, data.Length);
        var covered = 0;
        foreach (var table in new[] { partitionTable, extentTable, groupTable, deviceTable }
            .Where(table => table.Count > 0).OrderBy(table => table.Offset))
        {
            if (table.Offset != covered)
                throw new InvalidDataException("Gap or overlap between metadata tables.");
            covered += table.Count * table.EntrySize;
        }
        if (covered != data.Length || deviceTable.Count == 0 || groupTable.Count == 0)
            throw new InvalidDataException("Incomplete metadata tables.");

        var devices = new List<SuperDevice>(deviceTable.Count);
        var deviceNames=new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < deviceTable.Count; index++)
        {
            var row = deviceTable.Row(data, index);
            var device = new SuperDevice(ReadName(row[24..]), U64(row, 16), U64(row, 0),
                U32(row, 8), U32(row, 12), U32(row, 60));
            if (!deviceNames.Add(device.Name)||device.SizeBytes % SectorSize != 0 || device.FirstLogicalSector > device.SizeBytes / SectorSize ||
                (index == 0 && device.FirstLogicalSector < (ulong)geometry.MetadataRegionEnd / SectorSize))
                throw new InvalidDataException("Invalid block device geometry.");
            devices.Add(device);
        }

        var groups = new List<SuperGroup>(groupTable.Count);
        var groupNames=new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < groupTable.Count; index++)
        {
            var row = groupTable.Row(data, index);
            string name=ReadName(row);
            if(!groupNames.Add(name))throw new InvalidDataException("Duplicate super group name.");
            groups.Add(new SuperGroup(name, U64(row, 40), 0, U32(row, 36)));
        }

        var partitions = new List<SuperPartition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var usedExtents = new bool[extentTable.Count];
        var physical=new List<(uint Device,ulong Start,ulong End)>();
        for (var index = 0; index < partitionTable.Count; index++)
        {
            var row = partitionTable.Row(data, index);
            var name = ReadName(row);
            var first = U32(row, 40);
            var count = U32(row, 44);
            var groupIndex = U32(row, 48);
            if (!names.Add(name) || groupIndex >= groups.Count || (ulong)first + count > (ulong)extentTable.Count)
                throw new InvalidDataException($"{name}: invalid partition reference.");

            var extents = new List<SuperExtent>();
            ulong bytes = 0;
            for (var number = first; number < (ulong)first + count; number++)
            {
                var position = (int)number;
                if (usedExtents[position])
                    throw new InvalidDataException($"{name}: reused extent table entry.");
                usedExtents[position] = true;
                var entry = extentTable.Row(data, position);
                var extent = new SuperExtent(U64(entry, 0), U32(entry, 8), U64(entry, 12), U32(entry, 20));
                ValidateExtent(extent, devices);
                if(extent.Type==0&&extent.Sectors!=0)physical.Add((extent.DeviceIndex,extent.TargetSector,extent.TargetSector+extent.Sectors));
                bytes = AddBytes(bytes, extent.Sectors * SectorSize);
                extents.Add(extent);
            }

            var group = groups[(int)groupIndex];
            groups[(int)groupIndex] = group with { UsedBytes = AddBytes(group.UsedBytes, bytes) };
            partitions.Add(new SuperPartition(name, group.Name, U32(row, 36), bytes, extents));
        }

        physical.Sort(static (a,b)=>a.Device==b.Device?a.Start.CompareTo(b.Start):a.Device.CompareTo(b.Device));
        for(int i=1;i<physical.Count;i++)
            if(physical[i].Device==physical[i-1].Device&&physical[i].Start<physical[i-1].End)
                throw new InvalidDataException("Overlapping physical super extents.");
        return new SuperMetadata(slot, backup, major, minor, minor == 2 ? U32(header, 128) : 0,
            geometry, devices, groups, partitions);
    }

    private static void ValidateExtent(SuperExtent extent, List<SuperDevice> devices)
    {
        if (extent.Sectors > ulong.MaxValue / SectorSize)
            throw new InvalidDataException("Extent size overflow.");
        if (extent.Type == 1 && extent.DeviceIndex == 0 && extent.TargetSector == 0)
            return;
        if (extent.Type != 0 || extent.DeviceIndex >= devices.Count)
            throw new InvalidDataException("Invalid extent target.");
        var device = devices[(int)extent.DeviceIndex];
        var end = device.SizeBytes / SectorSize;
        if (extent.TargetSector < device.FirstLogicalSector || extent.TargetSector > end ||
            extent.Sectors > end - extent.TargetSector)
            throw new InvalidDataException("Extent lies outside its block device.");
    }

    private static string ReadName(ReadOnlySpan<byte> row)
    {
        var name = row[..36];
        var terminator = name.IndexOf((byte)0);
        if (terminator >= 0)
            name = name[..terminator];
        if (name.IsEmpty || !IsValidName(name))
            throw new InvalidDataException("Invalid metadata name.");
        return Encoding.ASCII.GetString(name);
    }

    private static bool IsValidName(ReadOnlySpan<byte> name)
    {
        foreach (var character in name)
            if (!(character is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'0' and <= (byte)'9' or (byte)'_'))
                return false;
        return true;
    }

    private static ulong AddBytes(ulong left, ulong right) => left > ulong.MaxValue - right
        ? throw new InvalidDataException("Partition or group size overflow.")
        : left + right;

    private static Table ReadTable(ReadOnlySpan<byte> descriptor, int entrySize, int dataSize)
    {
        var offset = U32(descriptor, 0);
        var count = U32(descriptor, 4);
        if (U32(descriptor, 8) != entrySize || offset + (ulong)count * (uint)entrySize > (ulong)dataSize)
            throw new InvalidDataException("Invalid metadata table bounds.");
        return new Table((int)offset, (int)count, entrySize);
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);

    private readonly record struct Table(int Offset, int Count, int EntrySize)
    {
        public ReadOnlySpan<byte> Row(byte[] data, int index) =>
            data.AsSpan(Offset + index * EntrySize, EntrySize);
    }
}
