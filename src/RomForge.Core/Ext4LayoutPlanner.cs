using System.Text;
namespace RomForge.Core;
public sealed record Ext4GroupPlan(uint Group,ulong FirstBlock,ulong SuperAndDescriptors,ulong BlockBitmap,
    ulong InodeBitmap,ulong InodeTable,ulong InodeTableBlocks,ulong DataStart,ulong DataCapacity);
public sealed record Ext4LayoutPlan(ulong ImageBytes,uint BlockSize,uint BlocksPerGroup,uint InodesPerGroup,ulong RequiredInodes,
    ulong MinimumDataBlocks,ulong ReservedMetadataBlocks,ulong DataCapacity,bool LowerBoundFits,
    bool WriterAvailable,IReadOnlyList<Ext4GroupPlan> Groups,IReadOnlyList<string> Limitations);

/// <summary>Conservative preliminary 4KiB EXT layout model with 32/64-byte descriptors and 32-bit block address limits; does not serialize a filesystem.</summary>
public static class Ext4LayoutPlanner
{
    public static Ext4LayoutPlan PlanWorkspace(string workspace,long maxImageBytes,CancellationToken token=default,bool wideDescriptors=false)
        =>PlanManifest(ImageWorkspace.ReadManifest(workspace),maxImageBytes,token,wideDescriptors);
    internal static Ext4LayoutPlan PlanManifest(WorkspaceManifest m,long maxImageBytes,CancellationToken token=default,bool wideDescriptors=false)
    {
        token.ThrowIfCancellationRequested();
        const uint block=4096,perGroup=32768,inodeBytes=256;
        if(maxImageBytes<=0||maxImageBytes%block!=0||(ulong)maxImageBytes/block>uint.MaxValue)
            throw new ArgumentException("Block-aligned 32-bit EXT image budget required.");
        ulong blocks=(ulong)maxImageBytes/block;
        uint groups=checked((uint)Ceil(blocks,perGroup));
        if(groups is <1 or >32768)throw new NotSupportedException("Group count outside planning limit.");
        if(!m.TraversalComplete)throw new InvalidDataException("Complete workspace required.");
        var entries=m.Entries.ToDictionary(e=>e.Path,StringComparer.Ordinal);
        if(!entries.TryGetValue("/",out var root)||root.Node.Type!=0x4000)throw new InvalidDataException("Missing root directory.");
        var directories=entries.Values.Where(e=>e.Node.Type==0x4000).ToDictionary(e=>e.Path,_=>24ul,StringComparer.Ordinal);
        var inodeIds=new HashSet<ulong>();ulong minimum=0;
        var utf8=new UTF8Encoding(false,true);
        foreach(var e in entries.Values)
        {
            token.ThrowIfCancellationRequested();
            if(e.Node.Type is not (0x4000 or 0x8000 or 0xa000)||e.XattrStatus!="read")
                throw new NotSupportedException("Special node or incomplete metadata: "+e.Path);
            if(e.Path!="/")
            {
                int slash=e.Path.LastIndexOf('/');
                if(slash<0||!e.Path.StartsWith('/')||e.Path[1..].Split('/').Any(p=>p.Length==0||p is "." or ".."))
                    throw new InvalidDataException("Invalid virtual path.");
                int n=utf8.GetByteCount(e.Path[(slash+1)..]);if(n is <1 or >255)throw new InvalidDataException("Invalid name length.");
                string parent=slash==0?"/":e.Path[..slash];
                if(!directories.ContainsKey(parent))throw new InvalidDataException("Missing parent directory.");
                directories[parent]=checked(directories[parent]+(ulong)((8+n+3)&~3));
            }
            if(!inodeIds.Add(e.Node.Id))
            {if(e.Node.Type!=0x8000)throw new NotSupportedException("Nonregular alias.");continue;}
            if(e.Node.Type==0x8000)
            {
                if(e.ContentStatus!="exported")throw new InvalidDataException("Unreadable file.");
                minimum=checked(minimum+Ceil(e.Node.Size,block));
            }
            else if(e.Node.Type==0xa000)
            {
                if(e.ContentStatus!="link-recorded")throw new InvalidDataException("Unreadable link.");
                if(e.Node.Size>60)minimum=checked(minimum+Ceil(e.Node.Size,block));
            }
        }
        foreach(ulong bytes in directories.Values)minimum=checked(minimum+Ceil(bytes,block));
        // Root inode is reserved; leave 1..10 reserved and allocate other nodes from 11.
        ulong required=checked((ulong)inodeIds.Count+9);
        uint ipg=checked((uint)(Ceil(Math.Max(16ul,Ceil(required,groups)),block/inodeBytes)*(block/inodeBytes)));
        if(ipg>block*8)throw new NotSupportedException("Inode bitmap capacity exceeded.");
        ulong table=Ceil((ulong)ipg*inodeBytes,block),gdt=Ceil((ulong)groups*(wideDescriptors?64u:32u),block);
        var rows=new List<Ext4GroupPlan>();ulong metadata=0,capacity=0;
        for(uint g=0;g<groups;g++)
        {
            token.ThrowIfCancellationRequested();
            ulong first=(ulong)g*perGroup,available=Math.Min((ulong)perGroup,blocks-first);
            // No sparse_super: conservatively reserve backup superblock/GDT in every group.
            ulong fixedBlocks=1+gdt+2+table;
            if(available<fixedBlocks)throw new InvalidDataException("Group too short for fixed metadata: "+g);
            ulong bitmap=first+1+gdt;
            rows.Add(new(g,first,1+gdt,bitmap,bitmap+1,bitmap+2,table,first+fixedBlocks,available-fixedBlocks));
            metadata+=fixedBlocks;capacity+=available-fixedBlocks;
        }
        return new((ulong)maxImageBytes,block,perGroup,ipg,required,minimum,metadata,capacity,minimum<=capacity,false,
            rows.AsReadOnly(),new[]{"Planning only; no serialized superblock, group descriptors, bitmaps or inode tables.",
                "Data estimate is a lower bound: directory packing, extent/indirect nodes, xattrs and journal space not allocated.",
                "Observed alias counts and source timestamps are incomplete; no full filesystem or flash verification."});
    }
    private static ulong Ceil(ulong n,ulong d)=>n/d+(n%d==0?0ul:1ul);
}
