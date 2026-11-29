namespace RomForge.Core;
public sealed record SuperLayoutReport(SuperBudgetReport Budget,SuperAllocation? ProposedAllocation,string? AllocationError,bool FlashEnabled);
public static class SuperLayoutPreview
{
    public static SuperMetadata Read(string image,uint slot)
    {
        ImageWorkspace.Ordinary(image);using var file=File.OpenRead(image);
        return SuperMetadataReader.Read(file,slot);
    }
    public static SuperLayoutReport Plan(SuperMetadata metadata,IReadOnlyDictionary<string,ulong> sizes,ulong reserve)
    {
        var budget=SuperBudgetPlanner.Analyze(metadata,sizes,reserve);
        if(!budget.AggregateFits)return new(budget,null,"Aggregate/group limits exceeded.",false);
        try
        {
            // Report rounded sizes but require explicit block-aligned input for actual allocation.
            var allocation=SuperExtentAllocator.Allocate(metadata,sizes,reserve);
            _=SuperMetadataWriter.Encode(allocation.Metadata);
            return new(budget,allocation,null,false);
        }
        catch(Exception error) when(error is InvalidDataException or NotSupportedException or OverflowException)
        {return new(budget,null,error.Message,false);}
    }
    public static void SaveReport(string path,SuperLayoutReport report)=>ProjectFiles.WriteNew(path,report);
}
