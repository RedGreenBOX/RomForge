using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using RomForge.Core;

namespace RomForge.App;
public sealed partial class ProjectWindow : UserControl
{
    private sealed record CandidateRow(string Partition,string Label,long Bytes);
    private int step=1;
    private bool closed;
    private bool picking;
    private bool executed;
    private readonly UiOperation operation=new();
    private ProjectAnalysis? snapshot;
    private PortExecutionResult? stagedReview;
    private ProjectWorkspaceSet? preparedWorkspaces;
    private ProjectSuperRecipePlan? superPlan;
    private bool superBuilt;
    private ProjectSuperRecipePlan? originalAdaptationPlan;
    private PortPipelineResult? builtResult;

    private readonly Window owner;
    internal bool IsBusy=>operation.IsRunning||picking;
    internal void RequestCancellation()=>operation.Cancel();
    internal void Shutdown(){closed=true;RequestCancellation();}
    public ProjectWindow(Window owner)
    {
        this.owner=owner;
        HorizontalContentAlignment=HorizontalAlignment.Stretch;VerticalContentAlignment=VerticalAlignment.Stretch;
        InitializeComponent();
        
        
        ShowStep(1);
    }

    private PortProject Capture()
    {
        if(!long.TryParse(MaxGiB.Text,NumberStyles.None,CultureInfo.InvariantCulture,out long gib)||gib is <1 or >1024)
            throw new ArgumentException("Лимит: целое число от 1 до 1024 ГиБ.");
        return PortProject.Validate(new(1,string.IsNullOrWhiteSpace(ProjectName.Text)?"Новый проект":ProjectName.Text.Trim(),ProfilePath.Text.Trim(),AdapterPath.Text.Trim(),
            BasePath.Text.Trim(),DonorPath.Text.Trim(),StockPath.Text.Trim(),OutputPath.Text.Trim(),checked(gib*1024*1024*1024),AutoFirmware.IsChecked==true,FirmwarePin.Text.Trim(),FirmwareArchive.Text.Trim()));
    }
    private string[] Selected()=>Candidates.SelectedItems.OfType<CandidateRow>().Select(x=>x.Partition).ToArray();
    private ProjectAnalysis CurrentAnalysis()
    {
        var current=snapshot??throw new InvalidOperationException("Сначала выполните анализ.");
        if(Capture()!=current.Project)throw new InvalidOperationException("Параметры изменились. Повторите анализ.");
        return current;
    }
    private void ShowStep(int value)
    {
        step=value;
        ConfigPage.Visibility=value==1?Visibility.Visible:Visibility.Collapsed;
        SelectPage.Visibility=value==2?Visibility.Visible:Visibility.Collapsed;
        ReviewPage.Visibility=value==3?Visibility.Visible:Visibility.Collapsed;
        StepProgress.Value=value;
        StepTitle.Text=value switch{1=>"1 из 3 — Настройка проекта",2=>"2 из 3 — Выбор разделов",_=>"3 из 3 — Подготовка"};
        NextButton.Content=value switch{1=>"Анализировать",2=>"Продолжить",_=>stagedReview!=null?"Подготовить рабочие области":"Подготовить проект"};
        SaveRecipeButton.Visibility=value==3?Visibility.Visible:Visibility.Collapsed;
        RefreshButtons();
    }
    private void RefreshButtons()
    {
        bool idle=!operation.IsRunning&&!picking;
        BackButton.IsEnabled=idle&&step>1;
        NextButton.IsEnabled=idle&&(!executed)&&(step!=2||snapshot!=null&&ProjectPlanner.CanPrepare(snapshot));
        SaveRecipeButton.IsEnabled=idle&&step==3;
        CancelButton.IsEnabled=operation.CanCancel;Busy.IsActive=operation.IsRunning;
        ConfigPage.IsEnabled=idle;Candidates.IsEnabled=idle;RecipeFile.IsEnabled=idle;
        ExportWorkspaces.IsEnabled=idle&&stagedReview==null;
        PlanSuperButton.IsEnabled=idle&&preparedWorkspaces!=null;
        PlanSuperButton.Visibility=preparedWorkspaces!=null?Visibility.Visible:Visibility.Collapsed;
        BuildSuperButton.Visibility=superPlan!=null?Visibility.Visible:Visibility.Collapsed;
        BuildSuperButton.IsEnabled=idle&&superPlan!=null&&!superBuilt;
        ExportButton.Visibility=builtResult!=null?Visibility.Visible:Visibility.Collapsed;
        ExportButton.IsEnabled=idle&&superPlan!=null&&builtResult!=null;
        CompareComponentsButton.Visibility=stagedReview!=null?Visibility.Visible:Visibility.Collapsed;
        CompareComponentsButton.IsEnabled=idle&&stagedReview!=null;
        DiagnoseButton.Visibility=superPlan!=null?Visibility.Visible:Visibility.Collapsed;
        DiagnoseButton.IsEnabled=idle&&superPlan!=null&&preparedWorkspaces!=null;
        AdaptButton.Visibility=superPlan!=null?Visibility.Visible:Visibility.Collapsed;
        AdaptButton.IsEnabled=idle&&superPlan!=null&&!superBuilt&&superPlan.Preview.Recipe.Partitions.All(j=>j.Patch==null);
        RestoreAdaptationButton.Visibility=originalAdaptationPlan!=null?Visibility.Visible:Visibility.Collapsed;
        RestoreAdaptationButton.IsEnabled=idle&&originalAdaptationPlan!=null&&!superBuilt;
        if(step==3&&stagedReview!=null&&!executed)NextButton.Content="Повторить подготовку рабочих областей";
    }
    private async void Browse(object sender,RoutedEventArgs e)
    {
        if(operation.IsRunning||picking||sender is not Button b||b.Tag is not string tag)return;
        picking=true;RefreshButtons();
        try
        {
            if(tag.EndsWith("-archive",StringComparison.Ordinal))
            {
                var picker=new FileOpenPicker();
                foreach(string ext in new[]{".zip",".tar",".tgz",".gz",".bin",".img"})picker.FileTypeFilter.Add(ext);
                InitPicker(picker);
                var file=await picker.PickSingleFileAsync();
                if(file==null||closed)return;
                if(!long.TryParse(MaxGiB.Text,NumberStyles.None,CultureInfo.InvariantCulture,out long gib)||gib is <1 or >1024)
                    throw new ArgumentException("Лимит: целое число от 1 до 1024 ГиБ.");
                string role=tag[..^"-archive".Length],source=file.Path;
                string parent=Path.GetDirectoryName(source)??throw new IOException("Не удалось определить папку исходника.");
                string output=Path.Combine(parent,"RomForge-"+role+"-"+Guid.NewGuid().ToString("N")[..8]);
                using var import=operation.Begin();RefreshButtons();Status.Text="Распаковка и подготовка источника…";
                string result=await import.RunAsync(token=>ProjectSourceImporter.ImportAsync(source,output,role,checked(gib*1024*1024*1024),token));
                if(!closed)
                {
                    (role switch{"base"=>BasePath,"donor"=>DonorPath,_=>StockPath}).Text=result;
                    Status.Text="Источник подготовлен";
                }
            }
            else if(tag is "profile" or "adapter" or "firmware")
            {
                var picker=new FileOpenPicker();picker.FileTypeFilter.Add(tag=="firmware"?".zip":".json");InitPicker(picker);
                var file=await picker.PickSingleFileAsync();
                if(file!=null&&!closed)(tag switch{"profile"=>ProfilePath,"adapter"=>AdapterPath,_=>FirmwareArchive}).Text=file.Path;
            }
            else
            {
                var picker=new FolderPicker();picker.FileTypeFilter.Add("*");InitPicker(picker);
                var folder=await picker.PickSingleFolderAsync();
                if(folder!=null&&!closed)
                {
                    if(tag=="output")OutputPath.Text=Path.Combine(folder.Path,"RomForge-"+Guid.NewGuid().ToString("N")[..8]);
                    else (tag switch{"base"=>BasePath,"donor"=>DonorPath,_=>StockPath}).Text=folder.Path;
                }
            }
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private void InitPicker(object picker)=>WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(owner));
    private async void OpenProject(object sender,RoutedEventArgs e)
    {
        if(operation.IsRunning||picking)return;
        picking=true;RefreshButtons();
        try
        {
            var picker=new FileOpenPicker();picker.FileTypeFilter.Add(".json");InitPicker(picker);
            var file=await picker.PickSingleFileAsync();if(file==null||closed)return;
            string path=file.Path;
            using var load=operation.Begin();
            var p=await load.Run(token=>{token.ThrowIfCancellationRequested();return PortProject.ReadFile(path);});
            load.Dispose();
            if(closed)return;
            if(p.MaxBytes%(1024L*1024*1024)!=0||p.MaxBytes/(1024L*1024*1024)>1024)
                throw new InvalidDataException("GUI принимает лимиты в целых ГиБ до 1024.");
            ProjectName.Text=p.Name;ProfilePath.Text=p.ProfileFile;AdapterPath.Text=p.AdapterFile;
            BasePath.Text=p.BaseDirectory;DonorPath.Text=p.DonorDirectory;StockPath.Text=p.StockDirectory;
            AutoFirmware.IsChecked=p.AutoFirmware;FirmwarePin.Text=p.FirmwareSha256??"";FirmwareArchive.Text=p.FirmwareArchive??"";
            OutputPath.Text=p.OutputDirectory;MaxGiB.Text=(p.MaxBytes/(1024L*1024*1024)).ToString(CultureInfo.InvariantCulture);
            ProjectFile.Text=file.Path;snapshot=null;stagedReview=null;preparedWorkspaces=null;superPlan=null;originalAdaptationPlan=null;superBuilt=false;builtResult=null;executed=false;ShowStep(1);Status.Text="Проект открыт";
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }
    private async void SaveProject(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
        try
        {
            if(!Path.IsPathFullyQualified(ProjectFile.Text.Trim()))throw new ArgumentException("Укажите абсолютный путь файла проекта.");
            var project=Capture();string path=ProjectFile.Text.Trim();
            await RunFileAction(t=>{t.ThrowIfCancellationRequested();project.SaveNew(path);return "Проект сохранён";});
        }
        catch(Exception error){Status.Text=error.Message;}
    }
    private void Back(object sender,RoutedEventArgs e)
    {
        if(operation.IsRunning||picking)return;
        executed=false;stagedReview=null;preparedWorkspaces=null;superPlan=null;originalAdaptationPlan=null;superBuilt=false;builtResult=null;
        if(step==2)snapshot=null;
        ShowStep(Math.Max(1,step-1));Status.Text="Готово";
    }
    private void Cancel(object sender,RoutedEventArgs e){if(closed||!operation.IsRunning)return;operation.Cancel();RefreshButtons();Status.Text="Запрошена отмена";}
    private void SelectAllCandidates(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
        Candidates.SelectAll();
    }
    private void ClearCandidates(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
        Candidates.SelectedItems.Clear();
    }
    private void SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(SelectionSummary==null)return;
        var items=Candidates.SelectedItems.OfType<CandidateRow>().ToArray();
        SelectionSummary.Text=$"Выбрано: {items.Length}; {items.Sum(x=>(decimal)x.Bytes)/(1024*1024*1024):F2} ГиБ";
    }
    private async void SaveRecipe(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking)return;
        try
        {
            if(!Path.IsPathFullyQualified(RecipeFile.Text.Trim()))throw new ArgumentException("Укажите абсолютный путь рецепта.");
            var current=CurrentAnalysis();var selected=Selected();string path=RecipeFile.Text.Trim();
            await RunFileAction(t=>{t.ThrowIfCancellationRequested();ProjectPlanner.SaveRecipe(current,selected,path);return "Рецепт сохранён";});
        }
        catch(Exception error){Status.Text=error.Message;}
    }
    private async Task RunFileAction(Func<CancellationToken,string> action)
    {
        if(closed||operation.IsRunning||picking)return;
        using var cts=operation.Begin();RefreshButtons();
        Status.Text="Выполняется…";
        try
        {
            string message=await cts.Run(action);
            if(!closed)Status.Text=message;
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{cts.Dispose();if(!closed)RefreshButtons();}
    }
    private async void PlanSuper(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||preparedWorkspaces==null)return;
        var set=preparedWorkspaces;
        picking=true;RefreshButtons();
        try
        {
            var current=CurrentAnalysis();
            var picker=new FileOpenPicker();
            picker.FileTypeFilter.Add(".img");InitPicker(picker);
            var file=await picker.PickSingleFileAsync();
            if(file==null||closed)return;
            string source=file.Path;
            superPlan=null;originalAdaptationPlan=null;superBuilt=false;builtResult=null;
            string root=stagedReview!.Directory;
            string recipePath=Path.Combine(root,"super-pipeline-"+Guid.NewGuid().ToString("N")[..8]+".json");
            using var work=operation.Begin();RefreshButtons();
            Status.Text="Проверка RAW Super и формирование рецепта…";
            var result=await work.RunAsync(async token=>
            {
                var plan=await ProjectSuperRecipePlanner.GenerateAsync(set,source,current.Project.MaxBytes,token:token);
                string report=ReportOutput.PreviewOnly(new{recipePath,plan},token);
                token.ThrowIfCancellationRequested();
                PipelineRecipeGenerator.SaveRecipe(recipePath,plan.Preview);
                return (Plan:plan,Report:report);
            });
            if(closed)return;
            superPlan=result.Plan;
            Review.Text=result.Report;
            ReviewSummary.Text="Рецепт Super: "+recipePath;
            Status.Text="Рецепт сохранён. Не содержит адаптацию или разрешение на прошивку.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }

    private async void AdaptProject(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||superPlan==null||preparedWorkspaces==null||superBuilt)return;
        var plan=superPlan;var set=preparedWorkspaces;
        picking=true;RefreshButtons();
        try
        {
            var current=CurrentAnalysis();
            var identity=current.Analysis.Sources.Single(x=>x.Role=="base").Properties;
            ProjectAdaptationPreview preview;
            using(var work=operation.Begin())
            {
                RefreshButtons();Status.Text="Анализ build.prop и fstab…";
                preview=await work.Run(token=>ProjectAdaptationPlanner.Generate(set,plan,identity,current.Project.MaxBytes,token));
            }
            if(closed)return;
            RefreshButtons();
            Review.Text=ReportOutput.PreviewOnly(preview);
            ReviewSummary.Text=$"Адаптация: файлов {preview.Files}, изменений {preview.Changes}. Совместимость не подтверждена.";
            if(preview.Changes==0)
            {Status.Text="Нет однозначных текстовых изменений. Запустите проверку совместимости для списка задач по компонентам.";return;}
            var choices=preview.Choices??throw new InvalidDataException("Нет списка предложений.");
            var options=new StackPanel{Spacing=8};
            var checks=new List<(CheckBox Box,ProjectAdaptationChoice Choice)>();
            var countLabel=new TextBlock{Text=$"Выбрано 0/{choices.Count}",TextWrapping=TextWrapping.Wrap};
            options.Children.Add(countLabel);
            var dialog=new ContentDialog{Title="Выберите изменения для проверки",PrimaryButtonText="Проверить выбранные",
                CloseButtonText="Отмена",IsPrimaryButtonEnabled=false,XamlRoot=XamlRoot};
            void UpdateSelection()
            {
                int count=checks.Count(c=>c.Box.IsChecked==true);
                countLabel.Text=$"Выбрано {count}/{choices.Count}, осталось {choices.Count-count}";
                dialog.IsPrimaryButtonEnabled=count>0;
            }
            foreach(var choice in choices)
            {
                var check=new CheckBox{IsChecked=false,Content=new TextBlock{TextWrapping=TextWrapping.Wrap,
                    Text=$"{choice.Partition}: {choice.Path}\n{choice.Key}: {choice.Before} → {choice.After}"}};
                checks.Add((check,choice));check.Checked+=(_,_)=>UpdateSelection();check.Unchecked+=(_,_)=>UpdateSelection();
                options.Children.Add(check);
            }
            dialog.Content=new ScrollViewer{MaxHeight=360,Content=options};
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed)
            {if(!closed)Status.Text="Исходный рецепт сохранён без изменений.";return;}
            var selection=checks.Where(c=>c.Box.IsChecked==true).Select(c=>c.Choice).ToArray();
            ProjectAdaptationPreview chosen;
            AdaptationDiagnosticComparison comparison;
            using(var work=operation.Begin())
            {
                RefreshButtons();Status.Text="Проверка выбранных изменений: 0/2…";
                var result=await work.Run(token=>
                {
                    var p=ProjectAdaptationPlanner.Generate(set,plan,identity,current.Project.MaxBytes,token,selection);
                    var report=ProjectAdaptationReview.Compare(set,plan,p,Math.Min(current.Project.MaxBytes,512L*1024*1024),
                        Math.Min(current.Project.MaxBytes,256L*1024*1024),token,(done,total,phase)=>DispatcherQueue.TryEnqueue(()=>
                        {
                            if(!closed&&operation.IsRunning)Status.Text=$"Проверка адаптации: {done}/{total}, осталось {total-done} ({phase})";
                        }));
                    return (Preview:p,Comparison:report);
                });
                chosen=result.Preview;comparison=result.Comparison;
            }
            if(closed)return;
            Review.Text=ReportOutput.PreviewOnly(new{chosen,comparison});
            var changed=comparison.Counts.Where(c=>c.Before!=c.After).ToArray();
            string manual=$"Задачи ручной проверки компонентов: {comparison.Before.ComponentReview?.TotalTasks??0} → {comparison.After.ComponentReview?.TotalTasks??0}.\n";
            string summary=changed.Length==0?"Количество наблюдений по группам не изменилось.":
                string.Join("\n",changed.Take(40).Select(c=>$"{c.Area} / {c.Status}: {c.Before} → {c.After}"));
            var confirm=new ContentDialog{Title="Сохранить проверенный рецепт?",Content=new ScrollViewer{MaxHeight=360,
                Content=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=$"Выбрано изменений: {selection.Length}.\n"+
                    $"Новые наблюдения: {comparison.AddedObservations}; больше не наблюдаются: {comparison.NoLongerObserved}.\n"+
                    manual+summary+"\nОтсутствие наблюдения не доказывает устранение проблемы. Совместимость и загрузка не подтверждены."}},
                PrimaryButtonText="Включить в рецепт",CloseButtonText="Оставить исходный",XamlRoot=XamlRoot};
            if(await confirm.ShowAsync()!=ContentDialogResult.Primary||closed)
            {if(!closed)Status.Text="Изменения не включены.";return;}
            string path=Path.Combine(stagedReview!.Directory,"adaptation-review-"+Guid.NewGuid().ToString("N")[..8]);
            using(var work=operation.Begin())
            {
                RefreshButtons();
                await work.Run(token=>{ProjectAdaptationReview.SaveSession(path,plan,chosen,comparison,token);return true;});
            }
            if(closed)return;
            originalAdaptationPlan=plan;superPlan=chosen.Plan;
            ReviewSummary.Text="Сеанс адаптации (исходный и выбранный рецепты, отчёт): "+path;
            Status.Text="Выбранные патчи включены. Исходные образы не изменены.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Адаптация отменена.";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }

