using System.Globalization;
using RomForge.Core;
namespace RomForge.App;

internal sealed record ToolField(string Key,string Label,string Kind="text",string Default="");
internal sealed record ToolChoice(int Id,int Category,string Label,ToolField[] Fields);
internal static class AdvancedOperations
{
    private static ToolField File(string k,string l)=>new(k,l,"file");
    private static ToolField Folder(string k,string l)=>new(k,l,"folder");
    private static ToolField NewFile(string k,string l)=>new(k,l,"output-file");
    private static ToolField NewFolder(string k,string l)=>new(k,l,"output-folder");
    private static ToolField Text(string k,string l,string value="")=>new(k,l,"text",value);
    private static ToolField List(string k,string l,string type)=>new(k,l,type);
    private static ToolField Limit()=>Text("limit","Лимит, байт","34359738368");
    private static ToolField Slot()=>Text("slot","Слот Super","0");
    internal static readonly ToolChoice[] Choices=
    [
        new(32,1,"Сравнение двух Super",[File("source","Исходный Super"),File("second","Сравниваемый Super"),Slot(),Limit()]),
        new(33,1,"Извлечение разделов Super",[File("source","Super (RAW / Sparse)"),NewFolder("output","Новая папка результата"),Slot(),List("names","Имена разделов, по одному на строку","lines"),Limit()]),
        new(34,1,"Каталог EROFS по NID",[File("source","EROFS"),Text("node","NID (пусто — корень)")]),
        new(35,1,"Каталог EXT4 по inode",[File("source","EXT4"),Text("node","Inode","2")]),
        new(36,5,"План портирования",[File("profile","Профиль устройства"),Folder("base","Базовая ROM"),Folder("donor","Донорская ROM"),Folder("stock","Стоковая ROM")]),
        new(37,4,"Сравнение трёх файловых систем",[File("base","Базовый IMG"),File("donor","Донорский IMG"),File("stock","Стоковый IMG"),Limit()]),
        new(38,1,"Атрибуты EXT4",[File("source","EXT4"),Text("node","Inode","2")]),
        new(39,1,"Атрибуты EROFS",[File("source","EROFS"),Text("node","NID")]),
        new(40,1,"Кластеры EROFS",[File("source","EROFS"),Text("node","NID")]),
        new(41,1,"Бюджет разделов Super",[File("source","Super (RAW / Sparse)"),Slot(),Text("reserve","Резерв, байт","0"),List("sizes","Размеры разделов (имя=байты), по одной строке","lines"),Limit()]),
        new(42,5,"Замена разделов Super без изменения разметки",[File("source","RAW Super"),NewFile("output","Новый Super IMG"),Slot(),Limit(),Text("digest","Ожидаемый SHA-256 исходного Super"),List("replacements","Разделы для замены","replacements")]),
        new(43,5,"Сборка файловой системы внешним инструментом",[File("recipe","Рецепт сборки JSON")]),
        new(44,5,"Анализ с адаптером ROM",[File("profile","Профиль устройства"),File("adapter","Адаптер"),Folder("base","Базовая ROM"),Folder("donor","Донорская ROM"),Folder("stock","Стоковая ROM")]),
        new(45,5,"Выполнение рецепта портирования",[File("profile","Профиль устройства"),File("adapter","Адаптер"),Folder("base","Базовая ROM"),Folder("donor","Донорская ROM"),Folder("stock","Стоковая ROM"),File("recipe","Рецепт"),NewFolder("output","Новая папка результата")]),
        new(46,2,"Применение текстового патча",[File("source","Исходный файл"),NewFile("output","Новый файл"),File("recipe","Рецепт патча")]),
        new(47,5,"Подготовка рецепта Super",[File("source","RAW Super"),File("recipe","Рецепт подготовки"),NewFolder("output","Новая папка результата")]),
        new(48,4,"Сравнение VINTF",[File("source","Матрица совместимости"),List("providers","Манифесты поставщиков","files")]),
        new(49,4,"Поиск ELF-зависимостей",[List("workspaces","Рабочие области","folders"),Limit()]),
        new(50,3,"Пересборка Boot",[File("source","Исходный Boot"),File("ramdisk","Новый Ramdisk"),NewFile("output","Новый Boot IMG"),File("recipe","Рецепт пересборки")]),
        new(51,2,"Восстановление дерева со ссылками",[Folder("source","Рабочая область"),NewFolder("output","Новая папка результата"),Limit()]),
        new(52,3,"Проверка AVB",[File("source","VBMeta"),Text("partition","Имя раздела"),File("image","Образ раздела"),Text("digest","Доверенный SHA-256 ключа"),Limit()]),
        new(53,3,"Генерация AVB hash tree",[File("source","Исходный IMG"),NewFile("output","Новый файл дерева"),File("recipe","Рецепт")]),
        new(54,3,"Подпись AVB",[File("source","Исходный IMG"),NewFile("output","Новый подписанный IMG"),File("key","Закрытый RSA-ключ PEM"),File("recipe","Рецепт подписи")]),
        new(55,3,"SHA-256 открытого AVB-ключа",[File("source","RSA-ключ PEM")]),
        new(56,4,"Поиск Xiaomi FW",[Text("codename","Codename"),Text("region","Регион (MI / EU / CN / IN / RU)"),Text("android","Версия Android"),Text("version","Точная версия FW (необязательно)")]),
        new(57,4,"Поиск FW по stock build.prop",[File("source","Stock build.prop")]),
        new(58,4,"Скачать точную Xiaomi FW",[Text("codename","Codename"),Text("region","Регион"),Text("android","Версия Android"),Text("version","Точная версия FW"),Folder("cache","Папка кэша"),Text("sha256","Доверенный SHA-256 (необязательно)")])
    ];
    internal static async Task<object> ExecuteAsync(int id,IReadOnlyDictionary<string,string> fields,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string Value(string k)=>fields.GetValueOrDefault(k,"").Trim();
        string Required(string k)=>Value(k) is {Length:>0} v?v:throw new ArgumentException("Заполните поле: "+k);
        string PathValue(string k)=>Path.GetFullPath(Required(k));
        string Output(string k){string p=PathValue(k);if(Path.Exists(p))throw new IOException("Путь результата уже существует.");return p;}
        ulong Number(string k)=>ulong.TryParse(Required(k),NumberStyles.None,CultureInfo.InvariantCulture,out ulong n)?n:throw new ArgumentException("Некорректное число: "+k);
        long Bytes()=>checked((long)Number("limit"));
        uint SlotNumber()=>checked((uint)Number("slot"));
        string[] Lines(string k)=>Value(k).Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        string[] Paths(string k)=>Lines(k).Select(Path.GetFullPath).ToArray();
        switch(id)
        {
            case 32:return await SuperImageOperations.CompareAsync(PathValue("source"),PathValue("second"),SlotNumber(),Bytes(),token);
            case 33:return await SuperImageOperations.ExtractAsync(PathValue("source"),Output("output"),SlotNumber(),Lines("names"),Bytes(),token);
            case 34:using(var f=FileSystemImage.OpenRead(PathValue("source"),token))
                {var fs=new ErofsFlatReader(f);return fs.ListDirectory(Value("node")==""?fs.RootNid:Number("node"),token);}
            case 35:using(var f=FileSystemImage.OpenRead(PathValue("source"),token))return new Ext4Reader(f).ListDirectory(checked((uint)Number("node")),token);
            case 36:case 44:
                using(var f=System.IO.File.OpenRead(PathValue("profile")))
                    return await PortPlanner.AnalyzeAsync(PortProfile.Read(f),PathValue("base"),PathValue("donor"),PathValue("stock"),token,id==44?PortAdapterPolicy.ReadFile(PathValue("adapter")):null);
            case 37:
                using(var a=FileSystemImage.OpenRead(PathValue("base"),token))
                using(var d=FileSystemImage.OpenRead(PathValue("donor"),token))
                using(var s=FileSystemImage.OpenRead(PathValue("stock"),token))
                    return ImageTreeComparer.Compare(new VirtualImageReader(a).Inventory(Bytes(),token),new VirtualImageReader(d).Inventory(Bytes(),token),new VirtualImageReader(s).Inventory(Bytes(),token),token);
            case 38:using(var f=FileSystemImage.OpenRead(PathValue("source"),token))return new Ext4Reader(f).ReadAllXattrs(checked((uint)Number("node")));
            case 39:using(var f=FileSystemImage.OpenRead(PathValue("source"),token))return new ErofsFlatReader(f).ReadXattrs(Number("node"));
            case 40:using(var f=FileSystemImage.OpenRead(PathValue("source"),token))return new ErofsFlatReader(f).ReadLegacyClusters(Number("node"),token);
            case 41:
                var sizes=new Dictionary<string,ulong>(StringComparer.Ordinal);
                foreach(var line in Lines("sizes"))
                {
                    var pieces=line.Split('=',2);
                    if(pieces.Length!=2||!ulong.TryParse(pieces[1],NumberStyles.None,CultureInfo.InvariantCulture,out ulong size)||!sizes.TryAdd(pieces[0].Trim(),size))
                        throw new ArgumentException("Укажите разные разделы в формате имя=байты.");
                }
                return await SuperImageOperations.WithRawAsync(PathValue("source"),Bytes(),(f,_)=>Task.FromResult(SuperBudgetPlanner.Analyze(SuperMetadataReader.Read(f,SlotNumber()),sizes,Number("reserve"))),token);
            case 42:
                var replacements=new List<SuperReplacement>();
                foreach(var line in Lines("replacements"))
                {
                    var p=line.Split('\t');
                    if(p.Length!=3||p.Any(string.IsNullOrWhiteSpace))throw new ArgumentException("Заполните имя раздела, образ и SHA-256.");
                    replacements.Add(new(p[0],Path.GetFullPath(p[1]),p[2]));
                }
                return await FixedSuperBuilder.BuildAsync(PathValue("source"),Output("output"),SlotNumber(),Bytes(),Required("digest"),replacements,token);
            case 43:return await AndroidFileSystemBuilder.BuildAsync(AndroidFileSystemBuilder.ReadRecipe(PathValue("recipe")),token);
            case 45:using(var f=System.IO.File.OpenRead(PathValue("profile")))
                return await PortRecipeExecutor.ExecuteAsync(PortProfile.Read(f),PortAdapterPolicy.ReadFile(PathValue("adapter")),PathValue("base"),PathValue("donor"),PathValue("stock"),PortExecutionRecipe.ReadFile(PathValue("recipe")),Output("output"),token);
            case 46:return AndroidTextEditor.Apply(PathValue("source"),Output("output"),AndroidTextEditor.ReadRecipe(PathValue("recipe")),token);
            case 47:return await SuperRecipePreparer.PrepareAsync(PathValue("source"),Output("output"),SuperPreparationRecipe.ReadFile(PathValue("recipe")),token);
            case 48:
                using(var f=System.IO.File.OpenRead(PathValue("source")))
                {
                    var matrix=VintfInventory.Read(f);var providers=new List<VintfDocument>();
                    foreach(var path in Paths("providers")){token.ThrowIfCancellationRequested();using var provider=System.IO.File.OpenRead(path);providers.Add(VintfInventory.Read(provider));}
                    if(providers.Count==0)throw new ArgumentException("Выберите манифесты.");
                    return VintfCompatibility.Compare(matrix,providers);
                }
            case 49:
                var workspaces=Paths("workspaces");if(workspaces.Length==0)throw new ArgumentException("Выберите рабочие области.");
                return ElfDependencyResolver.Scan(workspaces,Bytes(),token);
            case 50:return BootRepacker.Repack(PathValue("source"),PathValue("ramdisk"),Output("output"),BootRepackRecipe.ReadFile(PathValue("recipe")),token);
            case 51:return LinuxLinkMaterializer.Materialize(PathValue("source"),Output("output"),Bytes(),token);
            case 52:return AvbVerifier.Verify(PathValue("source"),Required("partition"),PathValue("image"),Required("digest"),Bytes(),token);
            case 53:return AvbHashTree.Generate(PathValue("source"),Output("output"),AvbTreeRecipe.ReadFile(PathValue("recipe")),token);
            case 54:return AvbWriter.Build(PathValue("source"),Output("output"),PathValue("key"),AvbSigningRecipe.ReadFile(PathValue("recipe")),token);
            case 55:return new{sha256=AvbWriter.PublicKeyDigest(PathValue("source"))};
            case 56:return await XiaomiFirmwareCatalog.SearchAsync(Required("codename"),Required("region"),checked((int)Number("android")),Value("version"),token);
            case 57:return await XiaomiFirmwareMetadata.SearchAsync(PathValue("source"),token);
            case 58:return await XiaomiFirmwareDownloader.DownloadAsync(Required("codename"),Required("region"),checked((int)Number("android")),Required("version"),PathValue("cache"),Value("sha256"),token);
            default:throw new ArgumentException("Неизвестная операция.");
        }
    }
}
