namespace RomForge.Core;
public sealed record PartitionBudget(string Name,string Group,ulong CurrentBytes,ulong RequestedBytes,ulong AlignedBytes);
public sealed record GroupBudget(string Name,ulong MaximumBytes,ulong RequestedBytes,bool OverLimit);
public sealed record SuperBudgetReport(uint Slot,ulong PhysicalCapacity,ulong ReservedBytes,ulong RequestedBytes,bool AggregateFits,
    bool AllocationVerified,bool ExportAllowed,IReadOnlyList<PartitionBudget> Partitions,IReadOnlyList<GroupBudget> Groups,IReadOnlyList<string> Issues);
/// <summary>Conservative arithmetic preflight, not an allocator or lpmake replacement.</summary>
public static class SuperBudgetPlanner
{
    public static SuperBudgetReport Analyze(SuperMetadata metadata,IReadOnlyDictionary<string,ulong> requested,ulong reserveBytes)
    {
        if(metadata.Devices.Count!=1)throw new NotSupportedException("Single-device budget only.");
        var device=metadata.Devices[0];
        ulong block=metadata.Geometry.LogicalBlockSize;
        if(block==0||block%512!=0||device.SizeBytes%512!=0||device.FirstLogicalSector>device.SizeBytes/512||
            metadata.Geometry.MetadataRegionEnd<0||device.FirstLogicalSector*512<(ulong)metadata.Geometry.MetadataRegionEnd)
            throw new InvalidDataException("Invalid super geometry.");
        ulong capacity=device.SizeBytes-device.FirstLogicalSector*512;
        ulong Align(ulong size)
        {
            ulong rest=size%block;return rest==0?size:checked(size+(block-rest));
        }
        ulong reserve=Align(reserveBytes);
        var groups=metadata.Groups.ToDictionary(g=>g.Name,StringComparer.Ordinal);
        var sums=groups.Keys.ToDictionary(x=>x,_=>0ul,StringComparer.Ordinal);
        var parts=new List<PartitionBudget>();var names=new HashSet<string>(StringComparer.Ordinal);
        var physical=new List<(ulong Start,ulong End)>();
        var issues=new List<string>();
        ulong total=0;
        foreach(var p in metadata.Partitions)
        {
            if(!names.Add(p.Name)||!groups.ContainsKey(p.Group))throw new InvalidDataException("Invalid partition/group reference.");
            ulong current=0;
            foreach(var e in p.Extents)
            {
                current=checked(current+e.Sectors*512);
                if(e.Type==1&&e.DeviceIndex==0&&e.TargetSector==0)continue;
                if(e.Type!=0||e.DeviceIndex!=0||e.TargetSector<device.FirstLogicalSector||
                    e.TargetSector>device.SizeBytes/512||e.Sectors>device.SizeBytes/512-e.TargetSector)
                    throw new InvalidDataException("Invalid physical extent.");
                if(e.Sectors>0)physical.Add((e.TargetSector,e.TargetSector+e.Sectors));
            }
            if(current!=p.SizeBytes)throw new InvalidDataException("Partition size/extent mismatch.");
            ulong size=requested.TryGetValue(p.Name,out var replacement)?replacement:p.SizeBytes;
            ulong aligned=Align(size);
            sums[p.Group]=checked(sums[p.Group]+aligned);total=checked(total+aligned);
            parts.Add(new(p.Name,p.Group,p.SizeBytes,size,aligned));
        }
        if(requested.Keys.Any(x=>!names.Contains(x)))throw new InvalidDataException("Unknown partition in requested sizes.");
        ulong previous=0;
        foreach(var range in physical.OrderBy(x=>x.Start))
        {if(range.Start<previous)throw new InvalidDataException("Overlapping physical extents.");previous=range.End;}
        var rows=groups.Values.OrderBy(x=>x.Name,StringComparer.Ordinal)
            .Select(g=>new GroupBudget(g.Name,g.MaximumBytes,sums[g.Name],g.MaximumBytes!=0&&sums[g.Name]>g.MaximumBytes)).ToArray();
        foreach(var g in rows.Where(x=>x.OverLimit))issues.Add("Group limit exceeded: "+g.Name);
        bool fits=reserve<=capacity&&total<=capacity-reserve&&!rows.Any(x=>x.OverLimit);
        if(reserve>capacity||total>capacity-Math.Min(capacity,reserve))issues.Add("Aggregate device capacity exceeded.");
        issues.Add("Other slots, alignment gaps, snapshot/COW requirements and actual extent allocation are not verified.");
        issues.Add("AVB, metadata roundtrip and target-device validation remain mandatory.");
        return new(metadata.Slot,capacity,reserve,total,fits,false,false,parts.AsReadOnly(),rows,issues.AsReadOnly());
    }
}
