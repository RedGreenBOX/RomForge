using System.Globalization;
using RomForge.Core;
namespace RomForge.App;
internal sealed record OperationRequest(int Kind,string Source,string Destination,string Recipe,string Budget,string Slot);

/// <summary>UI operation adapter; all actual format processing stays in Core.</summary>
internal static class Operations
{
    internal static async Task<object> ExecuteAsync(OperationRequest r,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(r.Source))throw new ArgumentException("Укажите источник.");
        string source=Path.GetFullPath(r.Source);
        string Output()
        {
            if(string.IsNullOrWhiteSpace(r.Destination))throw new ArgumentException("Укажите новый путь результата.");
            string path=Path.GetFullPath(r.Destination);
            if(Path.Exists(path))throw new IOException("Путь результата уже существует.");
            return path;
        }
        string Recipe()
        {
            if(string.IsNullOrWhiteSpace(r.Recipe))throw new ArgumentException("Укажите JSON-рецепт.");
            return Path.GetFullPath(r.Recipe);
        }
        long Budget()
        {
            if(!long.TryParse(r.Budget,NumberStyles.None,CultureInfo.InvariantCulture,out long n)||n is <1 or >1024)
                throw new ArgumentException("Лимит должен быть целым числом от 1 до 1024 ГиБ.");
            return checked(n*1024*1024*1024);
        }
        switch(r.Kind)
        {
            case 0:return new{path=source,format=(await ImageProbe.IdentifyFileAsync(source,token)).ToString()};
            case 1:return await RomArchiveImporter.ImportAsync(source,Output(),Budget(),token);
            case 2:using(var f=FileSystemImage.OpenRead(source,token))return FileSystemInspector.Read(f);
            case 3:using(var f=File.OpenRead(source))return BootImageReader.Read(f);
            case 4:using(var f=File.OpenRead(source))return AvbInspector.Read(f);
            case 5:
                if(!uint.TryParse(r.Slot,NumberStyles.None,CultureInfo.InvariantCulture,out uint slot))throw new ArgumentException("Некорректный слот.");
                return await SuperImageOperations.InspectAsync(source,slot,Budget(),token);
            case 6:using(var f=FileSystemImage.OpenRead(source,token))return ImageWorkspace.Export(f,Output(),Budget(),token);
            case 7:return WorkspacePatchExecutor.Apply(source,Output(),WorkspacePatchRecipe.ReadFile(Recipe()),token);
            case 8:return await PartitionRebuilder.BuildAsync(source,Output(),PartitionRebuildRecipe.ReadFile(Recipe()),token);
            case 9:return await PortPipelineExecutor.RunAsync(source,Output(),PortPipelineRecipe.ReadFile(Recipe()),token);
            case 10:return NativeErofsWriter.Build(source,Output(),NativeErofsRecipe.ReadFile(Recipe()),token);
            case 11:return Ext4LayoutPlanner.PlanWorkspace(source,Budget(),token);
            case 12:return NativeExt4Writer.Build(source,Output(),NativeExt4Recipe.ReadFile(Recipe()),token);
            case 13:using(var f=File.OpenRead(source))return DtboReader.Read(f);
            case 14:using(var f=FileSystemImage.OpenRead(source,token))return new VirtualImageReader(f).ReadBuildProperties(token);
            case 15:return FirmwareCompatibility.Analyze(CompatibilityRecipe.ReadFile(source),token);
            case 16:return await OnyxAdaptationPlanner.PrepareAsync(OnyxAdaptationRecipe.ReadFile(source),Output(),token);
            case 17:return await FirmwarePipeline.RunAsync(Output(),Recipe(),FirmwarePipelineRecipe.ReadFile(source),token);
            case 18:
                if(string.IsNullOrWhiteSpace(r.Recipe))throw new ArgumentException("Укажите имя раздела.");
                return PayloadReader.ExtractFile(source,Output(),r.Recipe,Budget(),token);
            case 19:
                if(string.IsNullOrWhiteSpace(r.Destination))throw new ArgumentException("Укажите вторую рабочую область.");
                return WorkspaceRoundtrip.Compare(ImageWorkspace.ReadManifest(source),ImageWorkspace.ReadManifest(Path.GetFullPath(r.Destination)),token);
            case 20:return RamdiskEngine.Inspect(source,256*1024*1024,token);
            case 21:return await ResizedSuperBuilder.BuildAsync(source,Output(),SuperBuildRecipe.ReadFile(Recipe()),token);
            case 22:using(var f=File.OpenText(source))return FstabReader.Read(f);
            case 23:using(var f=File.OpenText(source))return BuildPropertyReader.Read(f);
            case 24:using(var f=File.OpenText(source))return KernelConfigReader.Read(f);
            case 25:using(var f=File.OpenRead(source))return VintfInventory.Read(f);
            case 26:using(var f=File.OpenRead(source))return ElfInspector.Read(f);
            case 27:using(var f=File.OpenText(source))return FileContextsReader.Read(f);
            case 28:return ImageWorkspace.Materialize(source,Output(),Budget(),token);
            case 29:
                if(string.IsNullOrWhiteSpace(r.Recipe))throw new ArgumentException("Укажите точку монтирования.");
                return AndroidMetadataExporter.Export(ImageWorkspace.ReadManifest(source),r.Recipe,Output(),token);
            case 30:
                if(string.IsNullOrWhiteSpace(r.Recipe))throw new ArgumentException("Укажите название секции Boot.");
                return BootRepacker.Extract(source,r.Recipe,Output(),Budget(),token);
            case 31:return RamdiskEngine.Repack(source,Output(),RamdiskEditRecipe.ReadFile(Recipe()),token);
            default:throw new ArgumentException("Выберите операцию.");
        }
    }
}
