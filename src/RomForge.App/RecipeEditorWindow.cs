using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using RomForge.Core;
namespace RomForge.App;

internal sealed class RecipeEditorWindow : UserControl
{
    private sealed record Editor(FrameworkElement View,Func<JsonNode?> Read);
    private readonly ComboBox templates=new(){Header="Тип рецепта",HorizontalAlignment=HorizontalAlignment.Stretch};
    private readonly StackPanel form=new(){Spacing=12};
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly Button save=new(){Content="Сохранить и использовать"};
    private readonly TextBox outputName=new(){Header="Имя нового файла рецепта"};
    private readonly ScrollViewer scroll;
    private readonly string? original;
    private readonly Action<string> completed;
    private readonly RecipeDefinition definition;
    private Editor? editor;
    private bool busy,closed;
    private readonly UiOperation operation=new();
    private int controls;
    private const int MaxControls=4096;
    private readonly Window owner;
    private readonly Action returnToOperations;
    internal bool IsBusy=>busy;
    internal void Shutdown(){closed=true;operation.Cancel();}
    public RecipeEditorWindow(Window owner,string id,string? path,Action<string> saved,Action returnToOperations)
    {
        this.owner=owner;this.returnToOperations=returnToOperations;
        HorizontalContentAlignment=HorizontalAlignment.Stretch;VerticalContentAlignment=VerticalAlignment.Stretch;
        definition=RecipeEditorCatalog.For(id);original=path;completed=saved;
        var root=new Grid{Padding=new Thickness(22),RowSpacing=12};
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var top=new StackPanel{Spacing=8};
        top.Children.Add(new TextBlock{Text="Редактор рецептов",FontSize=28,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
        top.Children.Add(new TextBlock{Text="Измените нужные параметры. Исходный файл останется без изменений.",TextWrapping=TextWrapping.Wrap});
        foreach(var d in RecipeEditorCatalog.All)templates.Items.Add(new ComboBoxItem{Content=d.Title,Tag=d.Id});
        templates.SelectedIndex=RecipeEditorCatalog.All.ToList().FindIndex(x=>x.Id==id);
        templates.IsEnabled=false;
        top.Children.Add(new TextBlock{Text=definition.Title,FontSize=18,TextWrapping=TextWrapping.Wrap});
        var commands=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var open=new Button{Content="Открыть рецепт…"};
        var example=new Button{Content="Загрузить пример"};
        var empty=new Button{Content="Новый рецепт"};
        commands.Children.Add(open);commands.Children.Add(example);commands.Children.Add(empty);top.Children.Add(commands);
        root.Children.Add(top);
        scroll=new ScrollViewer{Content=form,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};Grid.SetRow(scroll,1);root.Children.Add(scroll);
        var bottom=new StackPanel{Spacing=8};outputName.Text=id+"-new.json";bottom.Children.Add(outputName);bottom.Children.Add(status);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        UiResources.ApplyStyle(save,"AccentButtonStyle");
        var cancel=new Button{Content="Закрыть"};buttons.Children.Add(save);buttons.Children.Add(cancel);bottom.Children.Add(buttons);Grid.SetRow(bottom,2);root.Children.Add(bottom);
        Content=root;
        open.Click+=async(_,_)=>await Open();
        example.Click+=async(_,_)=>await LoadInitialAsync(false);
        empty.Click+=(_,_)=>Try(()=>Render(definition.Root.NewValue()!));
        save.Click+=async(_,_)=>await Save();
        cancel.Click+=(_,_)=>{if(!busy)returnToOperations();};
        Loaded+=InitialLoad;
    }
    private void Try(Action action)
    {
        if(busy||closed)return;
        try{action();}catch(Exception e){status.Text=e.Message;}
    }
    private async void InitialLoad(object sender,RoutedEventArgs e)
    {
        Loaded-=InitialLoad;
        await LoadInitialAsync(true);
    }
    private async Task LoadInitialAsync(bool preferOriginal)
    {
        if(busy||closed)return;
        SetBusy(true);status.Text="Загрузка рецепта…";
        try
        {
            using var work=operation.Begin();
            var loaded=await work.Run(token=>
            {
                token.ThrowIfCancellationRequested();
                bool useOriginal=preferOriginal&&!string.IsNullOrWhiteSpace(original)&&File.Exists(original);
                string path=useOriginal?original!:definition.Example==null?"":Path.Combine(AppContext.BaseDirectory,"examples",definition.Example);
                var value=File.Exists(path)?RecipeEditorCatalog.Read(definition,path):definition.Root.NewValue()!;
                RecipeEditorCatalog.CountEditorFields(definition.Root,value,MaxControls);
                return (Value:value,Original:useOriginal);
            });
            if(closed)return;
            Render(loaded.Value);
            if(!loaded.Original)status.Text="Шаблон — не готовый рецепт. Проверьте все пути, лимиты и контрольные суммы.";
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{if(!closed)SetBusy(false);}
    }
    private void Render(JsonNode value)
    {
        RecipeEditorCatalog.CountEditorFields(definition.Root,value,MaxControls);
        int previous=controls;controls=0;
        Editor built;
        try{built=Build(definition.Root,value,"Параметры",true);}
        catch{controls=previous;throw;}
        form.Children.Clear();form.Children.Add(built.View);editor=built;
        status.Text="Готово к редактированию.";
    }
    private static string Label(string name)=>name switch
    {
        "schemaVersion"=>"Версия схемы","partition"=>"Раздел","partitions"=>"Разделы","workspace"=>"Рабочая область",
        "workspaces"=>"Рабочие области","source"=>"Источник","sourceSuper"=>"Исходный Super","sourceDirectory"=>"Исходная папка",
        "outputImage"=>"Выходной образ","sourceSha256"=>"SHA-256 источника","manifestSha256"=>"SHA-256 workspace.json",
        "publicKeySha256"=>"SHA-256 публичного AVB-ключа","resultSha256"=>"SHA-256 результата",
        "maxBytes"=>"Лимит, байт","maxImageBytes"=>"Лимит образа, байт","maxContentBytes"=>"Лимит данных, байт",
        "format"=>"Формат","compression"=>"Сжатие","mountPoint"=>"Точка монтирования","slot"=>"Слот",
        "edits"=>"Изменения","replacements"=>"Замены разделов","file"=>"Имя IMG рядом с рецептом","role"=>"Роль",
        "backend"=>"Сборщик","path"=>"Путь внутри образа","expected"=>"Исходное значение","replacement"=>"Новое значение",
        _=>name
    };
    private Editor Build(RecipeField field,JsonNode? value,string label,bool root=false)
    {
        if(++controls>MaxControls)throw new InvalidDataException("Слишком много полей для редактора.");
        if(field.Optional)
        {
            var toggle=new CheckBox{Content=label+" — использовать",IsChecked=value!=null};
            var panel=new StackPanel{Spacing=6};panel.Children.Add(toggle);
            var child=Build(field with{Optional=false},value??field.NewValue(true),label);
            child.View.Visibility=value==null?Visibility.Collapsed:Visibility.Visible;panel.Children.Add(child.View);
            toggle.Checked+=(_,_)=>child.View.Visibility=Visibility.Visible;
            toggle.Unchecked+=(_,_)=>child.View.Visibility=Visibility.Collapsed;
            return new(panel,()=>toggle.IsChecked==true?child.Read():null);
        }
        if(field.Item!=null)
        {
            var entries=new List<Editor>();
            var list=new StackPanel{Spacing=8};
            var panel=new StackPanel{Spacing=8};
            panel.Children.Add(new TextBlock{Text=label,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            panel.Children.Add(list);
            void Add(JsonNode? item)
            {
                if(entries.Count>=512)throw new InvalidDataException("Достигнут лимит списка.");
                RecipeEditorCatalog.CountEditorFields(field.Item,item,MaxControls-controls);
                int previous=controls;
                Editor child;
                try{child=Build(field.Item,item,"Элемент");}
                catch{controls=previous;throw;}
                var row=new StackPanel{Spacing=6};row.Children.Add(child.View);
                var remove=new Button{Content="Удалить элемент"};
                remove.Click+=(_,_)=>{entries.Remove(child);list.Children.Remove(row);};
                row.Children.Add(remove);entries.Add(child);
                list.Children.Add(row);
            }
            if(value is JsonArray array)foreach(var item in array)Add(item);
            var add=new Button{Content="Добавить элемент"};
            add.Click+=(_,_)=>Try(()=>Add(field.Item.NewValue(true)));
            panel.Children.Add(add);
            return new(new Border{Padding=new Thickness(12),CornerRadius=new CornerRadius(8),Child=panel},
                ()=>new JsonArray(entries.Select(e=>e.Read()).ToArray()));
        }
        if(field.Children.Count>0)
        {
            var panel=new StackPanel{Spacing=10};
            var children=field.Children.Select(f=>(Field:f,Editor:Build(f,value is JsonObject obj?obj[f.Name]:f.NewValue(),Label(f.Name)))).ToArray();
            foreach(var child in children)panel.Children.Add(child.Editor.View);
            FrameworkElement view=root?panel:new Expander{Header=label,Content=panel,IsExpanded=true,HorizontalAlignment=HorizontalAlignment.Stretch};
            return new(view,()=>
            {
                var obj=new JsonObject();
                foreach(var child in children)obj.Add(child.Field.Name,child.Editor.Read());
                return obj;
            });
        }
        if(field.ValueType==typeof(bool))
        {
            var check=new CheckBox{Content=label,IsChecked=value?.GetValue<bool>()??false};
            return new(check,()=>JsonValue.Create(check.IsChecked==true));
        }
        if(field.ValueType==typeof(string))
        {
            var box=new TextBox{Header=label,Text=value?.GetValue<string>()??"",HorizontalAlignment=HorizontalAlignment.Stretch};
            bool folder=field.Name.EndsWith("Directory",StringComparison.OrdinalIgnoreCase)||field.Name=="workspace";
            bool file=field.Name.EndsWith("File",StringComparison.OrdinalIgnoreCase)||field.Name is "source" or "sourceSuper" or "executable" or "fsConfig" or "fileContexts";
            if(folder||file)return new(BrowseRow(box,folder),()=>JsonValue.Create(box.Text));
            return new(box,()=>JsonValue.Create(box.Text));
        }
        var number=new TextBox{Header=label,Text=value?.ToJsonString()??"0",IsReadOnly=field.Name=="schemaVersion"};
        return new(number,()=>ParseNumber(number.Text,field.ValueType,label));
    }
    private static JsonNode ParseNumber(string value,Type type,string label)
    {
        const NumberStyles style=NumberStyles.Integer;
        if(type==typeof(int)&&int.TryParse(value,style,CultureInfo.InvariantCulture,out int i))return JsonValue.Create(i)!;
        if(type==typeof(uint)&&uint.TryParse(value,style,CultureInfo.InvariantCulture,out uint u))return JsonValue.Create(u)!;
        if(type==typeof(long)&&long.TryParse(value,style,CultureInfo.InvariantCulture,out long l))return JsonValue.Create(l)!;
        if(type==typeof(ulong)&&ulong.TryParse(value,style,CultureInfo.InvariantCulture,out ulong ul))return JsonValue.Create(ul)!;
        throw new ArgumentException("Некорректное число: "+label);
    }
    private Grid BrowseRow(TextBox box,bool folder)
    {
        var grid=new Grid{ColumnSpacing=8};
        grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        grid.Children.Add(box);var browse=new Button{Content="Обзор…",VerticalAlignment=VerticalAlignment.Bottom};Grid.SetColumn(browse,1);grid.Children.Add(browse);
        browse.Click+=async(_,_)=>await Pick(box,folder);
        return grid;
    }
    private void SetBusy(bool value)
    {
        busy=value;scroll.IsEnabled=!value;save.IsEnabled=!value;outputName.IsEnabled=!value;
    }
    private async Task Pick(TextBox box,bool folder)
    {
        if(busy||closed)return;
        SetBusy(true);
        try
        {
            var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(owner);
            if(folder)
            {
                var picker=new FolderPicker();picker.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(picker,hwnd);
                var selected=await picker.PickSingleFolderAsync();if(selected!=null&&!closed)box.Text=selected.Path;
            }
            else
            {
                var picker=new FileOpenPicker();picker.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(picker,hwnd);
                var selected=await picker.PickSingleFileAsync();if(selected!=null&&!closed)box.Text=selected.Path;
            }
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{if(!closed)SetBusy(false);}
    }
    private async Task Open()
    {
        if(busy||closed)return;SetBusy(true);
        try
        {
            var picker=new FileOpenPicker();picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var file=await picker.PickSingleFileAsync();if(file==null||closed)return;
            string path=file.Path;var selectedDefinition=definition;
            using var work=operation.Begin();
            var value=await work.Run(token=>{token.ThrowIfCancellationRequested();return RecipeEditorCatalog.Read(selectedDefinition,path);});
            if(!closed)Render(value);
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{if(!closed)SetBusy(false);}
    }
    private async Task Save()
    {
        if(busy||closed||editor==null)return;
        SetBusy(true);
        try
        {
            var value=editor.Read()??throw new InvalidDataException("Пустой рецепт.");
            string name=outputName.Text.Trim();
            if(name.Length is <6 or >128||!name.EndsWith(".json",StringComparison.OrdinalIgnoreCase)||
                name!=Path.GetFileName(name)||name.IndexOfAny(Path.GetInvalidFileNameChars())>=0||name.StartsWith('.'))
                throw new ArgumentException("Укажите корректное имя нового файла .json.");
            var picker=new FolderPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var folder=await picker.PickSingleFolderAsync();if(folder==null||closed)return;
            string path=Path.Combine(folder.Path,name);
            var selectedDefinition=definition;
            using(var work=operation.Begin())
            {
                await work.Run(token=>{token.ThrowIfCancellationRequested();RecipeEditorCatalog.SaveNew(selectedDefinition,value,path);return true;});
            }
            if(!closed){completed(path);returnToOperations();}
        }
        catch(Exception e){if(!closed)status.Text=e.Message;}
        finally{if(!closed)SetBusy(false);}
    }
}
