using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using System.Globalization;
using RomForge.Core;
namespace RomForge.App;

/// <summary>Native editor for tool registry and explicit multi-partition pipeline drafts.</summary>
public sealed class PipelineWindow : UserControl
{
    private readonly StackPanel form=new(){Spacing=12};
    private StackPanel section=null!;
    private readonly ScrollViewer scroll;
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBox report=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.NoWrap,MinHeight=180,MaxHeight=320};
    private readonly Button cancel=new(){Content="Отмена",IsEnabled=false};
    private readonly Dictionary<string,(TextBox Path,TextBox Hash)> tools=new(StringComparer.Ordinal);
    private readonly List<PipelineJobDraft> jobs=new();
    private readonly ListView list=new(){SelectionMode=ListViewSelectionMode.Single,MaxHeight=180,DisplayMemberPath="Partition"};
    private readonly TextBox registryPath,super,slot,superLimit,reserve,total,partition,workspace,mount,contentLimit,imageLimit,patch,output,recipePath;
    private readonly CheckBox parallelPartitions=new(){Content="Параллельная сборка (до 2 нативных разделов, повышенная нагрузка)"};
    private readonly CheckBox metadataChecksums=new(){Content="EXT4: CRC32C metadata_csum"};
    private readonly CheckBox wideDescriptors=new(){Content="EXT4: 64-byte group descriptors"};
    private readonly CheckBox sparseFiles=new(){Content="EXT4: omit all-zero file blocks"};
    private readonly CheckBox inlineTails=new(){Content="EROFS: flat inline tails"};
    private readonly CheckBox compactIndexes=new(){Content="EROFS: compact LZ4 indexes"};
    private readonly ComboBox backend=new(){ItemsSource=new[]{"native-erofs","native-ext4","external"},SelectedIndex=0,Header="Сборщик"};
    private readonly ComboBox format=new(){ItemsSource=new[]{"erofs","ext4"},SelectedIndex=0,Header="Формат"};
    private readonly ComboBox compression=new(){ItemsSource=new[]{"none","lz4","lz4hc"},SelectedIndex=1,Header="Сжатие"};
    private readonly UiOperation operation=new();private bool closed,picking;

    private readonly Window owner;
    internal bool IsBusy=>operation.IsRunning||picking;
    internal void RequestCancellation()=>operation.Cancel();
    internal void Shutdown(){closed=true;RequestCancellation();}
    public PipelineWindow(Window owner)
    {
        this.owner=owner;
        HorizontalContentAlignment=HorizontalAlignment.Stretch;VerticalContentAlignment=VerticalAlignment.Stretch;
        
        var root=new Grid{Padding=new Thickness(20),RowSpacing=10};
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        root.Children.Add(new TextBlock{Text="Сборка образов",FontSize=28,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        scroll=new ScrollViewer{Content=form,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};Grid.SetRow(scroll,1);root.Children.Add(scroll);
        var bottom=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12};
        bottom.Children.Add(cancel);bottom.Children.Add(status);Grid.SetRow(bottom,2);root.Children.Add(bottom);
        Content=root;cancel.Click+=(_,_)=>{if(!operation.IsRunning)return;cancel.IsEnabled=false;status.Text="Запрошена отмена…";operation.Cancel();};
        Section("Внешние инструменты (необязательно)",false);
        foreach(string id in new[]{"mkfs.erofs","mke2fs","e2fsdroid"})
        {
            var exe=Field(id+" — абсолютный путь EXE");var hash=Field("Ожидаемый SHA-256 (из доверенного источника)");
            tools.Add(id,(exe,hash));AsyncButton("Выбрать "+id,()=>Pick(exe,false));
        }
        registryPath=Field("Путь JSON-реестра");
        AsyncButton("Загрузить реестр",LoadRegistry);
        AsyncButton("Проверить SHA-256",()=>{var registry=Registry();return Run(t=>Task.FromResult(registry.Verify(t)),Show);});
        AsyncButton("Сохранить новый реестр",SaveRegistry);
        Section("1. Исходный образ",true);
        super=Field("RAW Super");AsyncButton("Выбрать Super",()=>Pick(super,false));
        slot=Field("Слот","0");superLimit=Field("Лимит Super, ГиБ","32");reserve=Field("Резерв, МиБ","1024");
        total=Field("Суммарный лимит содержимого, ГиБ","32");
        section.Children.Add(parallelPartitions);
        Section("2. Разделы для пересборки",true);
        partition=Field("Точное имя раздела (например system_a)");
        workspace=Field("Папка рабочей области");AsyncButton("Выбрать workspace",()=>Pick(workspace,true));
        mount=Field("Точка монтирования","/system");section.Children.Add(backend);section.Children.Add(format);section.Children.Add(compression);
        var options=new StackPanel{Spacing=6};
        options.Children.Add(metadataChecksums);options.Children.Add(wideDescriptors);options.Children.Add(sparseFiles);options.Children.Add(compactIndexes);options.Children.Add(inlineTails);
        section.Children.Add(new Expander{Header="Параметры файловой системы",Content=options,HorizontalAlignment=HorizontalAlignment.Stretch});
        contentLimit=Field("Лимит содержимого, ГиБ","8");imageLimit=Field("Лимит образа, МиБ","4096");
        patch=Field("Необязательный JSON-рецепт workspace-patch");
        Button("Добавить раздел",()=>Try(AddJob));section.Children.Add(list);
        Button("Удалить выбранный раздел",()=>Try(()=>{if(list.SelectedItem is PipelineJobDraft j){jobs.Remove(j);RefreshJobs();}}));
        Section("3. Результат",true);
        recipePath=Field("Новый JSON-файл Pipeline-рецепта");
        output=Field("Новая выходная папка");AsyncButton("Выбрать папку результата",()=>Pick(output,true,true));
        AsyncButton("Сформировать предпросмотр",()=>Generate(false,false));
        AsyncButton("Сохранить новый рецепт",()=>Generate(true,false));
        AsyncButton("Собрать экспериментальный Super",()=>Generate(false,true));
        section.Children.Add(new Expander{Header="Технический отчёт",Content=report,HorizontalAlignment=HorizontalAlignment.Stretch});status.Text="Выберите исходный Super и добавьте разделы. Внешние инструменты нужны только для внешнего сборщика.";
    }
    private void SetFormEnabled(bool enabled)
    {
        scroll.IsEnabled=enabled;
    }
    private void Section(string title,bool expanded)
    {
        section=new StackPanel{Spacing=8,Padding=new Thickness(4)};
        form.Children.Add(new Expander{Header=title,Content=section,IsExpanded=expanded,HorizontalAlignment=HorizontalAlignment.Stretch});
    }
    private TextBox Field(string header,string value="")
    {var t=new TextBox{Header=header,Text=value};section.Children.Add(t);return t;}
    private void Button(string label,Action action)
    {var b=new Button{Content=label};b.Click+=(_,_)=>{if(!operation.IsRunning&&!picking)action();};section.Children.Add(b);}
    private void AsyncButton(string label,Func<Task> action)
    {
        var b=new Button{Content=label};
        if(label=="Собрать экспериментальный Super")UiResources.ApplyStyle(b,"AccentButtonStyle");
        b.Click+=async(_,_)=>
        {
            if(closed||operation.IsRunning||picking)return;
            try{await action();}catch(Exception e){if(!closed)status.Text=e.Message;}
        };
        section.Children.Add(b);
    }
    private static string Absolute(TextBox box)
    {
        string s=box.Text.Trim();if(!Path.IsPathFullyQualified(s))throw new ArgumentException("Укажите абсолютный путь: "+box.Header);
        return Path.GetFullPath(s);
    }
    private static long Units(TextBox box,long unit)
    {
        if(!long.TryParse(box.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out long n)||n<0)
            throw new ArgumentException("Некорректный лимит: "+box.Header);
        return checked(n*unit);
    }
    private ToolRegistry Registry()=>ToolRegistry.Validate(new(1,tools.Where(x=>x.Value.Path.Text.Trim().Length!=0||x.Value.Hash.Text.Trim().Length!=0)
        .Select(x=>new RegisteredTool(x.Key,new(Absolute(x.Value.Path),x.Value.Hash.Text.Trim()))).ToArray()));
    private async Task LoadRegistry()
    {
        string path=Absolute(registryPath);
        await RunWork(t=>Task.FromResult(ToolRegistry.ReadFile(path)),r=>
        {
            if(r.Tools.Any(t=>!tools.ContainsKey(t.Id)))throw new InvalidDataException("Неизвестный инструмент в реестре.");
            foreach(var p in tools.Values){p.Path.Text="";p.Hash.Text="";}
            foreach(var t in r.Tools){tools[t.Id].Path.Text=t.Spec.Executable;tools[t.Id].Hash.Text=t.Spec.Sha256;}
        },"Реестр загружен; проверьте SHA-256.");
    }
    private async Task SaveRegistry()
    {
        var registry=Registry();string path=Absolute(registryPath);
        await RunWork(t=>{t.ThrowIfCancellationRequested();registry.SaveNew(path);return Task.FromResult(true);},_=>{},"Реестр сохранён");
    }
    private void AddJob()
    {
        string name=partition.Text.Trim();
        if(jobs.Count>=32||jobs.Any(x=>x.Partition==name)||name.Length==0)throw new ArgumentException("Проверьте имя и количество разделов.");
        jobs.Add(new(name,Absolute(workspace),(string)format.SelectedItem,mount.Text.Trim(),Units(contentLimit,1L<<30),
            Units(imageLimit,1L<<20),(string)compression.SelectedItem,string.IsNullOrWhiteSpace(patch.Text)?null:Absolute(patch),(string)backend.SelectedItem,0,metadataChecksums.IsChecked==true,wideDescriptors.IsChecked==true,sparseFiles.IsChecked==true,compactIndexes.IsChecked==true,inlineTails.IsChecked==true));
        RefreshJobs();status.Text="Раздел добавлен. Для изменения удалите его и добавьте снова.";
    }
    private void RefreshJobs()=>list.ItemsSource=jobs.ToArray();
    private void Try(Action action){try{action();}catch(Exception e){status.Text=e.Message;}}
    private async Task Pick(TextBox target,bool folder,bool newOutput=false)
    {
        picking=true;SetFormEnabled(false);
        try
        {
            var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(owner);
            if(folder)
            {
                var p=new FolderPicker();p.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(p,hwnd);
                var item=await p.PickSingleFolderAsync();if(!closed&&item!=null)target.Text=newOutput?Path.Combine(item.Path,"RomForge-"+Guid.NewGuid().ToString("N")[..8]):item.Path;
            }
            else
            {
                var p=new FileOpenPicker();p.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(p,hwnd);
                var item=await p.PickSingleFileAsync();if(!closed&&item!=null)target.Text=item.Path;
            }
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{picking=false;if(!closed)SetFormEnabled(true);}
    }
    private void Show(string value)=>report.Text=value;
    private Task Run<T>(Func<CancellationToken,Task<T>> action,Action<string> display)
        =>RunWork(async t=>ReportOutput.PreviewOnly((await action(t))!,t),display,"Готово. Не для прошивки.");
    private async Task RunWork<T>(Func<CancellationToken,Task<T>> action,Action<T> display,string completed)
    {
        if(closed||operation.IsRunning||picking)return;
        using var cts=operation.Begin();SetFormEnabled(false);cancel.IsEnabled=true;
        status.Text="Выполняется…";
        try{var value=await cts.RunAsync(action);if(!closed){display(value);status.Text=completed;}}
        catch(OperationCanceledException){if(!closed)status.Text="Отменено";}
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{cts.Dispose();if(!closed){SetFormEnabled(true);cancel.IsEnabled=false;}}
    }
    private async Task Generate(bool save,bool execute)
    {
        try
        {
            if(!uint.TryParse(slot.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out uint n))throw new ArgumentException("Некорректный слот.");
            var registry=Registry();
            var draft=new PipelineDraft(Absolute(super),n,Units(superLimit,1L<<30),(ulong)Units(reserve,1L<<20),
                Units(total,1L<<30),jobs.ToArray(),parallelPartitions.IsChecked==true?2:1);
            string? destination=save?Absolute(recipePath):execute?Absolute(output):null;
            if(execute)
            {
                var dialog=new ContentDialog{Title="Экспериментальная сборка",Content="Собрать новый Super из выбранных рабочих областей? Результат не разрешён к прошивке.",PrimaryButtonText="Собрать",CloseButtonText="Отмена",XamlRoot=form.XamlRoot};
                picking=true;SetFormEnabled(false);
                try{if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed)return;}
                finally{picking=false;if(!closed)SetFormEnabled(true);}
            }
            await Run<object>(async t=>
            {
                var preview=PipelineRecipeGenerator.Generate(draft,registry,t);
                if(save){t.ThrowIfCancellationRequested();PipelineRecipeGenerator.SaveRecipe(destination!,preview);}
                if(execute)return await PortPipelineExecutor.RunAsync(draft.SourceSuper,destination!,preview.Recipe,t);
                return preview;
            },Show);
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
    }
}
