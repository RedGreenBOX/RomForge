using System.Text.Json.Nodes;
using RomForge.Core;
internal static class RecipeEditorChecks
{
    public static void Run()
    {
        if(RecipeEditorCatalog.All.Count!=17)throw new Exception("Recipe catalog incomplete.");
        foreach(var definition in RecipeEditorCatalog.All)
        {
            var value=definition.Root.NewValue()!;
            if(definition.Root.Normalize(value) is not JsonObject obj||obj["schemaVersion"]?.GetValue<int>()!=1)
                throw new Exception("Invalid draft: "+definition.Id);
        }
        foreach(var definition in RecipeEditorCatalog.All)
        {
            var value=definition.Root.NewValue()!;
            int fields=RecipeEditorCatalog.CountEditorFields(definition.Root,value,4096);
            if(fields<1||RecipeEditorCatalog.CountEditorFields(definition.Root,value,fields)!=fields)
                throw new Exception("Editor field count mismatch.");
            try{RecipeEditorCatalog.CountEditorFields(definition.Root,value,fields-1);throw new Exception("Editor budget accepted.");}
            catch(InvalidDataException){}
        }
        var scalar=new RecipeField("item",typeof(string),false,[],null,null);
        var list=new RecipeField("list",typeof(IReadOnlyList<string>),false,[],scalar,null);
        var rows=new JsonArray();
        for(int i=0;i<512;i++)rows.Add(JsonValue.Create("row"));
        if(RecipeEditorCatalog.CountEditorFields(list,rows,513)!=513)throw new Exception("List field count mismatch.");
        rows.Add(JsonValue.Create("overflow"));
        try{RecipeEditorCatalog.CountEditorFields(list,rows,4096);throw new Exception("Oversized list accepted.");}
        catch(InvalidDataException){}
        var avb=RecipeEditorCatalog.For("avb-sign");
        var draft=(JsonObject)avb.Root.NewValue()!;
        draft["rollbackIndex"]=JsonValue.Create(ulong.MaxValue);
        if(avb.Root.Normalize(draft)!["rollbackIndex"]!.GetValue<ulong>()!=ulong.MaxValue)throw new Exception("UInt64 precision lost.");
        var boot=RecipeEditorCatalog.For("boot-repack");
        var root=(JsonObject)boot.Root.NewValue()!;
        if(root["fragment"]!=null)throw new Exception("Optional fragment must be null.");
        root["unknown"]=true;
        try{boot.Root.Normalize(root);throw new Exception("Unknown field accepted.");}catch(InvalidDataException){}
        var dir=Directory.CreateTempSubdirectory("romforge-recipe-editor-");
        try
        {
            var native=RecipeEditorCatalog.For("native-ext4");
            var data=(JsonObject)native.Root.NewValue()!;
            data["manifestSha256"]=new string('a',64);data["imageBytes"]=1048576;data["maxContentBytes"]=1048576;
            string path=Path.Combine(dir.FullName,"recipe.json");
            RecipeEditorCatalog.SaveNew(native,data,path);
            if(NativeExt4Recipe.ReadFile(path).ImageBytes!=1048576)throw new Exception("Recipe roundtrip mismatch.");
            try{RecipeEditorCatalog.SaveNew(native,data,path);throw new Exception("Existing recipe overwritten.");}catch(IOException){}
            var bad=Path.Combine(dir.FullName,"duplicate.json");
            File.WriteAllText(bad,"{\"schemaVersion\":1,\"SchemaVersion\":1}");
            try{RecipeEditorCatalog.Read(native,bad);throw new Exception("Duplicate property accepted.");}catch(InvalidDataException){}
        }
        finally{dir.Delete(true);}
    }
}
