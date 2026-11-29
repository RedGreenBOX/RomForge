namespace RomForge.Core;

public sealed record MetadataCoverageRow(string Path,bool ContentKnown,bool OwnershipKnown,bool ModeKnown,
    bool XattrsKnown,bool LinkTopologyKnown,string Status);
public sealed record MetadataCoverageReport(int Total,int Complete,int Incomplete,bool TraversalComplete,
    bool RebuildAllowed,IReadOnlyList<MetadataCoverageRow> Rows);
/// <summary>Conservative assessment of existing virtual inventory; no implicit defaults.</summary>
public static class MetadataCoverage
{
    public static MetadataCoverageReport Assess(ImageTreeInventory tree)
    {
        var rows=new List<MetadataCoverageRow>();
        foreach(var entry in tree.Entries)
        {
            bool content=entry.Node.Type==0x4000?entry.ContentStatus=="directory":entry.Sha256!=null;
            // The current inventory does not carry xattr sets or full hardlink topology.
            // Never convert missing evidence to an empty attribute set or claim roundtrip readiness.
            rows.Add(new(entry.Path,content,true,true,false,false,"incomplete"));
        }
        return new(rows.Count,0,rows.Count,tree.TraversalComplete,false,rows.AsReadOnly());
    }
}
