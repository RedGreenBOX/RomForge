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
            if(string.IsNullOrWhiteSpace(r.Destination))throw new ArgumentException("Укажите новую выходную папку.");
            string path=Path.GetFullPath(r.Destination);
            if(Path.Exists(path))throw new IOException("Выходная папка уже существует.");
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
            case 2:using(var f=File.OpenRead(source))return FileSystemInspector.Read(f);
            case 3:using(var f=File.OpenRead(source))return BootImageReader.Read(f);
            case 4:using(var f=File.OpenRead(source))return AvbInspector.Read(f);
            case 5:
                if(!uint.TryParse(r.Slot,NumberStyles.None,CultureInfo.InvariantCulture,out uint slot))throw new ArgumentException("Некорректный слот.");
                using(var f=File.OpenRead(source))return SuperMetadataReader.Read(f,slot);
            case 6:using(var f=File.OpenRead(source))return ImageWorkspace.Export(f,Output(),Budget(),token);
            case 7:return WorkspacePatchExecutor.Apply(source,Output(),WorkspacePatchRecipe.ReadFile(Recipe()),token);
            case 8:return await PartitionRebuilder.BuildAsync(source,Output(),PartitionRebuildRecipe.ReadFile(Recipe()),token);
            case 9:return await PortPipelineExecutor.RunAsync(source,Output(),PortPipelineRecipe.ReadFile(Recipe()),token);
            case 10:return NativeErofsWriter.Build(source,Output(),NativeErofsRecipe.ReadFile(Recipe()),token);
            case 11:return Ext4LayoutPlanner.PlanWorkspace(source,Budget(),token);
            case 12:return NativeExt4Writer.Build(source,Output(),NativeExt4Recipe.ReadFile(Recipe()),token);
            default:throw new ArgumentException("Выберите операцию.");
        }
    }
}
