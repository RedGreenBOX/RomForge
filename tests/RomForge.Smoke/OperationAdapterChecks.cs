using RomForge.App;
using RomForge.Core;

internal static class OperationAdapterChecks
{
    private static async Task Reject<T>(Func<Task<object>> action) where T:Exception
    {
        try{await action();}
        catch(T){return;}
        throw new Exception("Expected "+typeof(T).Name);
    }

    public static async Task Run()
    {
        var ids=AdvancedOperations.Choices.Select(c=>c.Id).Order().ToArray();
        if(!ids.SequenceEqual(Enumerable.Range(32,24)))throw new Exception("Advanced operation catalog mismatch.");
        foreach(var choice in AdvancedOperations.Choices)
        {
            if(choice.Fields.Select(f=>f.Key).Distinct(StringComparer.Ordinal).Count()!=choice.Fields.Length)
                throw new Exception("Duplicate operation field: "+choice.Id);
        }
        var empty=new Dictionary<string,string>(StringComparer.Ordinal);
        for(int id=0;id<56;id++)
        {
            int kind=id;
            Task<object> Execute(CancellationToken token)=>kind<32?
                Operations.ExecuteAsync(new(kind,"","","","",""),token):
                AdvancedOperations.ExecuteAsync(kind,empty,token);
            await Reject<ArgumentException>(()=>Execute(default));
            await Reject<OperationCanceledException>(()=>Execute(new CancellationToken(true)));
        }
        var dir=Directory.CreateTempSubdirectory("romforge-adapters-");
        try
        {
            string path=Path.Combine(dir.FullName,"super.img");
            await File.WriteAllBytesAsync(path,SuperMetadataChecks.CreateImage());
            string json=System.Text.Json.JsonSerializer.Serialize(await Operations.ExecuteAsync(new(0,path,"","","1","1"),default));
            if(!json.Contains("Super",StringComparison.Ordinal))throw new Exception("Probe adapter mismatch.");
            var metadata=await Operations.ExecuteAsync(new(5,path,"","","1","1"),default);
            if(metadata is not SuperMetadata)throw new Exception("Super inspection adapter mismatch.");
            var fields=new Dictionary<string,string>(StringComparer.Ordinal)
            {["source"]=path,["second"]=path,["slot"]="1",["limit"]="65536"};
            var compare=await AdvancedOperations.ExecuteAsync(32,fields,default);
            if(compare is not SuperComparison {Matches:true})throw new Exception("Super compare adapter mismatch.");
            fields["output"]=Path.Combine(dir.FullName,"parts");
            fields["names"]="system_a";
            var extract=await AdvancedOperations.ExecuteAsync(33,fields,default);
            if(extract is not SuperExtraction {Count:1,Bytes:4096}||!File.Exists(Path.Combine(fields["output"],"system_a.img")))
                throw new Exception("Super extract adapter mismatch.");
            await Reject<IOException>(()=>AdvancedOperations.ExecuteAsync(33,fields,default));
            string prop=Path.Combine(dir.FullName,"build.prop");
            await File.WriteAllTextAsync(prop,"ro.product.device=onyx\n");
            if(await Operations.ExecuteAsync(new(23,prop,"","","",""),default) is not BuildProperties props||props.Get("ro.product.device")!="onyx")
                throw new Exception("Build property adapter mismatch.");
            await Reject<ArgumentException>(()=>Operations.ExecuteAsync(new(5,path,"","","0","1"),default));
            await Reject<ArgumentException>(()=>AdvancedOperations.ExecuteAsync(56,fields,default));
        }
        finally{dir.Delete(true);}
        Console.WriteLine("56/56 operation adapters: missing input and cancellation; 5 successful synthetic adapter operations.");
    }
}
