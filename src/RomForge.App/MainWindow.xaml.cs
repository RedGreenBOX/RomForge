using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using RomForge.Core;

namespace RomForge.App;
public sealed partial class MainWindow : Window
{
    private CancellationTokenSource? running;
    private bool closed;
    private ProjectWindow? wizard;
    private ToolsWindow? tools;
    private PipelineWindow? pipeline;
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1000,850));
        Closed+=(_,_)=>{closed=true;running?.Cancel();};
    }
    private void OpenPipeline(object sender,RoutedEventArgs e)
    {
        if(pipeline==null){pipeline=new PipelineWindow();pipeline.Closed+=(_,_)=>pipeline=null;}
        pipeline.Activate();
    }
    private void OpenTools(object sender,RoutedEventArgs e)
    {
        if(tools==null){tools=new ToolsWindow();tools.Closed+=(_,_)=>tools=null;}
        tools.Activate();
    }
    private void OpenWizard(object sender,RoutedEventArgs e)
    {
        if(wizard==null)
        {
            wizard=new ProjectWindow();
            wizard.Closed+=(_,_)=>wizard=null;
        }
        wizard.Activate();
    }
    private async void PickSource(object sender,RoutedEventArgs e)=>await PickFileAsync(Source,false);
    private async void PickRecipe(object sender,RoutedEventArgs e)=>await PickFileAsync(Recipe,true);
    private async Task PickFileAsync(Microsoft.UI.Xaml.Controls.TextBox target,bool json)
    {
        if(running!=null)return;
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(json?".json":"*");
            var file=await picker.PickSingleFileAsync();
            if(file!=null&&!closed)target.Text=file.Path;
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
    }
    private async void PickWorkspace(object sender,RoutedEventArgs e)
    {
        if(running!=null)return;
        try
        {
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder=await picker.PickSingleFolderAsync();
            if(folder!=null&&!closed)Source.Text=folder.Path;
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
    }
    private void Cancel(object sender,RoutedEventArgs e)
    {running?.Cancel();Status.Text="Запрошена отмена…";}
    private async void Run(object sender,RoutedEventArgs e)
    {
        if(running!=null)return;
        var request=new OperationRequest(Operation.SelectedIndex,Source.Text.Trim(),Destination.Text.Trim(),Recipe.Text.Trim(),Budget.Text.Trim(),Slot.Text.Trim());
        using var cts=new CancellationTokenSource();running=cts;
        RunButton.IsEnabled=false;CancelButton.IsEnabled=true;Busy.IsActive=true;
        Report.Text="";Status.Text="Выполняется…";
        try
        {
            // No native filesystem work on the UI thread; cancellation is cooperative.
            string result=await Task.Run(async()=>
            {
                object value=await Operations.ExecuteAsync(request,cts.Token);
                return JsonSerializer.Serialize(value,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
            });
            if(!closed)
            {
                const int previewLimit=512*1024;
                Report.Text=result.Length<=previewLimit?result:result[..previewLimit]+"\n… (предпросмотр ограничен)";
                Status.Text="Операция завершена. Образ не разрешён к прошивке.";
            }
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(Exception error){if(!closed){Status.Text="Ошибка";Report.Text=error.Message;}}
        finally
        {
            running=null;
            if(!closed){RunButton.IsEnabled=true;CancelButton.IsEnabled=false;Busy.IsActive=false;}
        }
    }
}
