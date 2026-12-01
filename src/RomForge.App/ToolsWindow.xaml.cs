using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using System.Globalization;
using System.Text.Json;
using RomForge.Core;
namespace RomForge.App;
public sealed partial class ToolsWindow : UserControl
{
    private sealed record FileRow(string Name,string Label,int Type);
    private sealed record PartitionRow(string Name,string Label,ulong Bytes);
    private CancellationTokenSource? running;
    private bool closed,picking;
    private string? listedImage,listedPath,layoutImage,layoutSlot;
    private SuperMetadata? metadata;
    private readonly Dictionary<string,ulong> sizes=new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    private readonly Window owner;
    internal bool IsBusy=>running!=null||picking;
    internal void RequestCancellation()=>running?.Cancel();
    internal void Shutdown(){closed=true;RequestCancellation();}
    public ToolsWindow(Window owner)
    {
        this.owner=owner;
        HorizontalContentAlignment=HorizontalAlignment.Stretch;VerticalContentAlignment=VerticalAlignment.Stretch;
        InitializeComponent();
        
    }
    private static string Required(string value)
    {
        if(!Path.IsPathFullyQualified(value.Trim()))throw new ArgumentException("Укажите абсолютный путь.");
        return Path.GetFullPath(value.Trim());
    }
    private static ulong Number(string text)=>ulong.TryParse(text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out ulong n)
        ?n:throw new ArgumentException("Введите неотрицательное целое число.");
    private static string Show(object result)
    {
        string s=JsonSerializer.Serialize(result,Json);return s.Length<=128*1024?s:s[..(128*1024)]+"\n…";
    }
    private async Task Run<T>(Func<CancellationToken,T> work,Action<T> display)
    {
        if(closed||running!=null||picking)return;
        using var cts=new CancellationTokenSource();running=cts;
        Tabs.IsEnabled=false;CancelButton.IsEnabled=true;Busy.IsActive=true;Status.Text="Выполняется…";
        try
        {
            T result=await Task.Run(()=>work(cts.Token),cts.Token);
            if(!closed){display(result);Status.Text="Готово. Без разрешения на прошивку.";}
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally
        {
            running=null;
            if(!closed){Tabs.IsEnabled=true;CancelButton.IsEnabled=false;Busy.IsActive=false;}
        }
    }
    private void Error(Exception e){if(!closed)Status.Text=e.Message;}
    private void Cancel(object sender,RoutedEventArgs e)
    {if(closed||running==null)return;running.Cancel();CancelButton.IsEnabled=false;Status.Text="Запрошена отмена…";}
    private async void Browse(object sender,RoutedEventArgs e)
    {
        if(running!=null||picking||sender is not Button b)return;
        picking=true;Tabs.IsEnabled=false;
        try
        {
            var picker=new FileOpenPicker();picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var file=await picker.PickSingleFileAsync();
            if(file!=null&&!closed)((b.Tag as string) switch{"image"=>ImagePath,"config"=>ConfigPath,_=>SuperPath}).Text=file.Path;
        }
        catch(Exception error){Error(error);}
        finally{picking=false;if(!closed)Tabs.IsEnabled=true;}
    }
    private async Task LoadDirectory(string image,string path)
    {
        await Run(t=>ImageBrowser.List(image,path,t),result=>
        {
            listedImage=image;listedPath=result.Path;VirtualPath.Text=result.Path;
            ImageEntries.ItemsSource=result.Children.Select(n=>new FileRow(n.Name,
                $"{(n.Type==0x4000?"[DIR]":n.Type==0xa000?"[LINK]":"[FILE]")}  {n.Name}  ·  {n.Size:N0} B  ·  UID {n.Uid} / GID {n.Gid}",n.Type)).ToArray();
            ImageReport.Text=$"Элементов: {result.Children.Count}";
        });
    }
    private async void ListImage(object sender,RoutedEventArgs e)
    {try{await LoadDirectory(Required(ImagePath.Text),VirtualPath.Text);}catch(Exception error){Error(error);}}
    private async void ParentImage(object sender,RoutedEventArgs e)
    {
        try
        {
            var (image,path)=CurrentDirectory();int slash=path.LastIndexOf('/');
            await LoadDirectory(image,slash<=0?"/":path[..slash]);
        }
        catch(Exception error){Error(error);}
    }
    private (string Image,string Path) CurrentDirectory()
    {
        string image=Required(ImagePath.Text);
        if(listedImage!=image||listedPath!=VirtualPath.Text)throw new InvalidOperationException("Сначала откройте текущий каталог.");
        return(image,listedPath!);
    }
    private (string Image,string Path) Node(FileRow row)
    {
        var (image,path)=CurrentDirectory();return(image,path=="/"?"/"+row.Name:path+"/"+row.Name);
    }
    private async void OpenNode(object sender,ItemClickEventArgs e)
    {
        if(e.ClickedItem is not FileRow row)return;
        try
        {
            var (image,path)=Node(row);
            if(row.Type==0x4000)await LoadDirectory(image,path);
            else await Run(t=>Show(ImageBrowser.Inspect(image,path,t)),r=>ImageReport.Text=r);
        }
        catch(Exception error){Error(error);}
    }
    private async void InspectNode(object sender,RoutedEventArgs e)
    {
        try
        {
            var (image,path)=Node(ImageEntries.SelectedItem as FileRow??throw new InvalidOperationException("Выберите элемент."));
            await Run(t=>Show(ImageBrowser.Inspect(image,path,t)),r=>ImageReport.Text=r);
        }
        catch(Exception error){Error(error);}
    }
    private async void ExtractNode(object sender,RoutedEventArgs e)
    {
        try
        {
            var (image,path)=Node(ImageEntries.SelectedItem as FileRow??throw new InvalidOperationException("Выберите файл."));
            string dest=Required(ExtractPath.Text);
            await Run(t=>Show(ImageBrowser.Extract(image,path,dest,4L*1024*1024*1024,t)),r=>ImageReport.Text=r);
        }
        catch(Exception error){Error(error);}
    }
    private sealed record EditRequest(string Source,string Kind,string Key,string Mount,string Expected,string Replacement,string VirtualPath,string MaxGiB);
    private EditRequest CaptureEdit()=>new(Required(ConfigPath.Text),ConfigKind.SelectedIndex==0?"build.prop":"fstab",
        EditKey.Text.Trim(),EditMount.Text.Trim(),EditExpected.Text,EditReplacement.Text,WorkspaceVirtualPath.Text.Trim(),WorkspaceBudget.Text.Trim());
    private static TextEditPreview Preview(EditRequest r,CancellationToken t)=>AndroidTextEditor.Preview(r.Source,r.Kind,
        r.Kind=="build.prop"?new[]{new PropertyChange(r.Key,r.Expected,r.Replacement)}:null,
        r.Kind=="fstab"?new[]{new FstabChange(r.Key,r.Mount,r.Expected,r.Replacement)}:null,t);
    private WorkspaceTextPreview? workspacePreview;
    private EditRequest? previewRequest;
    private TextEditPreview? preview;
    private async void PreviewConfig(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking)return;
        try
        {
            var r=CaptureEdit();preview=null;previewRequest=null;workspacePreview=null;
            if(r.VirtualPath.Length!=0)
            {
                ulong gib=Number(r.MaxGiB);
                if(gib is <1 or >1024)throw new ArgumentException("Лимит рабочей области: 1–1024 ГиБ.");
                await Run(t=>WorkspaceTextEditor.Preview(r.Source,r.VirtualPath,r.Kind,
                    r.Kind=="build.prop"?new[]{new PropertyChange(r.Key,r.Expected,r.Replacement)}:null,
                    r.Kind=="fstab"?new[]{new FstabChange(r.Key,r.Mount,r.Expected,r.Replacement)}:null,
                    checked((long)gib*1024*1024*1024),t),p=>
                {
                    workspacePreview=p;previewRequest=r;preview=p.Text;
                    ConfigReport.Text=Show(p.Recipe)+"\n\nДо:\n"+p.Text.Original+"\n\nПосле:\n"+p.Text.Edited;
                    if(ConfigReport.Text.Length>512*1024)ConfigReport.Text=ConfigReport.Text[..(512*1024)]+"\n…";
                });
                return;
            }
            await Run(t=>Preview(r,t),p=>
            {
                previewRequest=r;preview=p;
                string body="Рецепт:\n"+Show(p.Recipe)+"\n\nДо:\n"+p.Original+"\n\nПосле:\n"+p.Edited;
                ConfigReport.Text=body.Length<=512*1024?body:body[..(512*1024)]+"\n…";
            });
        }
        catch(Exception error){Error(error);}
    }
    private TextEditPreview CurrentPreview()
    {
        if(preview==null||previewRequest!=CaptureEdit())throw new InvalidOperationException("Обновите предпросмотр.");
        return preview;
    }
    private async void SaveConfigRecipe(object sender,RoutedEventArgs e)
    {
        try
        {
            var p=CurrentPreview();string path=Required(ConfigOutput.Text);
            var w=workspacePreview;
            await Run(t=>{t.ThrowIfCancellationRequested();if(w!=null)WorkspaceTextEditor.SaveRecipe(path,w);else AndroidTextEditor.SaveRecipe(path,p);return path;},r=>ConfigReport.Text="Рецепт: "+r);
        }
        catch(Exception error){Error(error);}
    }
    private async void ApplyConfig(object sender,RoutedEventArgs e)
    {
        try
        {
            var p=CurrentPreview();string source=previewRequest!.Source,path=Required(ConfigOutput.Text);
            var w=workspacePreview;
            if(w!=null)await Run(t=>Show(WorkspacePatchExecutor.Apply(source,path,w.Recipe,t)),r=>ConfigReport.Text=r);
            else await Run(t=>Show(AndroidTextEditor.Apply(source,path,p.Recipe,t)),r=>ConfigReport.Text=r);
        }
        catch(Exception error){Error(error);}
    }
    private async void LoadSuper(object sender,RoutedEventArgs e)
    {
        if(closed||running!=null||picking)return;
        metadata=null;layoutImage=null;layoutSlot=null;sizes.Clear();Partitions.ItemsSource=null;
        GroupBars.Children.Clear();CapacitySummary.Text="Загрузите Super для расчёта.";CapacityBar.Value=0;BudgetStatus.IsOpen=false;
        try
        {
            string path=Required(SuperPath.Text);string slot=SuperSlot.Text.Trim();
            if(!uint.TryParse(slot,NumberStyles.None,CultureInfo.InvariantCulture,out uint n))throw new ArgumentException("Некорректный слот.");
            await Run(t=>{t.ThrowIfCancellationRequested();return SuperLayoutPreview.Read(path,n);},m=>
            {
                metadata=m;layoutImage=path;layoutSlot=slot;sizes.Clear();RefreshPartitions();LayoutReport.Text="Разметка загружена.";
            });
        }
        catch(Exception error){Error(error);}
    }
    private SuperMetadata CurrentMetadata()
    {
        if(metadata==null||Required(SuperPath.Text)!=layoutImage||SuperSlot.Text.Trim()!=layoutSlot)
            throw new InvalidOperationException("Загрузите текущий Super.");
        return metadata;
    }
    private void RefreshPartitions()
    {
        string? name=(Partitions.SelectedItem as PartitionRow)?.Name;
        var rows=metadata!.Partitions.Select(p=>
        {
            ulong n=sizes.GetValueOrDefault(p.Name,p.SizeBytes);
            return new PartitionRow(p.Name,$"{p.Name}  ·  {p.Group}  ·  {p.SizeBytes:N0} → {n:N0} B",n);
        }).ToArray();
        Partitions.ItemsSource=rows;Partitions.SelectedItem=rows.FirstOrDefault(r=>r.Name==name);
        RefreshCapacity();
    }
    private static string Gib(ulong bytes)=>$"{bytes/(1024d*1024*1024):F2} ГиБ";
    private void RefreshCapacity()
    {
        GroupBars.Children.Clear();CapacityBar.Value=0;BudgetStatus.IsOpen=false;
        try
        {
            var budget=SuperBudgetPlanner.Analyze(metadata!,sizes,Number(Reserve.Text));
            decimal used=(decimal)budget.RequestedBytes+budget.ReservedBytes;
            CapacitySummary.Text=$"Разделы: {Gib(budget.RequestedBytes)} · резерв: {Gib(budget.ReservedBytes)} / {Gib(budget.PhysicalCapacity)}";
            CapacityBar.Value=budget.PhysicalCapacity==0?0:(double)Math.Min(100,used*100/budget.PhysicalCapacity);
            foreach(var group in budget.Groups)
            {
                var panel=new StackPanel{Spacing=3};
                panel.Children.Add(new TextBlock{Text=group.Name,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
                panel.Children.Add(new TextBlock{Text=Gib(group.RequestedBytes)+(group.MaximumBytes==0?" · без лимита":" / "+Gib(group.MaximumBytes)),TextWrapping=TextWrapping.Wrap});
                if(group.MaximumBytes!=0)panel.Children.Add(new ProgressBar{Minimum=0,Maximum=100,Value=Math.Min(100,100d*group.RequestedBytes/group.MaximumBytes)});
                if(group.OverLimit)panel.Children.Add(new TextBlock{Text="Превышен лимит группы"});
                GroupBars.Children.Add(panel);
            }
            BudgetStatus.Title=budget.AggregateFits?"Размеры укладываются в бюджет":"Превышен бюджет";
            BudgetStatus.Message="Предварительный расчёт, не проверка возможности прошивки.";
            BudgetStatus.Severity=budget.AggregateFits?InfoBarSeverity.Success:InfoBarSeverity.Error;BudgetStatus.IsOpen=true;
        }
        catch(Exception error){CapacitySummary.Text="Расчёт недоступен: "+error.Message;}
    }
    private void PartitionSelected(object sender,SelectionChangedEventArgs e)
    {if(NewSize!=null&&Partitions.SelectedItem is PartitionRow row)NewSize.Text=row.Bytes.ToString(CultureInfo.InvariantCulture);}
    private void SetSize(object sender,RoutedEventArgs e)
    {
        try
        {
            var m=CurrentMetadata();var row=Partitions.SelectedItem as PartitionRow??throw new InvalidOperationException("Выберите раздел.");
            sizes[row.Name]=Number(NewSize.Text);RefreshPartitions();LayoutReport.Text="Изменения не записаны. Выполните расчёт.";
        }
        catch(Exception error){Error(error);}
    }
    private void ResetSizes(object sender,RoutedEventArgs e)
    {try{_=CurrentMetadata();sizes.Clear();RefreshPartitions();LayoutReport.Text="Размеры сброшены.";}catch(Exception error){Error(error);}}
    private async void PlanSuper(object sender,RoutedEventArgs e)
    {
        try
        {
            var m=CurrentMetadata();var requested=new Dictionary<string,ulong>(sizes,StringComparer.Ordinal);ulong reserve=Number(Reserve.Text);
            await Run(t=>{t.ThrowIfCancellationRequested();return SuperLayoutPreview.Plan(m,requested,reserve);},r=>{LayoutReport.Text=Show(r);RefreshCapacity();});
        }
        catch(Exception error){Error(error);}
    }
    private async void SaveLayout(object sender,RoutedEventArgs e)
    {
        try
        {
            var m=CurrentMetadata();var requested=new Dictionary<string,ulong>(sizes,StringComparer.Ordinal);
            ulong reserve=Number(Reserve.Text);string path=Required(LayoutOutput.Text);
            await Run(t=>{t.ThrowIfCancellationRequested();var r=SuperLayoutPreview.Plan(m,requested,reserve);SuperLayoutPreview.SaveReport(path,r);return r;},r=>LayoutReport.Text=Show(r));
        }
        catch(Exception error){Error(error);}
    }
}