    private void RestoreAdaptation(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||superBuilt||originalAdaptationPlan==null)return;
        superPlan=originalAdaptationPlan;originalAdaptationPlan=null;
        Review.Text=ReportOutput.PreviewOnly(superPlan);
        ReviewSummary.Text="Восстановлен исходный рецепт; сохранённые сеансы не удалены.";
        Status.Text="Патчи исключены из активного рецепта.";RefreshButtons();
    }

    private async void CompareComponents(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||stagedReview==null)return;
        using var work=operation.Begin();RefreshButtons();
        try
        {
            var current=CurrentAnalysis();
            string path=Path.Combine(stagedReview.Directory,"components-"+Guid.NewGuid().ToString("N")[..8]+".json");
            Status.Text="Сравнение компонентов базы и донора…";
            var result=await work.Run(token=>
            {
                var report=ProjectComponentComparison.Analyze(current,Math.Min(current.Project.MaxBytes,256L*1024*1024),token,
                    (done,total,phase)=>DispatcherQueue.TryEnqueue(()=>
                    {
                        if(!closed&&operation.IsRunning)
                            Status.Text=$"Сравнение: {phase} · {done}/{total}, осталось {total-done}";
                    }));
                string summary=ReportOutput.PreviewOnly(new{path,report},token);
                token.ThrowIfCancellationRequested();ProjectComponentComparison.SaveReport(path,report);
                return (Report:report,Summary:summary);
            });
            if(closed)return;
            Review.Text=result.Summary;
            var r=result.Report;
            ReviewSummary.Text=$"Сопоставлено разделов: {r.PairedPartitions}; различий: {r.Partitions.Sum(p=>p.Different)}; неизвестно: {r.Partitions.Sum(p=>p.Unknown)}. "+path;
            Status.Text="Отчёт сохранён. Различия не являются доказательством несовместимости.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Сравнение отменено.";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{work.Dispose();if(!closed)RefreshButtons();}
    }

    private async void DiagnoseProject(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||superPlan==null||preparedWorkspaces==null)return;
        var plan=superPlan;var set=preparedWorkspaces;
        using var work=operation.Begin();RefreshButtons();
        try
        {
            var current=CurrentAnalysis();
            string path=Path.Combine(stagedReview!.Directory,"compatibility-"+Guid.NewGuid().ToString("N")[..8]+".json");
            long evidence=Math.Min(current.Project.MaxBytes,256L*1024*1024);
            long elf=Math.Min(current.Project.MaxBytes,512L*1024*1024);
            Status.Text="Подготовка диагностики совместимости…";
            var result=await work.Run(token=>
            {
                var report=ProjectCompatibility.Analyze(set,plan,elf,evidence,token,
                    (done,total,phase)=>DispatcherQueue.TryEnqueue(()=>
                    {
                        if(!closed&&operation.IsRunning)
                            Status.Text=$"Диагностика: {phase} · {done}/{total}, осталось {total-done}";
                    }));
                string summary=ReportOutput.PreviewOnly(new{path,report},token);
                token.ThrowIfCancellationRequested();ProjectCompatibility.SaveReport(path,report);
                return (Report:report,Summary:summary);
            });
            if(closed)return;
            Review.Text=result.Summary;
            var r=result.Report.Report;
            ReviewSummary.Text=$"Диагностика: VINTF {r.VintfDocuments}, модули {r.ModuleFiles}, замечания {r.Findings.Count}, задачи ручной проверки {result.Report.ComponentReview?.TotalTasks??0}. "+path;
            Status.Text="Статический отчёт сохранён. Совместимость и загрузка не подтверждены.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Диагностика отменена.";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{work.Dispose();if(!closed)RefreshButtons();}
    }

    private async void BuildSuper(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||superPlan==null||superBuilt)return;
        var plan=superPlan;
        picking=true;RefreshButtons();
        try
        {
            _=CurrentAnalysis();
            string output=Path.Combine(stagedReview!.Directory,"super-build-"+Guid.NewGuid().ToString("N")[..8]);
            int count=plan.Preview.Recipe.Partitions.Count;
            string names=string.Join(", ",plan.Preview.Recipe.Partitions.Select(j=>j.Partition));
            var dialog=new ContentDialog
            {
                Title="Экспериментальная пересборка Super",
                Content=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=
                    $"Разделов: {count} ({names}).\nИсточник: {plan.SourceSuper}\nРезультат: {output}\n"+
                    "Будут пересобраны выбранные файловые системы и создан новый Super. "+
                    "Будут применены только включённые в рецепт текстовые патчи. Boot, аппаратная адаптация и AVB не включены. Не для прошивки."},
                PrimaryButtonText="Собрать",CloseButtonText="Отмена",XamlRoot=XamlRoot
            };
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||closed)return;
            using var work=operation.Begin();RefreshButtons();
            Status.Text="Проверка исходного Super и рабочих областей…";
            int shown=0;
            var result=await work.RunAsync(token=>PortPipelineExecutor.RunAsync(plan.SourceSuper,output,
                plan.Preview.Recipe,token,progress:(done,total,phase)=>DispatcherQueue.TryEnqueue(()=>
                {
                    if(!closed&&operation.IsRunning&&!superBuilt&&done>=shown)
                    {
                        shown=done;Status.Text=$"Сборка: {phase} · сделано {done}/{total}, осталось {total-done}";
                    }
                })));
            if(closed)return;
            superBuilt=true;builtResult=result;
            ReviewSummary.Text="Экспериментальный Super: "+Path.Combine(result.Directory,result.SuperFile);
            Review.Text=ReportOutput.PreviewOnly(result);
            Status.Text=$"Сборка завершена: {result.Partitions.Count+1}/{count+1}. Не для прошивки.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Сборка отменена; рецепт сохранён.";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{picking=false;if(!closed)RefreshButtons();}
    }

    private async void ExportReview(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||superPlan==null||builtResult==null||stagedReview==null)return;
        var plan=superPlan;var built=builtResult;var review=stagedReview;
        using var work=operation.Begin();RefreshButtons();
        try
        {
            _=CurrentAnalysis();
            string path=Path.Combine(review.Directory,"RomForge-review-"+Guid.NewGuid().ToString("N")[..8]+".zip");
            Status.Text="Проверка итогового Super и статическая диагностика…";
            var result=await work.RunAsync(token=>ProjectReviewExport.ExportAsync(review,plan,built,path,token,
                (done,total,phase)=>DispatcherQueue.TryEnqueue(()=>
                {
                    if(!closed&&operation.IsRunning)
                        Status.Text=$"Экспорт: {phase} · {done}/{total}, осталось {total-done}";
                }),includeFinalDiagnostics:true));
            if(closed)return;
            ReviewSummary.Text="Экспериментальный ZIP: "+result.Archive;
            Review.Text=ReportOutput.PreviewOnly(result);
            Status.Text="Экспорт: 5/5. Целостность проверена, статический отчёт включён. Не для прошивки.";
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Экспорт отменён.";}
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{work.Dispose();if(!closed)RefreshButtons();}
    }

    private async void Next(object sender,RoutedEventArgs e)
    {
        if(closed||operation.IsRunning||picking||executed)return;
        using var cts=operation.Begin();RefreshButtons();
        try
        {
            if(step==2)
            {
                var current=CurrentAnalysis();var selected=Selected();
                Status.Text="Формирование рецепта…";
                string preview=await cts.Run(token=>
                {
                    var recipe=ProjectPlanner.CreateRecipe(current,selected);
                    return current.Project.AutoFirmware
                        ?ReportOutput.PreviewOnly(new{recipe,firmware=XiaomiFirmwareArchive.RequireStock(current.Analysis),localArchive=current.Project.FirmwareArchive,flashApproved=false},token)
                        :ReportOutput.PreviewOnly(recipe,token);
                });
                if(closed)return;
                Review.Text=preview;ReviewSummary.Text=$"Разделов: {selected.Length}. Результат: {current.Project.OutputDirectory}";ShowStep(3);Status.Text="Проверьте параметры";
            }
            else if(step==1)
            {
                var p=Capture();snapshot=null;
                Status.Text="Анализ источников…";
                var result=await cts.RunAsync(token=>ProjectPlanner.AnalyzeAsync(p,token));
                if(closed)return;
                string firmwareSummary=p.AutoFirmware?" FW: "+XiaomiFirmwareArchive.RequireStock(result.Analysis).ExactVersion+".":"";
                snapshot=result;
                var rows=result.Analysis.Candidates.Where(ProjectPlanner.Eligible).Select(c=>
                    new CandidateRow(c.Partition,$"{c.Partition}  ·  {(c.Role=="base"?"База":"Донор")}  ·  {c.Image!.Bytes/(1024d*1024):F1} МиБ  ·  {c.Image.Kind}",c.Image.Bytes)).ToArray();
                Candidates.ItemsSource=rows;
                if(ProjectPlanner.CanPrepare(result))Candidates.SelectAll();
                var detected=result.Analysis.Sources.Single(x=>x.Role=="stock").Properties;
                string model=AndroidSourceIdentity.Value(detected,"ro.product.model")??"";
                string manufacturer=AndroidSourceIdentity.Value(detected,"ro.product.manufacturer")??"";
                string identity=string.Join(" ",new[]{manufacturer,model}.Where(x=>x.Length!=0));
                AnalysisSummary.Text=(identity.Length>0?identity+"\n":"")+$"Устройство: {result.Analysis.Profile.Codename} · {result.Analysis.Profile.Abi}\nAndroid: {result.Analysis.Profile.BaseAndroid} → {result.Analysis.Profile.DonorAndroid}. Разделов: {rows.Length}. "+
                    (ProjectPlanner.CanPrepare(result)?"Допустимые разделы выбраны автоматически. При необходимости измените выбор.":"Необходимо устранить ошибки источников или форматов обязательных разделов.")+firmwareSummary;
                Issues.Text=string.Join("\n",result.Analysis.Issues.Select(i=>$"{i.Code}: {i.Message}").Concat(
                    result.Analysis.Candidates.Where(c=>!ProjectPlanner.Eligible(c)).Select(c=>$"{c.Partition} [{c.Role}/{c.Status}]: {c.Reason}")));
                ShowStep(2);Status.Text="Анализ завершён";
            }
            else
            {
                var current=CurrentAnalysis();var selected=Selected();
                bool export=ExportWorkspaces.IsChecked==true;
                if(stagedReview==null)
                {
                    Status.Text=current.Project.AutoFirmware?"Подготовка IMG и FW…":"Подготовка IMG…";
                    stagedReview=await cts.RunAsync(token=>ProjectPlanner.ExecuteAsync(current,selected,token));
                }
                if(closed)return;
                var prepared=stagedReview!;
                ReviewSummary.Text="IMG подготовлены: "+prepared.Directory;
                if(export)
                {
                    Status.Text="2/2: подготовка рабочих областей…";
                    var set=await cts.Run(token=>ProjectWorkspacePreparer.Prepare(prepared,current.Project.MaxBytes,token,
                        (done,total,name)=>DispatcherQueue.TryEnqueue(()=>
                        {
                            if(!closed&&operation.IsRunning&&!executed)
                                Status.Text=$"2/2: {name} · сделано {done}/{total}, осталось {total-done}";
                        })));
                    if(closed)return;
                    preparedWorkspaces=set;
                    executed=true;
                    Review.Text=ReportOutput.PreviewOnly(new{images=prepared,workspaces=set});
                    int complete=set.Partitions.Count(x=>x.Status=="workspace-complete");
                    int needsReview=set.Partitions.Count(x=>x.Status is "review-required" or "unsupported-filesystem");
                    ReviewSummary.Text=$"IMG: {prepared.Partitions.Count}; рабочие области: {complete}; требуют проверки: {needsReview}. "+set.Directory;
                    Status.Text="Подготовка завершена. Адаптация и сборка ещё не выполнены.";
                }
                else
                {
                    executed=true;
                    Review.Text=ReportOutput.PreviewOnly(prepared);
                    Status.Text="Рабочий комплект IMG подготовлен. Не для прошивки.";
                }
            }
        }
        catch(OperationCanceledException){if(!closed)Status.Text="Отменено";}
        catch(FirmwareLandingPageException error)
        {
            if(!closed)
            {
                Review.Text="Сервер вернул страницу вместо ZIP. Загрузите архив точной версии в браузере. "+
                    "Вернитесь к настройкам проекта, укажите файл в поле «Локальный ZIP FW» и повторите анализ. "+
                    "MD5 и заданный доверенный SHA-256 будут проверены при импорте.\n\n"+
                    (error.DetailsUrl?.AbsoluteUri??"Страница релиза недоступна.");
                Status.Text="Требуется ручная загрузка FW. Незавершённая загрузка сохранена, если она существовала.";
            }
        }
        catch(Exception error){if(!closed)Status.Text=error.Message;}
        finally{cts.Dispose();if(!closed)RefreshButtons();}
    }
}
