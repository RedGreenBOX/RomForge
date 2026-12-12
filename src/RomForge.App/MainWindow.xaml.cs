using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using RomForge.Core;

namespace RomForge.App;
public sealed partial class MainWindow : Window
{
    private readonly UiOperation operation=new();
    private bool closed,picking;
    private ReportOutput? fullReport;
    private sealed record PreparedReport(ReportOutput Full,string[] Summary);
    private void ClearReport(){fullReport?.Dispose();fullReport=null;}
    private int previousOperation=-1;
    private bool updatingOperations,searchUpdateQueued;
    private string appliedSearchQuery="";
    private readonly Dictionary<string,TextBox> extraFields=new(StringComparer.Ordinal);
    private readonly List<(TextBox Name,TextBox Image,TextBox Hash)> replacementRows=new();
    private int SelectedKind=>Operation.SelectedItem is ComboBoxItem item&&item.Tag is int id?id:-1;
    private static readonly (int Id,int Category,string Label)[] Choices=
    [
        (0,1,"Определение формата"),(1,1,"Импорт ROM"),(2,1,"Анализ файловой системы"),
        (3,3,"Анализ Boot / Vendor Boot"),(4,3,"Анализ AVB"),(5,1,"Анализ Super (RAW)"),
        (6,2,"Экспорт рабочей области"),(7,2,"Патч рабочей области"),(8,5,"Пересборка раздела"),
        (9,5,"Сборка по рецепту портирования"),(10,5,"Нативная сборка EROFS"),(11,2,"План структуры EXT4"),
        (12,5,"Нативная сборка EXT4"),(13,3,"Анализ DTBO"),(14,4,"Свойства Android из образа"),
        (15,4,"Проверка совместимости прошивок"),(16,5,"Пример: подготовка порта onyx"),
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
    private RecipeEditorWindow? recipeEditor;
    private string activePage="operations";
    private bool navigating,ready,initialized;
    private int selectedNavigation;
    private static string ThemePath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RomForge","theme.txt");
    private static readonly Dictionary<int,string> RecipeIds=new()
    {
        [7]="workspace-patch",[8]="partition-rebuild",[9]="port-pipeline",[10]="native-erofs",[12]="native-ext4",
        [15]="firmware-compat",[16]="onyx-prepare",[17]="firmware-pipeline",[21]="super-resize",[31]="ramdisk-repack",
        [43]="fs-build",[45]="port-execute",[46]="text-patch",[47]="super-prepare",[50]="boot-repack",[53]="avb-tree",[54]="avb-sign"
    };
    public MainWindow()
    {
        StartupDiagnostics.Write("MainWindow.InitializeComponent");
        InitializeComponent();
        initialized=true;
        StartupDiagnostics.Write("MainWindow.InitializeControls");
        Category.SelectedIndex=0;
        if(Operation.Items.Count==0)PopulateOperations();
        LoadTheme();
        ready=true;Navigation.SelectedIndex=0;
        try { AppWindow.Resize(new Windows.Graphics.SizeInt32(1120,880)); }
        catch(Exception error) { StartupDiagnostics.Write("Window resize failed: "+error); }
        VersionLabel.Text="RomForge "+(typeof(MainWindow).Assembly.GetName().Version?.ToString()??"dev")+" · "+System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        AppWindow.Closing+=(_,e)=>
        {
            if(!PageBusy())return;
            e.Cancel=true;
            operation.Cancel();wizard?.RequestCancellation();tools?.RequestCancellation();pipeline?.RequestCancellation();
            NavigationStatus.Text="Дождитесь завершения отмены или закройте диалог выбора файла, затем закройте приложение.";
        };
        Closed+=(_,_)=>{closed=true;ClearReport();operation.Cancel();wizard?.Shutdown();tools?.Shutdown();pipeline?.Shutdown();recipeEditor?.Shutdown();};
    }
    internal async Task RunUiSmokeAsync()
    {
        StartupDiagnostics.Write("Testing all operation forms");
        var visited=new HashSet<int>();
        var expectedIds=Enumerable.Range(0,59).ToHashSet();
        for(int category=0;category<Category.Items.Count;category++)
        {
            Category.SelectedIndex=category;
            for(int index=0;index<Operation.Items.Count;index++)
            {
                Operation.SelectedIndex=index;
                if(!expectedIds.Contains(SelectedKind))throw new InvalidOperationException("Operation selection failed");
                visited.Add(SelectedKind);
            }
        }
        if(!visited.SetEquals(expectedIds))throw new InvalidOperationException("Missing operation forms: "+string.Join(",",expectedIds.Except(visited)));
        Navigation.SelectedIndex=1;
        if(activePage!="operations")throw new InvalidOperationException("Search test could not open tools page.");
        Category.SelectedIndex=0;
        // Verify the visible page's event-driven filtering, including a zero-result query.
        await CheckSearchAsync("__no_such_operation__",()=>Operation.Items.Count==0&&!RunButton.IsEnabled);
        await CheckSearchAsync("Super",()=>Operation.Items.Count>0&&RunButton.IsEnabled&&
            Operation.Items.OfType<ComboBoxItem>().All(item=>((string)item.Content).Contains("Super",StringComparison.OrdinalIgnoreCase)));
        await CheckSearchAsync("",()=>Operation.Items.Count==expectedIds.Count&&RunButton.IsEnabled);
        Operation.SelectedIndex=0;
        foreach(int index in new[]{0,2,3,4,1,0})
        {
            Navigation.SelectedIndex=index;
            string expected=(string)((ListViewItem)Navigation.Items[index]).Tag;
            if(activePage!=expected)throw new InvalidOperationException("Navigation failed: "+expected+" / "+NavigationStatus.Text);
        }
        StartupDiagnostics.Write("UI navigation and operation forms passed: "+visited.Count+"/59");
    }
    private async Task CheckSearchAsync(string query,Func<bool> expected)
    {
        ToolSearch.Text=query;
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        while(appliedSearchQuery!=query.Trim()||!expected())
        {
            if(closed||System.Diagnostics.Stopwatch.GetElapsedTime(started)>TimeSpan.FromSeconds(4))
                throw new InvalidOperationException($"Tool search '{query}' failed: text={ToolSearch.Text}; applied={appliedSearchQuery}; count={Operation.Items.Count}; selected={SelectedKind}; run={RunButton.IsEnabled}; page={activePage}.");
            await Task.Delay(25);
        }
        StartupDiagnostics.Write($"UI search passed: '{query}', {Operation.Items.Count} operation(s)");
    }
    private bool PageBusy()=>activePage switch
    {
        "operations"=>operation.IsRunning||picking,"projects"=>wizard?.IsBusy==true,"images"=>tools?.IsBusy==true,
        "pipeline"=>pipeline?.IsBusy==true,"recipe"=>recipeEditor?.IsBusy==true,_=>false
    };
    private void Navigate(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||navigating||Navigation.SelectedItem is not ListViewItem item||item.Tag is not string tag)return;
        if(tag==activePage)return;
        if(PageBusy()||recipeEditor!=null)
        {
            NavigationStatus.Text="Завершите или отмените текущую операцию.";
            navigating=true;try{Navigation.SelectedIndex=selectedNavigation;}finally{navigating=false;}return;
        }
        try
        {
            FrameworkElement? page=tag switch
            {
                "projects"=>wizard??=new ProjectWindow(this),"images"=>tools??=new ToolsWindow(this),
                "pipeline"=>pipeline??=new PipelineWindow(this),_=>null
            };
            ShowPage(tag,page);
            selectedNavigation=Navigation.SelectedIndex;NavigationStatus.Text="";
        }
        catch(Exception error)
        {
            NavigationStatus.Text=error.Message;
            navigating=true;try{Navigation.SelectedIndex=selectedNavigation;}finally{navigating=false;}
        }
    }
    private void ShowPage(string tag,FrameworkElement? page)
    {
        if(activePage=="images"&&tag!="images")
        {
            if(tools?.IsBusy==true)throw new InvalidOperationException("Сначала завершите операцию с образом.");
            tools?.ReleaseImage();
        }
        PageHost.Children.Clear();
        if(page!=null)PageHost.Children.Add(page);
        PageHost.Visibility=page==null?Visibility.Collapsed:Visibility.Visible;
        OperationsPage.Visibility=OperationFooter.Visibility=tag=="operations"?Visibility.Visible:Visibility.Collapsed;
        SettingsPage.Visibility=tag=="settings"?Visibility.Visible:Visibility.Collapsed;
        activePage=tag;
        if(tag=="operations")QueueSearchUpdate();
    }
    private void LoadTheme()
    {
        int index=0;
        try
        {
            // Theme is a single digit; never load an unbounded local file at startup.
            using var file=new FileStream(ThemePath,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length<=16)
            {
                using var reader=new StreamReader(file);
                if(int.TryParse(reader.ReadToEnd(),out int value)&&value is >=0 and <=2)index=value;
            }
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
        ThemeChoice.SelectedIndex=index;
        ApplyTheme(index);
    }
    private void ApplyTheme(int index)=>Shell.RequestedTheme=index switch{1=>ElementTheme.Light,2=>ElementTheme.Dark,_=>ElementTheme.Default};
    private void ChangeTheme(object sender,SelectionChangedEventArgs e)
    {
        if(!ready||ThemeChoice.SelectedIndex<0)return;
        int index=ThemeChoice.SelectedIndex;ApplyTheme(index);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemePath)!);
            File.WriteAllText(ThemePath,index.ToString(CultureInfo.InvariantCulture));
            NavigationStatus.Text="Тема сохранена.";
        }
        catch(Exception error){NavigationStatus.Text="Тема применена, но не сохранена: "+error.Message;}
    }
    private async void PickSource(object sender,RoutedEventArgs e)=>await PickFileAsync(Source,false);
    private async void PickRecipe(object sender,RoutedEventArgs e)=>await PickFileAsync(Recipe,SelectedKind!=17);
    private async Task PickFileAsync(Microsoft.UI.Xaml.Controls.TextBox target,bool json)
    {
        if(closed||operation.IsRunning||picking)return;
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
        if(closed||operation.IsRunning||picking)return;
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
        if(initialized)PopulateOperations();
    }
    private void ToolSearchPropertyChanged(DependencyObject sender,DependencyProperty property)
    {
        QueueSearchUpdate();
    }
    private void QueueSearchUpdate()
    {
        // Observe the Text dependency property rather than relying on TextChanged
        // delivery from the control template. Defer visual-tree changes to the dispatcher.
        if(!initialized||closed||searchUpdateQueued)return;
        searchUpdateQueued=true;
        if(!DispatcherQueue.TryEnqueue(()=>
        {
            searchUpdateQueued=false;
            if(!closed&&!operation.IsRunning&&!picking&&appliedSearchQuery!=ToolSearch.Text.Trim())
                PopulateOperations();
        }))searchUpdateQueued=false;
    }
    private void PopulateOperations()
    {
        int old=SelectedKind, category=Category.SelectedIndex;
        string query=ToolSearch.Text.Trim();
        updatingOperations=true;
        try
        {
            Operation.Items.Clear();
            int selected=0;
            void Add(int id,int group,string label)
            {
                if(category>0&&group!=category)return;
                if(query.Length!=0&&!label.Contains(query,StringComparison.OrdinalIgnoreCase))return;
                if(id==old)selected=Operation.Items.Count;
                Operation.Items.Add(new ComboBoxItem{Content=label,Tag=id});
            }
            foreach(var choice in Choices)Add(choice.Id,choice.Category,choice.Label);
            foreach(var choice in AdvancedOperations.Choices)Add(choice.Id,choice.Category,choice.Label);
            Operation.SelectedIndex=Operation.Items.Count==0?-1:selected;
        }
        finally{updatingOperations=false;}
        appliedSearchQuery=query;
        UpdateOperation();
    }
    private void OperationChanged(object sender,SelectionChangedEventArgs e)
    {
        if(initialized&&!updatingOperations)UpdateOperation();
    }
    private void UpdateOperation()
    {
        int n=SelectedKind;
        if(AdvancedFields==null||SourceRow==null||EditRecipeButton==null)return;
        if(n<0)
        {
            previousOperation=-1;
            ClearReport();Report.Text="";SummaryList.Children.Clear();
            TechnicalDetails.Visibility=Visibility.Collapsed;SaveReportButton.IsEnabled=false;
            ResultMessage.Text="Выберите инструмент.";
            SourceRow.Visibility=RecipeRow.Visibility=DestinationRow.Visibility=LimitsRow.Visibility=
                AdvancedFields.Visibility=EditRecipeButton.Visibility=Visibility.Collapsed;
            OperationHint.Text="Ничего не найдено. Измените запрос или выберите другую категорию.";
            RunButton.IsEnabled=false;return;
        }
        RunButton.IsEnabled=!operation.IsRunning&&!picking;
        EditRecipeButton.Visibility=RecipeIds.ContainsKey(n)?Visibility.Visible:Visibility.Collapsed;
        bool changed=previousOperation!=n;
        if(changed)
        {
            Source.Text="";Recipe.Text="";Destination.Text="";previousOperation=n;
            ClearReport();Report.Text="";SummaryList.Children.Clear();
            TechnicalDetails.Visibility=Visibility.Collapsed;SaveReportButton.IsEnabled=false;
            ResultMessage.Text="Здесь появятся результаты обработки.";Status.Text="Готово к работе";
        }
        bool advanced=n>=32;
        SourceRow.Visibility=advanced?Visibility.Collapsed:Visibility.Visible;
        AdvancedFields.Visibility=advanced?Visibility.Visible:Visibility.Collapsed;
        if(advanced)
        {
            RecipeRow.Visibility=DestinationRow.Visibility=LimitsRow.Visibility=Visibility.Collapsed;
            OperationHint.Text=n==51?"Восстанавливает содержимое и ссылки; Windows может потребовать режим разработчика для символических ссылок. Android-метаданные не применяются.":"Заполните параметры операции. Исходные образы не заменяются.";
            if(changed)BuildAdvancedFields(n);
            return;
        }
        AdvancedFields.Children.Clear();extraFields.Clear();replacementRows.Clear();
        bool folder=n is 7 or 8 or 10 or 11 or 12 or 19 or 28 or 29;
        bool recipe=n is 7 or 8 or 9 or 10 or 12 or 17 or 18 or 21 or 29 or 30 or 31;
        bool destination=n is 1 or 6 or 7 or 8 or 9 or 10 or 12 or 16 or 17 or 18 or 19 or 21 or 28 or 29 or 30 or 31;
        bool budget=n is 1 or 5 or 6 or 11 or 18 or 28 or 30;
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
            16=>"Специализированный пример для onyx. Для других устройств используйте универсальный мастер.",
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
    private void EditRecipe(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||!RecipeIds.TryGetValue(SelectedKind,out string? id))return;
        if(recipeEditor!=null)return;
        int kind=SelectedKind;
        TextBox target=kind>=32?extraFields["recipe"]:kind is 15 or 16 or 17?Source:Recipe;
        try
        {
            recipeEditor=new RecipeEditorWindow(this,id,target.Text.Trim(),path=>
            {if(!closed&&SelectedKind==kind&&!operation.IsRunning){target.Text=path;Status.Text="Рецепт сохранён: "+path;}},ReturnFromRecipe);
            ShowPage("recipe",recipeEditor);Navigation.IsEnabled=false;
        }
        catch(Exception error){recipeEditor=null;Status.Text=error.Message;}
    }
    private void ReturnFromRecipe()
    {
        if(closed)return;
        recipeEditor?.Shutdown();recipeEditor=null;
        ShowPage("operations",null);Navigation.IsEnabled=true;NavigationStatus.Text="";
    }
    private void BuildAdvancedFields(int kind)
    {
        AdvancedFields.Children.Clear();extraFields.Clear();replacementRows.Clear();
        var choice=AdvancedOperations.Choices.Single(c=>c.Id==kind);
        foreach(var field in choice.Fields)
        {
            if(field.Kind=="replacements")
            {
                var rows=new StackPanel{Spacing=8};
                AdvancedFields.Children.Add(new TextBlock{Text=field.Label,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
                AdvancedFields.Children.Add(rows);
                var add=new Button{Content="Добавить раздел"};
                add.Click+=(_,_)=>{if(replacementRows.Count<128)AddReplacement(rows);};
                AdvancedFields.Children.Add(add);AddReplacement(rows);continue;
            }
            var box=new TextBox{Header=field.Label,Text=field.Default,HorizontalAlignment=HorizontalAlignment.Stretch};
            extraFields.Add(field.Key,box);
            bool multi=field.Kind is "lines" or "files" or "folders";
            if(multi){box.AcceptsReturn=true;box.TextWrapping=TextWrapping.Wrap;box.MinHeight=80;box.MaxHeight=160;}
            if(field.Kind is "text" or "lines"){AdvancedFields.Children.Add(box);continue;}
            AdvancedFields.Children.Add(BrowseRow(box,field.Kind));
        }
    }
    private Grid BrowseRow(TextBox box,string type)
    {
        var row=new Grid{ColumnSpacing=8};
        row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        row.Children.Add(box);
        var browse=new Button{Content=type is "files" or "folders"?"Добавить…":"Обзор…",VerticalAlignment=VerticalAlignment.Bottom};
        browse.Click+=async(_,_)=>await PickAdvanced(box,type);
        Grid.SetColumn(browse,1);row.Children.Add(browse);return row;
    }
    private void AddReplacement(StackPanel rows)
    {
        var name=new TextBox{Header="Имя раздела"};
        var image=new TextBox{Header="Образ замены"};
        var hash=new TextBox{Header="Ожидаемый SHA-256"};
        var fields=new StackPanel{Spacing=6};
        fields.Children.Add(name);fields.Children.Add(BrowseRow(image,"file"));fields.Children.Add(hash);
        var row=(name,image,hash);replacementRows.Add(row);
        var remove=new Button{Content="Удалить раздел"};
        remove.Click+=(_,_)=>{replacementRows.Remove(row);rows.Children.Remove(fields);};
        fields.Children.Add(remove);rows.Children.Add(fields);
    }
    private async Task PickAdvanced(TextBox box,string type)
    {
        if(closed||operation.IsRunning||picking)return;
        picking=true;RefreshButtons();
        try
        {
            var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);
            if(type is "folder" or "folders" or "output-folder" or "output-file")
            {
                var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,hwnd);
                var folder=await picker.PickSingleFolderAsync();
                if(folder==null||closed)return;
                string path=folder.Path;
                if(type.StartsWith("output-",StringComparison.Ordinal))path=Path.Combine(path,"romforge-"+Guid.NewGuid().ToString("N")[..8]+(type=="output-file"?".img":""));
                box.Text=type=="folders"&&box.Text.Trim().Length>0?box.Text.TrimEnd()+"\n"+path:path;
            }
            else
            {
                var picker=new FileOpenPicker();picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,hwnd);
                if(type=="files")
                {
                    var files=await picker.PickMultipleFilesAsync();
                    if(!closed&&files.Count>0)box.Text=string.Join("\n",new[]{box.Text.Trim()}.Concat(files.Select(f=>f.Path)).Where(p=>p.Length>0));
                }
                else
                {
                    var file=await picker.PickSingleFileAsync();
                    if(file!=null&&!closed)box.Text=file.Path;
                }
            }
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private async void PickDestination(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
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
        if(closed||operation.IsRunning||picking||fullReport==null)return;
        ReportOutput content=fullReport;picking=true;RefreshButtons();
        try
        {
            var picker=new FileSavePicker{SuggestedFileName="RomForge-report"};
            picker.FileTypeChoices.Add("JSON",new[]{".json"});
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file=await picker.PickSaveFileAsync();
            if(file!=null&&!closed){if(string.IsNullOrEmpty(file.Path))throw new IOException("Для сохранения отчёта выберите локальный файл.");await content.SaveAsync(file.Path);if(!closed)Status.Text="Отчёт сохранён";}
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private void RefreshButtons()
    {
        bool idle=!operation.IsRunning&&!picking;
        InputForm.IsEnabled=idle;RunButton.IsEnabled=idle&&SelectedKind>=0;SaveReportButton.IsEnabled=idle&&fullReport!=null;
        CancelButton.IsEnabled=operation.CanCancel;Busy.IsActive=operation.IsRunning;
        if(idle&&appliedSearchQuery!=ToolSearch.Text.Trim())QueueSearchUpdate();
    }
    private void Cancel(object sender,RoutedEventArgs e)
    {if(closed||!operation.IsRunning)return;operation.Cancel();RefreshButtons();Status.Text="Запрошена отмена…";}
    private async void Run(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
        int kind=SelectedKind;
        if(kind<0)return;
        var fields=extraFields.ToDictionary(x=>x.Key,x=>x.Value.Text,StringComparer.Ordinal);
        if(kind==42)fields["replacements"]=string.Join("\n",replacementRows.Select(r=>r.Name.Text.Trim()+"\t"+r.Image.Text.Trim()+"\t"+r.Hash.Text.Trim()));
        var request=new OperationRequest(kind,Source.Text.Trim(),Destination.Text.Trim(),Recipe.Text.Trim(),Budget.Text.Trim(),Slot.Text.Trim());
        using var cts=operation.Begin();
        ClearReport();RefreshButtons();
        Report.Text="";SummaryList.Children.Clear();TechnicalDetails.Visibility=Visibility.Collapsed;ResultMessage.Text="Обработка данных…";Status.Text="Выполняется…";
        try
        {
            // No native filesystem work on the UI thread; cancellation is cooperative.
            PreparedReport result=await cts.RunAsync(async token=>
            {
                object value=kind>=32?await AdvancedOperations.ExecuteAsync(kind,fields,token):await Operations.ExecuteAsync(request,token);
                token.ThrowIfCancellationRequested();
                var report=await ReportOutput.CreateAsync(value,token);
                try
                {
                    if(report.Truncated)return new PreparedReport(report,new[]{
                        $"Полный JSON: {report.Bytes:N0} байт",
                        "Отчёт большой; показан ограниченный предпросмотр."});
                    using var document=JsonDocument.Parse(report.Preview);
                    var root=document.RootElement;
                    string[] summary=root.ValueKind==JsonValueKind.Object?root.EnumerateObject().Take(32).Select(p=>p.Name+": "+Describe(p.Value)).ToArray():new[]{Describe(root)};
                    return new PreparedReport(report,summary);
                }
                catch{report.Dispose();throw;}
            });
            if(!closed)
            {
                fullReport=result.Full;
                foreach(string summary in result.Summary)
                    SummaryList.Children.Add(new TextBlock{Text=summary,TextWrapping=TextWrapping.Wrap});
                ResultMessage.Text="Обработка завершена. Полный отчёт доступен для сохранения.";
                TechnicalDetails.Visibility=Visibility.Visible;
                Report.Text=result.Full.Preview;
                Status.Text="Операция завершена. Образ не разрешён к прошивке.";
            }
            else result.Full.Dispose();
        }
        catch(OperationCanceledException){if(!closed){Status.Text="Отменено";ResultMessage.Text="Операция отменена.";}}
        catch(Exception error){if(!closed){Status.Text="Ошибка";ResultMessage.Text=error.Message;Report.Text=error.Message;}}
        finally
        {
            cts.Dispose();
            if(!closed)RefreshButtons();
        }
    }
    private static string Describe(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Array)return $"Элементов: {value.GetArrayLength()}";
        if(value.ValueKind==JsonValueKind.Object)return $"Полей: {value.EnumerateObject().Count()}";
        if(value.ValueKind==JsonValueKind.True)return "Да";
        if(value.ValueKind==JsonValueKind.False)return "Нет";
        if(value.ValueKind==JsonValueKind.String)
        {
            string text=value.GetString()??"";
            return text.Length<=240?text:text[..240]+"…";
        }
        return value.ToString();
    }
}
