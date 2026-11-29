namespace RomForge.Core;

public sealed record SuperAllocation(SuperMetadata Metadata,ulong UnallocatedBytes,ulong ReserveBytes);

/// <summary>Deterministic contiguous allocation for a single physical super device.</summary>
public static class SuperExtentAllocator
{
    public static SuperAllocation Allocate(SuperMetadata template,IReadOnlyDictionary<string,ulong> requested,ulong reserveBytes)
    {
        if(template.Devices.Count!=1||template.Devices[0].Flags!=0||template.Groups.Any(g=>g.Flags!=0))
            throw new NotSupportedException("Single unflagged device and groups required.");
        var d=template.Devices[0];
        ulong block=template.Geometry.LogicalBlockSize;
        if(block<512||(block&(block-1))!=0||d.AlignmentOffsetBytes!=0||
            d.SizeBytes%512!=0||d.FirstLogicalSector>d.SizeBytes/512||
            template.Geometry.MetadataRegionEnd<0||d.FirstLogicalSector*512<(ulong)template.Geometry.MetadataRegionEnd)
            throw new NotSupportedException("Unsupported allocation geometry.");
        ulong alignment=d.AlignmentBytes==0?block:d.AlignmentBytes;
        if((alignment&(alignment-1))!=0||alignment%512!=0)
            throw new NotSupportedException("Non-power-of-two device alignment.");
        alignment=Math.Max(alignment,block);
        ulong Align(ulong n,ulong a)=>checked(n+(a-n%a)%a);
        ulong reserve=Align(reserveBytes,block);
        if(reserve>d.SizeBytes)throw new InvalidDataException("Reserve exceeds device size.");
        ulong end=d.SizeBytes-reserve;
        ulong cursor=checked(d.FirstLogicalSector*512);
        var names=template.Partitions.Select(p=>p.Name).ToHashSet(StringComparer.Ordinal);
        if(names.Count!=template.Partitions.Count||requested.Keys.Any(k=>!names.Contains(k)))
            throw new InvalidDataException("Unknown or duplicate partition.");
        var sums=template.Groups.ToDictionary(g=>g.Name,_=>0ul,StringComparer.Ordinal);
        var parts=new List<SuperPartition>();
        foreach(var p in template.Partitions)
        {
            ulong size=requested.TryGetValue(p.Name,out var n)?n:p.SizeBytes;
            if(size%block!=0)throw new InvalidDataException("Partition size must be logical-block aligned: "+p.Name);
            if(!sums.ContainsKey(p.Group))throw new InvalidDataException("Unknown partition group.");
            sums[p.Group]=checked(sums[p.Group]+size);
            if(size==0){parts.Add(p with{SizeBytes=0,Extents=Array.Empty<SuperExtent>()});continue;}
            cursor=Align(cursor,alignment);
            if(cursor>end||size>end-cursor)throw new InvalidDataException("Insufficient aligned physical capacity: "+p.Name);
            parts.Add(p with{SizeBytes=size,Extents=new[]{new SuperExtent(size/512,0,cursor/512,0)}});
            cursor+=size;
        }
        var groups=template.Groups.Select(g=>g with{UsedBytes=sums[g.Name]}).ToArray();
        if(groups.Any(g=>g.OverLimit))throw new InvalidDataException("Dynamic group maximum exceeded.");
        if(cursor>end)throw new InvalidDataException("Insufficient capacity for reserve.");
        var result=template with{BackupUsed=false,Partitions=parts.AsReadOnly(),Groups=Array.AsReadOnly(groups)};
        return new(result,end-cursor,reserve);
    }
}
