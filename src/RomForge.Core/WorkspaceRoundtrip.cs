namespace RomForge.Core;
public sealed record RoundtripDifference(string Path,string Field,string Status);
public sealed record WorkspaceRoundtripReport(int PathsCompared,int DifferenceCount,int UnknownCount,
    bool ObservedMatch,bool RoundtripVerified,IReadOnlyList<RoundtripDifference> Differences);

/// <summary>Compare observed ledger data, without inferring missing information.</summary>
public static class WorkspaceRoundtrip
{
    public static WorkspaceRoundtripReport Compare(WorkspaceManifest before,WorkspaceManifest after,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var b=before.Entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        var a=after.Entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        var paths=b.Keys.Concat(a.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var changes=new List<RoundtripDifference>();int unknown=0,different=0;
        void Add(string path,string field,bool known)
        {
            changes.Add(new(path,field,known?"different":"unknown"));
            if(known)different++;else unknown++;
        }
        if(!before.TraversalComplete||!after.TraversalComplete)Add("/","traversal",false);
        // Link equivalence uses observed aliases, not numeric inode equality.
        var bLinks=LinkRepresentatives(before,token);var aLinks=LinkRepresentatives(after,token);
        foreach(string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if(!b.TryGetValue(path,out var x)||!a.TryGetValue(path,out var y))
            {Add(path,"presence",before.TraversalComplete&&after.TraversalComplete);continue;}
            if(x.Node.Mode!=y.Node.Mode)Add(path,"mode",true);
            if(x.Node.Uid!=y.Node.Uid)Add(path,"uid",true);
            if(x.Node.Gid!=y.Node.Gid)Add(path,"gid",true);
            if(x.Node.Type!=y.Node.Type)continue;
            if(x.Node.Type is 0x8000 or 0xa000)
            {
                if(x.Node.Size!=y.Node.Size)Add(path,"size",true);
                if(x.Sha256==null||y.Sha256==null)Add(path,"content",false);
                else if(!x.Sha256.Equals(y.Sha256,StringComparison.OrdinalIgnoreCase))Add(path,"content",true);
                if(bLinks[path]!=aLinks[path])Add(path,"observed-link-aliases",true);
            }
            else if(x.Node.Type!=0x4000)Add(path,"special-node",false);
            if(x.XattrStatus!="read"||y.XattrStatus!="read"||x.Xattrs==null||y.Xattrs==null)
                Add(path,"xattrs",false);
            else if(before.Format!=after.Format&&x.Xattrs.Concat(y.Xattrs).Any(v=>v.NamespaceIndex is not (1 or 2 or 3 or 4 or 6)))
                Add(path,"cross-format-xattr-namespace",false);
            else if(!Normalize(x.Xattrs).SequenceEqual(Normalize(y.Xattrs)))Add(path,"xattrs",true);
        }
        // Ledger v1 lacks full link counts, inode timestamps, device IDs and checksum evidence.
        // Even identical observations cannot certify an exact filesystem roundtrip.
        return new(paths.Length,different,unknown,different==0&&unknown==0,false,changes.AsReadOnly());
    }
    private static string[] Normalize(IReadOnlyList<WorkspaceXattr> entries)=>entries.Select(x=>
        x.NamespaceIndex+":"+Convert.ToHexStringLower(Convert.FromHexString(x.NameHex))+":"+Convert.ToBase64String(Convert.FromBase64String(x.ValueBase64)))
        .Order(StringComparer.Ordinal).ToArray();
    private static Dictionary<string,string> LinkRepresentatives(WorkspaceManifest manifest,CancellationToken token)
    {
        var firstById=new Dictionary<ulong,string>();
        foreach(var e in manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            if(e.Node.Type is not (0x8000 or 0xa000))continue;
            if(!firstById.TryGetValue(e.Node.Id,out var first)||StringComparer.Ordinal.Compare(e.Path,first)<0)
                firstById[e.Node.Id]=e.Path;
        }
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var e in manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            if(e.Node.Type is 0x8000 or 0xa000)result.Add(e.Path,firstById[e.Node.Id]);
        }
        return result;
    }
}
