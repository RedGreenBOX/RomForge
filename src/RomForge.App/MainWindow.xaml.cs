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
    private bool updatingOperations;
    private int SelectedKind=>Operation.SelectedItem is ComboBoxItem item&&item.Tag is int id?id:-1;
    private static readonly (int Id,int Category,string Label)[] Choices=
    [
        (0,1,"Определение формата"),(1,1,"Импорт ROM"),(2,1,"Анализ файловой системы"),
        (3,3,"Анализ Boot / Vendor Boot"),(4,3,"Анализ AVB"),(5,1,"Анализ Super (RAW)"),
        (6,2,"Экспорт рабочей области"),(7,2,"Патч рабочей области"),(8,5,"Пересборка раздела"),
        (9,5,"Сборка по рецепту портирования"),(10,5,"Нативная сборка EROFS"),(11,2,"План структуры EXT4"),
        (12,5,"Нативная сборка EXT4"),(13,3,"Анализ DTBO"),(14,4,"Свойства Android из образа"),
        (15,4,"Проверка совместимости прошивок"),(16,5,"Подготовка порта POCO F7"),
        (17,5,"Сборка комплекта прошивки"),(18,1,"Извлечение раздела из Payload"),
        (19,2,"Сравнение рабочих областей"),(20,3,"Анализ Ramdisk"),(21,5,"Пересборка разметки Super"),
        (22,4,"Анализ Fstab"),(23,4,"Анализ build.prop"),(24,4,"Конфигурация ядра"),
        (25,4,"Анализ VINTF"),(26,4,"Анализ ELF"),(27,4,"Контексты SELinux"),
        (28,2,"Восстановление дерева файлов"),(29,2,"Экспорт Android-метаданных"),
        (30,3,"Извлечение секции Boot"),(31,3,"Редактирование Ramdisk")
    ];
    private ProjectWindow? wizard;
    private ToolsWindow? tools;
    private PipelineWindow? pipeline;
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1120,880));
        Category.SelectedIndex=0;
        if(Operation.Items.Count==0)PopulateOperations();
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
    private async void PickRecipe(object sender,RoutedEventArgs e)=>await PickFileAsync(Recipe,SelectedKind!=17);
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
    private void CategoryChanged(object sender,SelectionChangedEventArgs e)
    {
        if(Operation!=null&&OperationHint!=null&&Slot!=null)PopulateOperations();
    }
    private void PopulateOperations()
    {
        int old=SelectedKind, category=Category.SelectedIndex;
        updatingOperations=true;
        try
        {
            Operation.Items.Clear();
            foreach(var choice in Choices.Where(c=>category<=0||c.Category==category))
                Operation.Items.Add(new ComboBoxItem{Content=choice.Label,Tag=choice.Id});
            int selected=0;
            for(int i=0;i<Operation.Items.Count;i++)
                if(Operation.Items[i] is ComboBoxItem item&&item.Tag is int id&&id==old){selected=i;break;}
            Operation.SelectedIndex=selected;
        }
        finally{updatingOperations=false;}
        UpdateOperation();
    }
    private void OperationChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!updatingOperations&&OperationHint!=null&&DestinationRow!=null&&Slot!=null)UpdateOperation();
    }
    private void UpdateOperation()
    {
        int n=SelectedKind;
        if(n<0)return;
        if(previousOperation!=n)
        {
            Source.Text="";Recipe.Text="";Destination.Text="";previousOperation=n;
            fullReport=null;Report.Text="";SummaryList.ItemsSource=null;
            TechnicalDetails.Visibility=Visibility.Collapsed;SaveReportButton.IsEnabled=false;
            ResultMessage.Text="Здесь появятся результаты обработки.";Status.Text="Готово к работе";
        }
        bool folder=n is 7 or 8 or 10 or 11 or 12 or 19 or 28 or 29;
        bool recipe=n is 7 or 8 or 9 or 10 or 12 or 17 or 18 or 21 or 29 or 30 or 31;
        bool destination=n is 1 or 6 or 7 or 8 or 9 or 10 or 12 or 16 or 17 or 18 or 19 or 21 or 28 or 29 or 30 or 31;
        bool budget=n is 1 or 6 or 11 or 18 or 28 or 30;
        Source.Header=folder?"Исходная рабочая область":n is 15 or 16 or 17?"Файл рецепта (.json)":"Исходный файл";
        Source.PlaceholderText=folder?"Выберите папку":"Выберите файл";
        SourceFileButton.Visibility=folder?Visibility.Collapsed:Visibility.Visible;
        SourceFolderButton.Visibility=folder?Visibility.Visible:Visibility.Collapsed;
        RecipeRow.Visibility=recipe?Visibility.Visible:Visibility.Collapsed;
        Recipe.Header=n switch {17=>"Закрытый RSA-ключ PEM",18=>"Имя раздела (например system)",29=>"Точка монтирования (например /system)",30=>"Название секции Boot",_=>"Рецепт операции (.json)"};
        if(n==29&&string.IsNullOrEmpty(Recipe.Text))Recipe.Text="/system";
        RecipeBrowse.Visibility=n is 18 or 29 or 30?Visibility.Collapsed:Visibility.Visible;
        DestinationRow.Visibility=destination?Visibility.Visible:Visibility.Collapsed;
        Destination.Header=n==19?"Вторая рабочая область":n is 10 or 12 or 18 or 21?"Новый файл IMG":n is 30 or 31?"Новый файл результата":"Новая папка результата";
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
            22=>"Показывает точки монтирования и параметры Android Fstab.",
            23=>"Читает свойства Android из текстового build.prop.",
            24=>"Читает параметры конфигурации ядра.",
            25=>"Читает декларации HAL из XML VINTF.",
            26=>"Анализирует ELF-библиотеку и её зависимости.",
            27=>"Читает текстовый file_contexts; не проверяет скомпилированную политику.",
            28=>"Восстанавливает поддерживаемые файлы из рабочей области в новую папку.",
            29=>"Создаёт представимые Android fs_config и file_contexts.",
            30=>"Копирует выбранную секцию Boot в новый файл.",
            31=>"Создаёт копию Ramdisk с изменениями из явного рецепта.",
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
            int n=SelectedKind;
            Destination.Text=n==19?folder.Path:Path.Combine(folder.Path,"romforge-"+Guid.NewGuid().ToString("N")[..8]+(n is 10 or 12 or 18 or 21?".img":n is 30 or 31?".bin":""));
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
        var request=new OperationRequest(SelectedKind,Source.Text.Trim(),Destination.Text.Trim(),Recipe.Text.Trim(),Budget.Text.Trim(),Slot.Text.Trim());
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
