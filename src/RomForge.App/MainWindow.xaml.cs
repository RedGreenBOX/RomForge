using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using RomForge.Core;

namespace RomForge.App;
public sealed partial class MainWindow : Window
{
    private CancellationTokenSource? running;
    private bool closed,picking;
    private string? fullReport;
    private int previousOperation=-1;
    private ProjectWindow? wizard;
    private ToolsWindow? tools;
    private PipelineWindow? pipeline;
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120,880));
        UpdateOperation();
        Closed+=(_,_)=>{closed=true;running?.Cancel();wizard?.Close();tools?.Close();pipeline?.Close();};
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
    private async void PickRecipe(object sender,RoutedEventArgs e)=>await PickFileAsync(Recipe,Operation.SelectedIndex!=17);
    private async Task PickFileAsync(Microsoft.UI.Xaml.Controls.TextBox target,bool json)
    {
        if(closed||running!=null||picking)return;
        picking=true;RefreshButtons();
        try
        {
            var picker=new FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(json?".json":"*");
            var file=await picker.PickSingleFileAsync();
            if(file!=null&&!closed)target.Text=file.Path;
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private async void PickWorkspace(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking)return;
        picking=true;RefreshButtons();
        try
        {
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder=await picker.PickSingleFolderAsync();
            if(folder!=null&&!closed)Source.Text=folder.Path;
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private void OperationChanged(object sender,SelectionChangedEventArgs e)
    {
        if(OperationHint!=null&&DestinationRow!=null&&Slot!=null)UpdateOperation();
    }
    private void UpdateOperation()
    {
        int n=Operation.SelectedIndex;
        if(n<0)return;
        if(previousOperation!=n)
        {
            Recipe.Text="";Destination.Text="";previousOperation=n;
        }
        bool folder=n is 7 or 8 or 10 or 11 or 12 or 19;
        bool recipe=n is 7 or 8 or 9 or 10 or 12 or 17 or 18 or 21;
        bool destination=n is 1 or 6 or 7 or 8 or 9 or 10 or 12 or 16 or 17 or 18 or 19 or 21;
        bool budget=n is 1 or 6 or 11 or 18;
        Source.Header=folder?"Исходная рабочая область":n is 15 or 16 or 17?"Файл рецепта (.json)":"Исходный файл";
        Source.PlaceholderText=folder?"Выберите папку":"Выберите файл";
        SourceFileButton.Visibility=folder?Visibility.Collapsed:Visibility.Visible;
        SourceFolderButton.Visibility=folder?Visibility.Visible:Visibility.Collapsed;
        RecipeRow.Visibility=recipe?Visibility.Visible:Visibility.Collapsed;
        Recipe.Header=n==17?"Закрытый RSA-ключ PEM":n==18?"Имя раздела (например system)":"Рецепт операции (.json)";
        RecipeBrowse.Visibility=n==18?Visibility.Collapsed:Visibility.Visible;
        DestinationRow.Visibility=destination?Visibility.Visible:Visibility.Collapsed;
        Destination.Header=n==19?"Вторая рабочая область":n is 10 or 12 or 18 or 21?"Новый файл IMG":"Новая папка результата";
        Budget.Visibility=budget?Visibility.Visible:Visibility.Collapsed;
        Slot.Visibility=n==5?Visibility.Visible:Visibility.Collapsed;
        LimitsRow.Visibility=budget||n==5?Visibility.Visible:Visibility.Collapsed;
        OperationHint.Text=n switch
        {
            0=>"Распознаёт формат файла без изменения исходника.",
            1=>"Извлекает образы из поддерживаемого архива или Payload.",
            15=>"Проверяет совместимость HAL, VINTF, SELinux и других компонентов по рецепту.",
            16=>"Подготавливает рабочие области и рецепт адаптации для onyx.",
            17=>"Экспериментальная сборка по проверенному рецепту и собственному ключу. Не разрешена к прошивке.",
            18=>"Извлекает один указанный раздел из payload.bin.",
            19=>"Сравнивает метаданные двух экспортированных рабочих областей.",
            20=>"Читает поддерживаемый Ramdisk с лимитом распаковки 256 МиБ.",
            _=>"Исходный файл не заменяется. Для записи используйте новый путь результата."
        };
    }
    private async void PickDestination(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking)return;
        picking=true;RefreshButtons();
        try
        {
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder=await picker.PickSingleFolderAsync();
            if(folder==null||closed)return;
            int n=Operation.SelectedIndex;
            Destination.Text=n==19?folder.Path:Path.Combine(folder.Path,"romforge-"+Guid.NewGuid().ToString("N")[..8]+(n is 10 or 12 or 18 or 21?".img":""));
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private async void SaveReport(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking||fullReport==null)return;
        string content=fullReport;picking=true;RefreshButtons();
        try
        {
            var picker=new FileSavePicker{SuggestedFileName="RomForge-report"};
            picker.FileTypeChoices.Add("JSON",new[]{".json"});
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file=await picker.PickSaveFileAsync();
            if(file!=null&&!closed){await Windows.Storage.FileIO.WriteTextAsync(file,content);if(!closed)Status.Text="Отчёт сохранён";}
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private void RefreshButtons()
    {
        bool idle=running==null&&!picking;
        InputForm.IsEnabled=idle;RunButton.IsEnabled=idle;SaveReportButton.IsEnabled=idle&&fullReport!=null;
        CancelButton.IsEnabled=running!=null&&!running.IsCancellationRequested;Busy.IsActive=running!=null;
    }
    private void Cancel(object sender,RoutedEventArgs e)
    {if(closed||running==null)return;running.Cancel();RefreshButtons();Status.Text="Запрошена отмена…";}
    private async void Run(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking)return;
        var request=new OperationRequest(Operation.SelectedIndex,Source.Text.Trim(),Destination.Text.Trim(),Recipe.Text.Trim(),Budget.Text.Trim(),Slot.Text.Trim());
        using var cts=new CancellationTokenSource();running=cts;
        fullReport=null;RefreshButtons();
        Report.Text="";SummaryList.ItemsSource=null;TechnicalDetails.Visibility=Visibility.Collapsed;ResultMessage.Text="Обработка данных…";Status.Text="Выполняется…";
        try
        {
            // No native filesystem work on the UI thread; cancellation is cooperative.
            string result=await Task.Run(async()=>
            {
                object value=await Operations.ExecuteAsync(request,cts.Token);
                return JsonSerializer.Serialize(value,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
            },cts.Token);
            if(!closed)
            {
                fullReport=result;
                using var document=JsonDocument.Parse(result);
                var root=document.RootElement;
                SummaryList.ItemsSource=root.ValueKind==JsonValueKind.Object?root.EnumerateObject().Take(32).Select(p=>p.Name+": "+Describe(p.Value)).ToArray():new[]{Describe(root)};
                ResultMessage.Text="Обработка завершена. Полный отчёт доступен для сохранения.";
                TechnicalDetails.Visibility=Visibility.Visible;
                const int previewLimit=512*1024;
                Report.Text=result.Length<=previewLimit?result:result[..previewLimit]+"\n… (предпросмотр ограничен)";
                Status.Text="Операция завершена. Образ не разрешён к прошивке.";
            }
        }
        catch(OperationCanceledException){if(!closed){Status.Text="Отменено";ResultMessage.Text="Операция отменена.";}}
        catch(Exception error){if(!closed){Status.Text="Ошибка";ResultMessage.Text=error.Message;Report.Text=error.Message;}}
        finally
        {
            running=null;
            if(!closed)RefreshButtons();
        }
    }
    private static string Describe(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Array)return $"Элементов: {value.GetArrayLength()}";
        if(value.ValueKind==JsonValueKind.Object)return $"Полей: {value.EnumerateObject().Count()}";
        if(value.ValueKind==JsonValueKind.True)return "Да";
        if(value.ValueKind==JsonValueKind.False)return "Нет";
        string text=value.ToString();return text.Length<=240?text:text[..240]+"…";
    }
}
