using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using Autodesk.AutoCAD.ApplicationServices;
using Microsoft.Win32;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

/// <summary>
/// 全图过滤翻译 &amp; 多 DWG 文件夹后台批量翻译双页签工作台（CADTRANSLATEALL / CADTRANSLATEBATCH）。
/// </summary>
public sealed class BatchTranslationWindow : Window
{
    private readonly Document? _document;
    private readonly TabControl _tabs = new();

    // 页签 1：当前图纸全图过滤
    private readonly CheckBox _incModelCheck = new() { Content = "模型空间 (Model)", IsChecked = true, Margin = new Thickness(0, 0, 18, 6) };
    private readonly CheckBox _incLayoutsCheck = new() { Content = "全部图纸空间布局 (Layouts)", IsChecked = true, Margin = new Thickness(0, 0, 18, 6) };
    private readonly CheckBox _incBlocksCheck = new() { Content = "穿透图块定义内部静态文字", IsChecked = true, Margin = new Thickness(0, 0, 18, 6) };
    private readonly CheckBox _incTablesCheck = new() { Content = "原生表格 (ACAD_TABLE)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBox _protectedKeywordsBox = new();
    private readonly DataGrid _layerGrid = new();
    private List<LayerCheckVm> _layerRows = new();

    // 页签 2：多 DWG 文件夹后台批处理
    private readonly TextBox _sourceFolderBox = new();
    private readonly CheckBox _includeSubfoldersCheck = new() { Content = "包含全部子文件夹内的 DWG 图纸", IsChecked = true, Margin = new Thickness(0, 4, 0, 6) };
    private readonly RadioButton _safeCopyRadio = new() { Content = "安全另存至 <源目录>_Translated 子目录（推荐：原图纸 100% 零改动，保留原 DWG 版本）", GroupName = "BatchOutMode", IsChecked = true, Margin = new Thickness(0, 2, 0, 6) };
    private readonly RadioButton _overwriteBackupRadio = new() { Content = "原地更新图纸（自动将原文件备份至 <源目录>\\_Backup）", GroupName = "BatchOutMode", Margin = new Thickness(0, 0, 0, 6) };
    private readonly CheckBox _autoFixFontsCheck = new() { Content = "写回后自动检测并修复存在 ??? 问号乱码风险的文字样式（切换为安全字体）", IsChecked = true, Margin = new Thickness(0, 4, 0, 8) };
    private readonly ProgressBar _batchProgress = new() { Minimum = 0, Maximum = 100, Value = 0, Height = 10 };
    private readonly TextBlock _batchStatusText = new();
    private readonly DataGrid _batchResultGrid = new();
    private Button _preScanBatchBtn = null!;
    private Button _startBatchBtn = null!;
    private Button _cancelBatchBtn = null!;
    private Button _openOutDirBtn = null!;
    private CancellationTokenSource? _batchCts;
    private string? _lastOutputDirectory;

    private BatchTranslationWindow(Document? document, bool selectBatchTab)
    {
        _document = document;
        Title = $"全图过滤与多图纸批量翻译 - {AppVersionInfo.ProductName}";
        Width = 880;
        Height = 680;
        MinWidth = 720;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        Content = BuildContent();
        _tabs.SelectedIndex = selectBatchTab || document is null ? 1 : 0;

        Loaded += (_, _) =>
        {
            FitToWorkArea();
            PopulateInitialState();
        };
        Closing += (_, e) =>
        {
            if (_batchCts is not null)
            {
                e.Cancel = true;
                MessageBox.Show(this, "后台多图纸批处理正在运行中，请先点击“中止批处理”等待当前文件安全保存后再关闭。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
    }

    public static void ShowDialogWindow(Document? document, bool selectBatchTab)
    {
        var win = new BatchTranslationWindow(document, selectBatchTab);
        _ = new WindowInteropHelper(win) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        win.ShowDialog();
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var settings = AppSettings.Load();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var badge = UiTheme.Badge(
            $"{LanguagePairs.FormatShort(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage)} · {DrawingStandards.GetShortName(settings.Translation.DrawingStandard)} · {TranslationOutputModes.GetDisplayName(settings.Translation.OutputMode)}",
            StatusKind.Info);
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("全图智能过滤 & 多 DWG 文件夹批量翻译", 19));
        titleStack.Children.Add(UiTheme.Caption("单张图纸可按空间与图层精细过滤一键翻译；成套几十张施工图可后台免开图全局去重高速批处理。"));
        header.Children.Add(titleStack);
        root.Children.Add(header);

        _tabs.Items.Add(new TabItem { Header = "当前图纸全图过滤翻译", Content = BuildSingleDrawingTab() });
        _tabs.Items.Add(new TabItem { Header = "多 DWG 文件夹后台批量翻译", Content = BuildMultiDwgBatchTab() });
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = UiTheme.Button("关闭", (_, _) => Close(), ButtonKind.Secondary, 88);
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        footer.Children.Add(UiTheme.Caption("提示：跨图纸翻译结果会自动沉淀至持久翻译记忆库（TM），确保整套项目图纸前后台术语 100% 一致。"));
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        return root;
    }

    private UIElement BuildSingleDrawingTab()
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scopeStack = new StackPanel();
        scopeStack.Children.Add(UiTheme.Heading("1. 扫描空间与保护白名单", 14.5));
        var wrap = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        wrap.Children.Add(_incModelCheck);
        wrap.Children.Add(_incLayoutsCheck);
        wrap.Children.Add(_incBlocksCheck);
        wrap.Children.Add(_incTablesCheck);
        scopeStack.Children.Add(wrap);

        var kwRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        kwRow.Children.Add(new TextBlock
        {
            Text = "不翻译关键词/块名白名单：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 8, 0)
        });
        _protectedKeywordsBox.Height = 32;
        _protectedKeywordsBox.ToolTip = "多个关键词用逗号分隔（例如公司英文缩写、项目代号），包含这些词的图签或图块将自动保护跳过";
        kwRow.Children.Add(_protectedKeywordsBox);
        scopeStack.Children.Add(kwRow);
        grid.Children.Add(UiTheme.Card(scopeStack, new Thickness(14)));

        // 图层列表卡片
        var layerCard = new Grid();
        layerCard.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layerCard.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        layerCard.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var layerHeader = new DockPanel();
        var layerBtns = new StackPanel { Orientation = Orientation.Horizontal };
        layerBtns.Children.Add(UiTheme.Button("全选图层", (_, _) => SetAllLayers(true), ButtonKind.Secondary, 82));
        layerBtns.Children.Add(UiTheme.Button("全不选", (_, _) => SetAllLayers(false), ButtonKind.Secondary, 72));
        DockPanel.SetDock(layerBtns, Dock.Right);
        layerHeader.Children.Add(layerBtns);
        layerHeader.Children.Add(UiTheme.Heading("2. 勾选需要翻译的图层（已自动排除轴网/视口与双语专层）", 14.5));
        layerCard.Children.Add(layerHeader);

        ConfigureGrid(_layerGrid);
        _layerGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "参与翻译",
            Binding = new Binding(nameof(LayerCheckVm.IsSelected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(78)
        });
        _layerGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "图层名称",
            Binding = new Binding(nameof(LayerCheckVm.LayerName)),
            IsReadOnly = true,
            Width = new DataGridLength(1.4, DataGridLengthUnitType.Star)
        });
        _layerGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "文字/引线/图块数",
            Binding = new Binding(nameof(LayerCheckVm.TextAndBlockCount)),
            IsReadOnly = true,
            Width = new DataGridLength(135)
        });
        _layerGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "原生表格数",
            Binding = new Binding(nameof(LayerCheckVm.TableCount)),
            IsReadOnly = true,
            Width = new DataGridLength(105)
        });
        Grid.SetRow(_layerGrid, 2);
        layerCard.Children.Add(_layerGrid);

        var wrappedLayerCard = UiTheme.Card(layerCard, new Thickness(14));
        Grid.SetRow(wrappedLayerCard, 2);
        grid.Children.Add(wrappedLayerCard);

        var runBar = new DockPanel();
        var startSingleBtn = UiTheme.Button("开始当前图纸全图翻译", (_, _) => ExecuteSingleDrawingFullTranslate(), ButtonKind.Primary, 186);
        DockPanel.SetDock(startSingleBtn, Dock.Right);
        runBar.Children.Add(startSingleBtn);
        runBar.Children.Add(UiTheme.Caption("执行后将调用标准异步翻译协调器（支持实时进度浮窗、校对预览与单次 UNDO 撤回）。"));
        Grid.SetRow(runBar, 4);
        grid.Children.Add(runBar);

        return grid;
    }

    private UIElement BuildMultiDwgBatchTab()
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var cfgStack = new StackPanel();
        cfgStack.Children.Add(UiTheme.Heading("1. 选择图纸文件夹与输出方式", 14.5));
        var folderRow = new Grid { Margin = new Thickness(0, 8, 0, 6) };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        folderRow.Children.Add(new TextBlock
        {
            Text = "DWG 文件夹：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 8, 0)
        });
        _sourceFolderBox.Height = 34;
        Grid.SetColumn(_sourceFolderBox, 1);
        folderRow.Children.Add(_sourceFolderBox);

        var browseBtn = UiTheme.Button("浏览文件夹...", (_, _) => BrowseFolder(), ButtonKind.Secondary, 112);
        Grid.SetColumn(browseBtn, 2);
        folderRow.Children.Add(browseBtn);
        cfgStack.Children.Add(folderRow);

        cfgStack.Children.Add(_includeSubfoldersCheck);
        cfgStack.Children.Add(_safeCopyRadio);
        cfgStack.Children.Add(_overwriteBackupRadio);
        cfgStack.Children.Add(_autoFixFontsCheck);
        grid.Children.Add(UiTheme.Card(cfgStack, new Thickness(14)));

        // 进度与控制条
        var progStack = new StackPanel();
        var actionRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        _openOutDirBtn = UiTheme.Button("打开输出目录", (_, _) => OpenOutputFolder(), ButtonKind.Secondary, 108);
        _openOutDirBtn.IsEnabled = false;
        _preScanBatchBtn = UiTheme.Button("预估费用/续传", (_, _) => _ = PreScanMultiDwgBatchAsync(), ButtonKind.Secondary, 114);
        _preScanBatchBtn.ToolTip = "零 API 消耗扫描全部 DWG，预估去重后待译句数、Token 消耗及断点续传可复用条数";
        _cancelBatchBtn = UiTheme.Button("中止批处理", (_, _) => _batchCts?.Cancel(), ButtonKind.Danger, 96);
        _cancelBatchBtn.IsEnabled = false;
        _startBatchBtn = UiTheme.Button("开始多图纸批量翻译", (_, _) => _ = RunMultiDwgBatchAsync(), ButtonKind.Primary, 156);
        btns.Children.Add(_openOutDirBtn);
        btns.Children.Add(_preScanBatchBtn);
        btns.Children.Add(_cancelBatchBtn);
        btns.Children.Add(_startBatchBtn);
        DockPanel.SetDock(btns, Dock.Right);
        actionRow.Children.Add(btns);

        _batchStatusText.Text = "就绪：选择包含 .dwg 的项目文件夹后点击“开始多图纸后台批量翻译”。";
        _batchStatusText.Foreground = UiTheme.TextSecondary;
        _batchStatusText.VerticalAlignment = VerticalAlignment.Center;
        _batchStatusText.TextWrapping = TextWrapping.Wrap;
        actionRow.Children.Add(_batchStatusText);
        progStack.Children.Add(actionRow);
        progStack.Children.Add(_batchProgress);

        var progCard = UiTheme.Card(progStack, new Thickness(14));
        Grid.SetRow(progCard, 2);
        grid.Children.Add(progCard);

        // 结果表格
        ConfigureGrid(_batchResultGrid);
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "图纸文件名", Binding = new Binding(nameof(BatchFileResult.FileName)), IsReadOnly = true, Width = new DataGridLength(190) });
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "写回文字数", Binding = new Binding(nameof(BatchFileResult.AppliedTextCount)), IsReadOnly = true, Width = new DataGridLength(90) });
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "写回表格格数", Binding = new Binding(nameof(BatchFileResult.AppliedTableCellCount)), IsReadOnly = true, Width = new DataGridLength(98) });
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "修复字体数", Binding = new Binding(nameof(BatchFileResult.FixedFontStyleCount)), IsReadOnly = true, Width = new DataGridLength(86) });
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "耗时(s)", Binding = new Binding(nameof(BatchFileResult.ElapsedSeconds)), IsReadOnly = true, Width = new DataGridLength(72) });
        _batchResultGrid.Columns.Add(new DataGridTextColumn { Header = "处理结果与输出路径", Binding = new Binding(nameof(BatchFileResult.StatusMessage)), IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });

        var resCard = UiTheme.Card(_batchResultGrid, new Thickness(10));
        Grid.SetRow(resCard, 4);
        grid.Children.Add(resCard);

        return grid;
    }

    private static void ConfigureGrid(DataGrid dg)
    {
        dg.AutoGenerateColumns = false;
        dg.CanUserAddRows = false;
        dg.CanUserDeleteRows = false;
        dg.HeadersVisibility = DataGridHeadersVisibility.Column;
        dg.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        dg.HorizontalGridLinesBrush = UiTheme.Border;
        dg.BorderBrush = UiTheme.Border;
        dg.BorderThickness = new Thickness(1);
        dg.RowBackground = UiTheme.Surface;
        dg.AlternatingRowBackground = UiTheme.SurfaceMuted;
        dg.RowHeight = 31;
    }

    private void PopulateInitialState()
    {
        var settings = AppSettings.Load();
        _incBlocksCheck.IsChecked = settings.Translation.PenetrateBlockDefinitions;
        _protectedKeywordsBox.Text = settings.Translation.ProtectedKeywords ?? string.Empty;

        if (_document is not null && TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            try
            {
                using (_document.LockDocument())
                {
                    var stats = FullDrawingTranslationService.InspectDrawingLayers(_document.Database);
                    _layerRows = stats.Select(s => new LayerCheckVm(s)).ToList();
                    _layerGrid.ItemsSource = _layerRows;
                }

                var docPath = _document.Name;
                if (!string.IsNullOrWhiteSpace(docPath) && Path.IsPathRooted(docPath))
                {
                    var folder = Path.GetDirectoryName(docPath);
                    if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    {
                        _sourceFolderBox.Text = folder;
                    }
                }
            }
            catch { }
        }
    }

    private void SetAllLayers(bool selected)
    {
        foreach (var r in _layerRows)
        {
            r.IsSelected = selected;
        }
    }

    private void ExecuteSingleDrawingFullTranslate()
    {
        // CADTRANSLATEALL 本身作为同步模态命令运行，允许当前命令活跃状态
        if (_document is null || !TranslationSessionRegistry.IsDocumentReadyForWrite(_document, allowActiveCommand: true))
        {
            MessageBox.Show(this, "当前没有可用的活动图纸，请先打开图纸或等待现有翻译任务结束。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var allowedLayers = new HashSet<string>(_layerRows.Where(r => r.IsSelected).Select(r => r.LayerName), StringComparer.OrdinalIgnoreCase);
        if (_layerRows.Count > 0 && allowedLayers.Count == 0)
        {
            MessageBox.Show(this, "请至少勾选一个需要翻译的图层。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 同步保存图块穿透与保护词配置（完整保留其他所有 TranslationSettings 字段）
        var current = AppSettings.Load();
        var updatedSettings = new AppSettings
        {
            Provider = current.Provider,
            Layout = current.Layout,
            Privacy = current.Privacy,
            GlossaryPath = current.GlossaryPath,
            Translation = new TranslationSettings
            {
                BatchSize = current.Translation.BatchSize,
                MaxConcurrentRequests = current.Translation.MaxConcurrentRequests,
                MaxRetries = current.Translation.MaxRetries,
                RetryBaseDelayMs = current.Translation.RetryBaseDelayMs,
                UseGlossaryConstraints = current.Translation.UseGlossaryConstraints,
                GlossaryMode = current.Translation.GlossaryMode,
                UseExactGlossaryFastPath = current.Translation.UseExactGlossaryFastPath,
                UseTranslationMemory = current.Translation.UseTranslationMemory,
                MergeBrokenLinesInNormalMode = current.Translation.MergeBrokenLinesInNormalMode,
                Discipline = current.Translation.Discipline,
                DrawingStandard = current.Translation.DrawingStandard,
                UsUppercaseStyle = current.Translation.UsUppercaseStyle,
                OutputMode = current.Translation.OutputMode,
                SkipNonTranslatableCodes = current.Translation.SkipNonTranslatableCodes,
                IncludeMLeaders = current.Translation.IncludeMLeaders,
                IncludeBlockAttributes = current.Translation.IncludeBlockAttributes,
                PenetrateBlockDefinitions = _incBlocksCheck.IsChecked == true,
                ClonePenetratedBlocksLocally = current.Translation.ClonePenetratedBlocksLocally,
                ProtectedKeywords = (_protectedKeywordsBox.Text ?? string.Empty).Trim(),
                OfflineUnmatchedPolicy = current.Translation.OfflineUnmatchedPolicy,
                IncludeDimensions = current.Translation.IncludeDimensions,
                ShowProgressWindow = current.Translation.ShowProgressWindow,
                PreviewBeforeApply = current.Translation.PreviewBeforeApply
            }
        };
        AppSettings.Save(updatedSettings);

        FullDrawingCollectionResult collected;
        using (_document.LockDocument())
        {
            collected = FullDrawingTranslationService.CollectFilteredEntities(
                _document.Database,
                new FullDrawingFilterOptions(
                    IncludeModelSpace: _incModelCheck.IsChecked == true,
                    IncludePaperLayouts: _incLayoutsCheck.IsChecked == true,
                    IncludePenetratedBlocks: _incBlocksCheck.IsChecked == true,
                    IncludeNativeTables: _incTablesCheck.IsChecked == true,
                    AllowedLayers: allowedLayers,
                    ProtectedKeywords: updatedSettings.Translation.ProtectedKeywords),
                updatedSettings.Translation);
        }

        if (collected.TextAndBlockIds.Count == 0 && collected.TableIds.Count == 0)
        {
            MessageBox.Show(this, "所选空间与图层中没有找到可翻译的文字、图块或表格对象。", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DialogResult = true;
        Close();

        if (collected.TextAndBlockIds.Count > 0)
        {
            Action? chainTables = collected.TableIds.Count > 0
                ? () => TableTranslationCoordinator.Run(_document, collected.TableIds)
                : null;
            TranslationCoordinator.Run(_document, collected.TextAndBlockIds, TranslationMode.NormalText, onSessionCompleted: chainTables);
            if (collected.TableIds.Count > 0)
            {
                _document.Editor.WriteMessage($"\n已启动全图 {collected.TextAndBlockIds.Count} 个文字/图块对象的翻译，完成后将自动衔接翻译其余 {collected.TableIds.Count} 张原生表格。\n");
            }
        }
        else if (collected.TableIds.Count > 0)
        {
            TableTranslationCoordinator.Run(_document, collected.TableIds);
        }
    }

    private void BrowseFolder()
    {
        // 使用 WPF 原生 OpenFileDialog 免引用 WinForms 实现零依赖文件夹选择
        var dlg = new OpenFileDialog
        {
            Title = "进入目标图纸文件夹后直接点击“打开”即可选定该目录",
            Filter = "DWG 图纸文件夹|*.dwg|所有文件|*.*",
            CheckFileExists = false,
            CheckPathExists = true,
            ValidateNames = false,
            FileName = "选择此文件夹"
        };
        if (!string.IsNullOrWhiteSpace(_sourceFolderBox.Text) && Directory.Exists(_sourceFolderBox.Text))
        {
            dlg.InitialDirectory = _sourceFolderBox.Text;
        }

        if (dlg.ShowDialog(this) == true)
        {
            var picked = Path.GetDirectoryName(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(picked) && Directory.Exists(picked))
            {
                _sourceFolderBox.Text = picked;
            }
        }
    }

    private async Task PreScanMultiDwgBatchAsync()
    {
        var folder = (_sourceFolderBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show(this, "请先选择有效的 DWG 图纸源文件夹。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _batchCts = new CancellationTokenSource();
        _preScanBatchBtn.IsEnabled = false;
        _startBatchBtn.IsEnabled = false;
        _cancelBatchBtn.IsEnabled = true;
        _batchProgress.Value = 2;

        try
        {
            var options = new BatchTranslationJobOptions(
                SourceFolder: folder,
                IncludeSubfolders: _includeSubfoldersCheck.IsChecked == true,
                OverwriteWithBackup: _overwriteBackupRadio.IsChecked == true,
                OutputFolder: folder.TrimEnd('\\', '/') + "_Translated",
                AutoFixShxFontRisks: _autoFixFontsCheck.IsChecked == true,
                Settings: AppSettings.Load());

            var pre = await SideDatabaseBatchProcessor.PreScanBatchAsync(
                Dispatcher,
                options,
                (msg, step, total) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _batchStatusText.Foreground = UiTheme.TextSecondary;
                        _batchStatusText.Text = msg;
                        _batchProgress.Maximum = Math.Max(1, total);
                        _batchProgress.Value = Math.Min(total, Math.Max(1, step));
                    }));
                },
                _batchCts.Token);

            _batchProgress.Value = _batchProgress.Maximum;
            _batchStatusText.Foreground = UiTheme.AccentText;
            var resumePart = pre.CheckpointRestoredCount > 0 ? $"，断点续传可免重译 {pre.CheckpointRestoredCount} 句" : string.Empty;
            _batchStatusText.Text =
                $"预估完成：{pre.ReadableFiles}/{pre.TotalFiles} 张图纸，共 {pre.TotalTextAndCellInstances} 处文字 → 全局去重 {pre.UniquePhrasesCount} 句（本地秒中 {pre.LocalFastPathHits} 句{resumePart}，待请求 API {pre.PendingApiPhrases} 句 / 约 {pre.EstimatedApiBatches} 批，预估输入 {pre.EstimatedInputTokens:N0} + 输出 {pre.EstimatedOutputTokens:N0} Tokens）。";
        }
        catch (OperationCanceledException)
        {
            _batchStatusText.Foreground = UiTheme.Warning;
            _batchStatusText.Text = "预估扫描已取消。";
        }
        catch (Exception ex)
        {
            _batchStatusText.Foreground = UiTheme.Danger;
            _batchStatusText.Text = $"预估扫描失败：{ex.Message}";
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            _preScanBatchBtn.IsEnabled = true;
            _startBatchBtn.IsEnabled = true;
            _cancelBatchBtn.IsEnabled = false;
        }
    }

    private async Task RunMultiDwgBatchAsync()
    {
        var folder = (_sourceFolderBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show(this, "请先选择有效的 DWG 图纸源文件夹。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var settings = AppSettings.Load();
        try
        {
            ProviderValidation.ValidateAndGetApiKey(settings);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _batchCts = new CancellationTokenSource();
        _preScanBatchBtn.IsEnabled = false;
        _startBatchBtn.IsEnabled = false;
        _cancelBatchBtn.IsEnabled = true;
        _openOutDirBtn.IsEnabled = false;
        _batchProgress.Value = 2;
        _batchResultGrid.ItemsSource = null;

        try
        {
            var options = new BatchTranslationJobOptions(
                SourceFolder: folder,
                IncludeSubfolders: _includeSubfoldersCheck.IsChecked == true,
                OverwriteWithBackup: _overwriteBackupRadio.IsChecked == true,
                OutputFolder: folder.TrimEnd('\\', '/') + "_Translated",
                AutoFixShxFontRisks: _autoFixFontsCheck.IsChecked == true,
                Settings: settings);

            var summary = await SideDatabaseBatchProcessor.RunBatchAsync(
                Dispatcher,
                options,
                (msg, step, total) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _batchStatusText.Text = msg;
                        _batchProgress.Maximum = Math.Max(1, total);
                        _batchProgress.Value = Math.Min(total, Math.Max(1, step));
                    }));
                },
                _batchCts.Token);

            _lastOutputDirectory = summary.OutputDirectory;
            _openOutDirBtn.IsEnabled = Directory.Exists(summary.OutputDirectory);
            _batchProgress.Value = _batchProgress.Maximum;
            _batchResultGrid.ItemsSource = summary.FileResults;
            _batchStatusText.Foreground = summary.FailedFiles == 0 && summary.FailedApiChunks == 0 ? UiTheme.Success : UiTheme.Warning;
            var resumeInfo = summary.CheckpointRestoredCount > 0 ? $"，断点续传 {summary.CheckpointRestoredCount} 句" : string.Empty;
            var failedChunkInfo = summary.FailedApiChunks > 0 ? $"（{summary.FailedApiChunks} 个 API 批次失败，已保留断点，重跑可自动续传）" : string.Empty;
            _batchStatusText.Text =
                $"批处理完成！成功 {summary.SucceededFiles}/{summary.TotalFiles} 张，写回 {summary.TotalAppliedItems} 处（去重 {summary.UniquePhrasesCount} 句，秒中 {summary.MemoryAndGlossaryHits} 句{resumeInfo}）。{failedChunkInfo}已生成汇总报告 Excel。";
        }
        catch (OperationCanceledException)
        {
            _batchStatusText.Foreground = UiTheme.Warning;
            _batchStatusText.Text = "批量翻译已由用户安全中止（已完成批次已写入断点续传缓存，重跑将自动复用免重复计费）。";
        }
        catch (Exception ex)
        {
            _batchStatusText.Foreground = UiTheme.Danger;
            _batchStatusText.Text = $"批处理失败：{ex.Message}";
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            _preScanBatchBtn.IsEnabled = true;
            _startBatchBtn.IsEnabled = true;
            _cancelBatchBtn.IsEnabled = false;
        }
    }

    private void OpenOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(_lastOutputDirectory) && Directory.Exists(_lastOutputDirectory))
        {
            try { Process.Start(new ProcessStartInfo { FileName = _lastOutputDirectory, UseShellExecute = true }); } catch { }
        }
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }

    private sealed class LayerCheckVm : INotifyPropertyChanged
    {
        private bool _isSelected;
        public LayerCheckVm(DrawingLayerStat stat)
        {
            LayerName = stat.LayerName;
            TextAndBlockCount = stat.TextAndBlockCount;
            TableCount = stat.TableCount;
            _isSelected = stat.DefaultSelected;
        }

        public string LayerName { get; }
        public int TextAndBlockCount { get; }
        public int TableCount { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
