using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace RomForge.Core;

public sealed record RecipeField(string Name,Type ValueType,bool Optional,IReadOnlyList<RecipeField> Children,RecipeField? Item,JsonNode? Default)
{
    public JsonNode? NewValue(bool enableOptional=false)
    {
        if(Optional&&!enableOptional)return null;
        if(Default!=null)return Default.DeepClone();
        if(Item!=null)return new JsonArray();
        if(Children.Count!=0)
        {
            var result=new JsonObject();
            foreach(var field in Children)result.Add(field.Name,field.NewValue());
            return result;
        }
        if(ValueType==typeof(string))return JsonValue.Create("");
        if(ValueType==typeof(bool))return JsonValue.Create(false);
        return JsonValue.Create(0);
    }
    public JsonNode? Normalize(JsonNode? value)
    {
        if(value==null)
        {
            if(Optional)return null;
            throw new InvalidDataException("Missing required field: "+Name);
        }
        if(Item!=null)
        {
            if(value is not JsonArray array||array.Count>512)throw new InvalidDataException("Expected bounded list: "+Name);
            var result=new JsonArray();
            foreach(var entry in array)result.Add(Item.Normalize(entry));
            return result;
        }
        if(Children.Count!=0)
        {
            if(value is not JsonObject obj)throw new InvalidDataException("Expected object: "+Name);
            var result=new JsonObject();
            var source=new Dictionary<string,JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach(var p in obj)
                if(!source.TryAdd(p.Key,p.Value)||!Children.Any(f=>string.Equals(f.Name,p.Key,StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Unknown or duplicate field: "+p.Key);
            foreach(var f in Children)
                result.Add(f.Name,f.Normalize(source.TryGetValue(f.Name,out var v)?v:f.NewValue()));
            return result;
        }
        if(value is not JsonValue)throw new InvalidDataException("Expected scalar: "+Name);
        // Use the actual CLR type, preserving full UInt64/Int64 precision.
        object scalar=JsonSerializer.Deserialize(value.ToJsonString(),ValueType)??throw new InvalidDataException("Invalid value: "+Name);
        return JsonSerializer.SerializeToNode(scalar,ValueType);
    }
}
public sealed record RecipeDefinition(string Id,string Title,Type RecipeType,string? Example,RecipeField Root);
public static class RecipeEditorCatalog
{
    // The Super resize disk format intentionally differs from the runtime record:
    // replacement file names are relative to the saved recipe, never arbitrary paths.
    public sealed record ResizeFile(string Partition,string File,string Sha256);
    public sealed record ResizeDocument(int SchemaVersion,uint Slot,long MaxBytes,ulong ReserveBytes,string SourceSha256,IReadOnlyList<ResizeFile> Replacements);
    private static RecipeField Describe(string name,Type type,bool optional,JsonNode? initial,int depth)
    {
        if(depth>14)throw new InvalidOperationException("Recipe schema depth exceeded.");
        type=Nullable.GetUnderlyingType(type)??type;
        if(type.IsGenericType&&type.GetGenericTypeDefinition()==typeof(IReadOnlyList<>))
            return new(name,type,optional,[],Describe("item",type.GetGenericArguments()[0],false,null,depth+1),initial);
        if(type==typeof(string)||type==typeof(bool)||type==typeof(int)||type==typeof(uint)||type==typeof(long)||type==typeof(ulong))
            return new(name,type,optional,[],null,name=="schemaVersion"?JsonValue.Create(1):initial);
        var constructor=type.GetConstructors().OrderByDescending(c=>c.GetParameters().Length).First();
        var nullability=new NullabilityInfoContext();
        var children=constructor.GetParameters().Select(p=>Describe(JsonNamingPolicy.CamelCase.ConvertName(p.Name!),p.ParameterType,
            Nullable.GetUnderlyingType(p.ParameterType)!=null||nullability.Create(p).ReadState==NullabilityState.Nullable,
            p.HasDefaultValue&&p.DefaultValue!=null?JsonSerializer.SerializeToNode(p.DefaultValue,p.ParameterType):null,depth+1)).ToArray();
        return new(name,type,optional,children,null,initial);
    }
    private static RecipeDefinition D<T>(string id,string title,string? example=null)=>new(id,title,typeof(T),example,Describe("recipe",typeof(T),false,null,0));
    public static IReadOnlyList<RecipeDefinition> All { get; } =
    [
        D<WorkspacePatchRecipe>("workspace-patch","Патч рабочей области","workspace-patch.json"),
        D<PartitionRebuildRecipe>("partition-rebuild","Пересборка раздела","partition-rebuild.json"),
        D<PortPipelineRecipe>("port-pipeline","Сборка Super","port-pipeline.json"),
        D<NativeErofsRecipe>("native-erofs","Нативная сборка EROFS","native-erofs.json"),
        D<NativeExt4Recipe>("native-ext4","Нативная сборка EXT4","native-ext4.json"),
        D<CompatibilityRecipe>("firmware-compat","Совместимость прошивок","firmware-compat.json"),
        D<OnyxAdaptationRecipe>("onyx-prepare","Подготовка POCO F7","onyx-prepare.json"),
        D<FirmwarePipelineRecipe>("firmware-pipeline","Комплект прошивки","firmware-pipeline.json"),
        D<ResizeDocument>("super-resize","Новая разметка Super"),
        D<RamdiskEditRecipe>("ramdisk-repack","Редактирование Ramdisk","ramdisk-repack.json"),
        D<AndroidFsBuildRecipe>("fs-build","Внешняя сборка файловой системы","fs-build.erofs.json"),
        D<PortExecutionRecipe>("port-execute","Выполнение портирования","port-execute.json"),
        D<AndroidTextRecipe>("text-patch","Текстовый патч","text-patch.prop.json"),
        D<SuperPreparationRecipe>("super-prepare","Подготовка Super","super-prepare.json"),
        D<BootRepackRecipe>("boot-repack","Пересборка Boot","boot-repack.json"),
        D<AvbTreeRecipe>("avb-tree","Дерево AVB","avb-tree.json"),
        D<AvbSigningRecipe>("avb-sign","Подпись AVB","avb-sign-hash.json")
    ];
    public static RecipeDefinition For(string id)=>All.Single(x=>x.Id==id);
    // Include hidden optional subtrees; reject the whole form rather than dropping rows.
    public static int CountEditorFields(RecipeField field,JsonNode? value,int limit)
    {
        int count=0;
        void Walk(RecipeField current,JsonNode? node)
        {
            if(count>=limit)throw new InvalidDataException("Recipe exceeds editor field budget.");
            count++;
            if(current.Optional)
            {
                Walk(current with{Optional=false},node??current.NewValue(true));
                return;
            }
            if(current.Item!=null)
            {
                if(node is JsonArray array)
                {
                    if(array.Count>512)throw new InvalidDataException("Recipe exceeds editor list budget.");
                    foreach(var item in array)Walk(current.Item,item);
                }
                return;
            }
            foreach(var child in current.Children)
                Walk(child,node is JsonObject obj?obj[child.Name]:child.NewValue());
        }
        Walk(field,value);return count;
    }
    public static JsonObject Read(RecipeDefinition definition,string path)
    {
        ImageWorkspace.Ordinary(path);
        using var input=File.OpenRead(path);
        if(input.Length>1024*1024)throw new InvalidDataException("Recipe exceeds 1 MiB.");
        using var document=JsonDocument.Parse(input,new JsonDocumentOptions{MaxDepth=16});
        void Unique(JsonElement node)
        {
            if(node.ValueKind==JsonValueKind.Object)
            {
                var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var p in node.EnumerateObject())
                {if(!names.Add(p.Name))throw new InvalidDataException("Duplicate recipe field: "+p.Name);Unique(p.Value);}
            }
            else if(node.ValueKind==JsonValueKind.Array)foreach(var item in node.EnumerateArray())Unique(item);
        }
        Unique(document.RootElement);
        var result=(JsonObject)definition.Root.Normalize(JsonNode.Parse(document.RootElement.GetRawText()))!;
        if(result["schemaVersion"]?.GetValue<int>()!=1)throw new InvalidDataException("Unsupported recipe schema.");
        return result;
    }
    public static void SaveNew(RecipeDefinition definition,JsonNode value,string path)
    {
        path=Path.GetFullPath(path);
        if(Path.Exists(path))throw new IOException("Choose a new recipe file.");
        var normalized=definition.Root.Normalize(value)!;
        if(normalized["schemaVersion"]?.GetValue<int>()!=1)throw new InvalidDataException("Unsupported recipe schema.");
        var bytes=JsonSerializer.SerializeToUtf8Bytes(normalized,new JsonSerializerOptions{WriteIndented=true,MaxDepth=16});
        if(bytes.Length>1024*1024)throw new InvalidDataException("Recipe exceeds 1 MiB.");
        string stage=path+"."+Guid.NewGuid().ToString("N")+".partial";
        try
        {
            using(var output=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))output.Write(bytes);
            if(definition.Id=="super-resize")_=SuperBuildRecipe.ReadFile(stage);
            else _=JsonSerializer.Deserialize(bytes,definition.RecipeType,RecipeJson.Options)??throw new InvalidDataException("Invalid recipe.");
            File.Move(stage,path);
        }
        finally{if(File.Exists(stage))File.Delete(stage);}
    }
}
