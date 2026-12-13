using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
namespace RomForge.App;

public sealed partial class ProjectWindow
{
    private TextBlock StepTitle=null!,AnalysisSummary=null!,SelectionSummary=null!,ReviewSummary=null!,Status=null!;
    private ProgressBar StepProgress=null!;
    private ScrollViewer ConfigPage=null!;
    private TextBox ProjectName=null!,ProfilePath=null!,AdapterPath=null!,BasePath=null!,DonorPath=null!,StockPath=null!,
        FirmwarePin=null!,FirmwareArchive=null!,OutputPath=null!,MaxGiB=null!,ProjectFile=null!,Issues=null!,RecipeFile=null!,Review=null!;
    private CheckBox AutoFirmware=null!,ExportWorkspaces=null!;
    private Grid SelectPage=null!,ReviewPage=null!;
    private ListView Candidates=null!;
    private Button BackButton=null!,NextButton=null!,SaveRecipeButton=null!,CancelButton=null!,PlanSuperButton=null!,BuildSuperButton=null!,AdaptButton=null!,DiagnoseButton=null!,ExportButton=null!,CompareComponentsButton=null!,RestoreAdaptationButton=null!;
    private ProgressRing Busy=null!;

    private static TextBlock Heading(string text,double size=18)=>new(){Text=text,FontSize=size,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap};
    private static TextBlock Hint(string text)
    {
        var label=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap};
        UiResources.ApplyBrush(label,"Foreground","TextFillColorSecondaryBrush");return label;
    }
    private static Border PanelCard(UIElement content)
    {
        var card=new Border{Child=content,Padding=new Thickness(16),CornerRadius=new CornerRadius(10),BorderThickness=new Thickness(1)};
        UiResources.ApplyBrush(card,"Background","CardBackgroundFillColorDefaultBrush");
        UiResources.ApplyBrush(card,"BorderBrush","CardStrokeColorDefaultBrush");return card;
    }
    private Grid PathRow(TextBox field,string tag)
    {
        var row=new Grid{ColumnSpacing=8};
        row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        row.Children.Add(field);
        bool source=tag is "base" or "donor" or "stock";
        var button=new Button{Content=source?"Папка…":"Выбрать…",Tag=tag,VerticalAlignment=VerticalAlignment.Bottom};
        Grid.SetColumn(button,1);button.Click+=Browse;row.Children.Add(button);
        if(source)
        {
            row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
            var archive=new Button{Content="Архив…",Tag=tag+"-archive",VerticalAlignment=VerticalAlignment.Bottom};
            Grid.SetColumn(archive,2);archive.Click+=Browse;row.Children.Add(archive);
        }
        return row;
    }
    private static TextBox DetailsBox()=>new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,FontFamily=new FontFamily("Consolas")};
    private static Expander More(string title,UIElement child)=>new(){Header=title,Content=child,HorizontalAlignment=HorizontalAlignment.Stretch};
    private void InitializeComponent()
    {
        var root=new Grid{Padding=new Thickness(20),RowSpacing=14};
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var header=new StackPanel{Spacing=5};
        header.Children.Add(Heading("Создание порта",28));
        header.Children.Add(Hint("Выберите источники. RomForge определит устройство и предложит разделы."));
        StepTitle=Heading("1 из 3 — Источники",16);header.Children.Add(StepTitle);
        StepProgress=new ProgressBar{Minimum=0,Maximum=3,Value=1};header.Children.Add(StepProgress);
        root.Children.Add(header);
        var host=new Grid();Grid.SetRow(host,1);root.Children.Add(host);
        ConfigPage=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var config=new StackPanel{Spacing=12};ConfigPage.Content=config;host.Children.Add(ConfigPage);
        var sources=new StackPanel{Spacing=10};
        sources.Children.Add(Heading("Исходные прошивки"));
        BasePath=new TextBox{Header="1. База для вашего устройства",PlaceholderText="ZIP / TAR / payload.bin / super.img или папка IMG"};
        sources.Children.Add(PathRow(BasePath,"base"));
        sources.Children.Add(Hint("Сохраняет аппаратную часть и ядро целевого устройства."));
        DonorPath=new TextBox{Header="2. Прошивка-донор",PlaceholderText="ZIP / TAR / payload.bin / super.img или папка IMG"};
        sources.Children.Add(PathRow(DonorPath,"donor"));
        sources.Children.Add(Hint("Из неё берутся системные компоненты."));
        StockPath=new TextBox{Header="3. Заводская прошивка устройства",PlaceholderText="ZIP / TAR / payload.bin / super.img или папка IMG"};
        sources.Children.Add(PathRow(StockPath,"stock"));
        sources.Children.Add(Hint("Нужна для проверки устройства и оригинальных компонентов."));
        sources.Children.Add(Hint("Архивы распаковываются в новую рабочую папку рядом с исходным файлом."));
        config.Children.Add(PanelCard(sources));
        var output=new StackPanel{Spacing=8};
        output.Children.Add(Heading("Результат"));
        OutputPath=new TextBox{Header="Новая папка результата",PlaceholderText="Выберите папку для сохранения"};
        output.Children.Add(PathRow(OutputPath,"output"));
        config.Children.Add(PanelCard(output));
        var advanced=new StackPanel{Spacing=9};
        ProjectName=new TextBox{Header="Название проекта",PlaceholderText="Необязательно"};
        advanced.Children.Add(ProjectName);
        ProfilePath=new TextBox{Header="Профиль устройства (необязательно)",PlaceholderText="Автоопределение"};
        advanced.Children.Add(PathRow(ProfilePath,"profile"));
        AdapterPath=new TextBox{Header="Адаптер (необязательно)",PlaceholderText="Встроенные общие правила"};
        advanced.Children.Add(PathRow(AdapterPath,"adapter"));
        MaxGiB=new TextBox{Header="Лимит результата, ГиБ",Text="32"};advanced.Children.Add(MaxGiB);
        AutoFirmware=new CheckBox{Content="Подготовить Xiaomi FW (только для совместимой стоковой ROM)"};
        advanced.Children.Add(AutoFirmware);
        FirmwarePin=new TextBox{Header="Доверенный SHA-256 FW (необязательно)"};advanced.Children.Add(FirmwarePin);
        FirmwareArchive=new TextBox{Header="Локальный ZIP FW (необязательно)"};advanced.Children.Add(PathRow(FirmwareArchive,"firmware"));
        ProjectFile=new TextBox{Header="Путь нового файла проекта (.json)"};advanced.Children.Add(ProjectFile);
        var save=new Button{Content="Сохранить проект"};save.Click+=SaveProject;advanced.Children.Add(save);
        config.Children.Add(More("Расширенные настройки",advanced));
        var open=new Button{Content="Открыть сохранённый проект…"};open.Click+=OpenProject;config.Children.Add(open);
        SelectPage=new Grid{RowSpacing=10,Visibility=Visibility.Collapsed};
        SelectPage.RowDefinitions.Add(new(){Height=GridLength.Auto});
        SelectPage.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        SelectPage.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var analysis=new StackPanel{Spacing=8};
        AnalysisSummary=Heading("",16);analysis.Children.Add(AnalysisSummary);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var all=new Button{Content="Выбрать допустимые"};all.Click+=SelectAllCandidates;actions.Children.Add(all);
        var none=new Button{Content="Снять выбор"};none.Click+=ClearCandidates;actions.Children.Add(none);
        SelectionSummary=Hint("");SelectionSummary.VerticalAlignment=VerticalAlignment.Center;actions.Children.Add(SelectionSummary);
        analysis.Children.Add(actions);SelectPage.Children.Add(PanelCard(analysis));
        Candidates=new ListView{SelectionMode=ListViewSelectionMode.Multiple,DisplayMemberPath="Label"};
        Candidates.SelectionChanged+=SelectionChanged;Grid.SetRow(Candidates,1);SelectPage.Children.Add(Candidates);
        Issues=DetailsBox();Issues.MaxHeight=180;ScrollViewer.SetVerticalScrollBarVisibility(Issues,ScrollBarVisibility.Auto);
        var issues=More("Ограничения и подробности анализа",Issues);Grid.SetRow(issues,2);SelectPage.Children.Add(issues);
        host.Children.Add(SelectPage);
        ReviewPage=new Grid{RowSpacing=10,Visibility=Visibility.Collapsed};
        ReviewPage.RowDefinitions.Add(new(){Height=GridLength.Auto});
        ReviewPage.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        var reviewHeader=new StackPanel{Spacing=8};
        ReviewSummary=Heading("Проверьте результат",18);reviewHeader.Children.Add(ReviewSummary);
        reviewHeader.Children.Add(Hint("Создаётся рабочий комплект образов для проверки. Он не разрешён к прошивке."));
        ExportWorkspaces=new CheckBox{Content="Автоматически подготовить рабочие области EXT4/EROFS",IsChecked=true};reviewHeader.Children.Add(ExportWorkspaces);
        reviewHeader.Children.Add(Hint("Лимит проекта включает IMG и содержимое рабочих областей; неполные метаданные отмечаются в отчёте."));
        PlanSuperButton=new Button{Content="Создать рецепт Super из рабочих областей…",Visibility=Visibility.Collapsed};
        PlanSuperButton.Click+=PlanSuper;reviewHeader.Children.Add(PlanSuperButton);
        BuildSuperButton=new Button{Content="Собрать экспериментальный Super…",Visibility=Visibility.Collapsed};
        BuildSuperButton.Click+=BuildSuper;
        AdaptButton=new Button{Content="Менеджер адаптации build.prop и fstab…",Visibility=Visibility.Collapsed};
        AdaptButton.Click+=AdaptProject;reviewHeader.Children.Add(AdaptButton);
        RestoreAdaptationButton=new Button{Content="Вернуть исходный рецепт",Visibility=Visibility.Collapsed};
        RestoreAdaptationButton.Click+=RestoreAdaptation;reviewHeader.Children.Add(RestoreAdaptationButton);
        DiagnoseButton=new Button{Content="Проверить совместимость проекта…",Visibility=Visibility.Collapsed};
        CompareComponentsButton=new Button{Content="Сравнить компоненты базы и донора",Visibility=Visibility.Collapsed};
        CompareComponentsButton.Click+=CompareComponents;reviewHeader.Children.Add(CompareComponentsButton);
        DiagnoseButton.Click+=DiagnoseProject;reviewHeader.Children.Add(DiagnoseButton);
        reviewHeader.Children.Add(BuildSuperButton);
        ExportButton=new Button{Content="Диагностика Super и экспорт ZIP",Visibility=Visibility.Collapsed};
        ExportButton.Click+=ExportReview;reviewHeader.Children.Add(ExportButton);
        reviewHeader.Children.Add(Hint("Для рецепта выберите RAW Super целевого устройства. Неоднозначные слоты требуют ручной настройки."));
        RecipeFile=new TextBox{Header="Путь нового рецепта (.json)"};reviewHeader.Children.Add(More("Экспорт рецепта",RecipeFile));
        ReviewPage.Children.Add(PanelCard(reviewHeader));
        Review=DetailsBox();Review.MaxHeight=420;ScrollViewer.SetVerticalScrollBarVisibility(Review,ScrollBarVisibility.Auto);
        var details=More("Технический отчёт (JSON)",Review);Grid.SetRow(details,1);ReviewPage.Children.Add(details);
        host.Children.Add(ReviewPage);
        var footer=new Grid{RowSpacing=6};
        footer.RowDefinitions.Add(new(){Height=GridLength.Auto});footer.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var statusRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        Busy=new ProgressRing{Width=18,Height=18};statusRow.Children.Add(Busy);
        Status=Hint("Готово");Status.VerticalAlignment=VerticalAlignment.Center;statusRow.Children.Add(Status);footer.Children.Add(statusRow);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8,HorizontalAlignment=HorizontalAlignment.Right};
        BackButton=new Button{Content="Назад"};BackButton.Click+=Back;buttons.Children.Add(BackButton);
        CancelButton=new Button{Content="Отмена",IsEnabled=false};CancelButton.Click+=Cancel;buttons.Children.Add(CancelButton);
        SaveRecipeButton=new Button{Content="Сохранить рецепт",Visibility=Visibility.Collapsed};SaveRecipeButton.Click+=SaveRecipe;buttons.Children.Add(SaveRecipeButton);
        NextButton=new Button{Content="Анализировать"};UiResources.ApplyStyle(NextButton,"AccentButtonStyle");NextButton.Click+=Next;buttons.Children.Add(NextButton);
        Grid.SetRow(buttons,1);footer.Children.Add(buttons);Grid.SetRow(footer,2);root.Children.Add(footer);
        Content=root;
    }
}
