using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Microsoft.Win32;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

/// <summary>
/// 出图前非模态浮动质检工作台（命令 CADTRANSLATEQA）：
/// - 页签一：全图漏译与源语言残留雷达（单击定位自动切换空间/布局 + 勾选一键补译 + 双击直接手改写回）；
/// - 页签二：SHX 字体问号（???）乱码风险检测与一键安全修复。
/// </summary>
public sealed class DrawingQaWindow : Window
{
    private static readonly Dictionary<Document, DrawingQaWindow> OpenWindows = new();
    private static bool _docDestroyHooked;

    private readonly Document _document;
    private readonly TextBlock _summaryBadge = new();
    private readonly TextBlock _feedbackText = new();
    private readonly Border _feedbackBorder = new();
    private readonly TextBox _searchBox = new();
    private readonly DataGrid _untranslatedGrid = new();
    private readonly DataGrid _fontGrid = new();
    private readonly DataGrid _overlapGrid = new();
    private readonly TabItem _tabUntranslated = new();
    private readonly TabItem _tabFonts = new();
    private readonly TabItem _tabOverlaps = new();

    private QaScanReport? _lastReport;
    private List<UntranslatedRowVm> _untranslatedRows = new();
    private List<FontRiskRowVm> _fontRows = new();
    private List<OverlapRowVm> _overlapRows = new();
    private bool _closingFromHost;

    private DrawingQaWindow(Document document)
    {
        _document = document;
        var docTitle = Path.GetFileName(document.Name ?? "当前图纸");
        Title = $"出图质检雷达 - {docTitle} - {AppVersionInfo.ProductName}";
        Width = 1140;
        Height = 680;
        MinWidth = 860;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        Content = BuildContent();
        Loaded += (_, _) =>
        {
            FitToWorkArea();
            RunScan();
        };
        Closed += (_, _) => OpenWindows.Remove(_document);
    }

    public static void ShowForDocument(Document document)
    {
        EnsureDocDestroyHook();
        if (OpenWindows.TryGetValue(document, out var existing))
        {
            try
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }
                existing.RunScan();
                existing.Activate();
                return;
            }
            catch
            {
                OpenWindows.Remove(document);
            }
        }

        var win = new DrawingQaWindow(document);
        _ = new WindowInteropHelper(win) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        OpenWindows[document] = win;
        win.Show();
    }

    public static void CloseAll()
    {
        foreach (var win in OpenWindows.Values.ToArray())
        {
            try
            {
                win._closingFromHost = true;
                win.Close();
            }
            catch { }
        }
        OpenWindows.Clear();

        if (_docDestroyHooked)
        {
            try { AcadApp.DocumentManager.DocumentToBeDestroyed -= OnDocumentToBeDestroyed; } catch { }
            _docDestroyHooked = false;
        }
    }

    private static void EnsureDocDestroyHook()
    {
        if (_docDestroyHooked) return;
        try
        {
            AcadApp.DocumentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
            _docDestroyHooked = true;
        }
        catch { }
    }

    private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
    {
        if (e.Document is not null && OpenWindows.TryGetValue(e.Document, out var win))
        {
            OpenWindows.Remove(e.Document);
            try
            {
                win.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        win._closingFromHost = true;
                        win.Close();
                    }
                    catch { }
                }));
            }
            catch { }
        }
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部栏
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rescanBtn = UiTheme.Button("重新扫描全图", (_, _) => RunScan(), ButtonKind.Primary, 118);
        var exportBtn = UiTheme.Button("导出质检报告 (.xlsx)", (_, _) => ExportReport(), ButtonKind.Secondary, 152);
        exportBtn.Margin = new Thickness(8, 0, 0, 0);
        rightBtns.Children.Add(rescanBtn);
        rightBtns.Children.Add(exportBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("出图前质检雷达（漏译定位 + SHX 字体防问号 + 文字压盖碰撞）", 19));
        titleStack.Children.Add(UiTheme.Caption("一键扫描全空间漏译残留、SHX 字体问号乱码风险及译后文字压盖碰撞，支持跨布局缩放定位与一键避让修复。"));
        header.Children.Add(titleStack);
        root.Children.Add(header);

        // 统计与状态提示条
        var statusBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _summaryBadge.FontWeight = FontWeights.SemiBold;
        _summaryBadge.Foreground = UiTheme.Accent;
        _summaryBadge.VerticalAlignment = VerticalAlignment.Center;
        statusBar.Children.Add(_summaryBadge);

        _feedbackBorder.CornerRadius = new CornerRadius(6);
        _feedbackBorder.Padding = new Thickness(10, 4, 10, 4);
        _feedbackBorder.Margin = new Thickness(14, 0, 0, 0);
        _feedbackBorder.Background = UiTheme.SurfaceMuted;
        _feedbackBorder.BorderBrush = UiTheme.Border;
        _feedbackBorder.BorderThickness = new Thickness(1);
        _feedbackText.FontSize = 12;
        _feedbackText.Foreground = UiTheme.TextPrimary;
        _feedbackText.Text = "点击表格任意行可在 CAD 中自动切换布局并缩放定位。";
        _feedbackBorder.Child = _feedbackText;
        statusBar.Children.Add(_feedbackBorder);
        Grid.SetRow(statusBar, 1);
        root.Children.Add(statusBar);

        // 双页签工作台
        var tabs = new TabControl
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };

        _tabUntranslated.Header = "漏译与源语言残留扫描 (0)";
        _tabUntranslated.Content = BuildUntranslatedTab();

        _tabFonts.Header = "SHX 字体 ??? 乱码检测与修复 (0)";
        _tabFonts.Content = BuildFontsTab();

        _tabOverlaps.Header = "文字压盖与重叠碰撞检测 (0)";
        _tabOverlaps.Content = BuildOverlapsTab();

        tabs.Items.Add(_tabUntranslated);
        tabs.Items.Add(_tabFonts);
        tabs.Items.Add(_tabOverlaps);
        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        // 底部关闭栏
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var closeBtn = UiTheme.Button("关闭窗口", (_, _) => Close(), ButtonKind.Secondary, 96);
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        footer.Children.Add(UiTheme.Caption("提示：本窗口为非模态浮动工作台，无需关闭即可直接在 CAD 视图中缩放查看或编辑图形；所有修复均支持 Ctrl+Z / UNDO 撤销。"));
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        return root;
    }

    private UIElement BuildUntranslatedTab()
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var selectAllBtn = UiTheme.Button("全选", (_, _) => SetAllUntranslatedChecked(true), ButtonKind.Secondary, 68);
        var selectNoneBtn = UiTheme.Button("全不选", (_, _) => SetAllUntranslatedChecked(false), ButtonKind.Secondary, 74);
        selectNoneBtn.Margin = new Thickness(6, 0, 0, 0);
        var locateBtn = UiTheme.Button("定位当前行", (_, _) => LocateSelectedRow(), ButtonKind.Secondary, 96);
        locateBtn.Margin = new Thickness(10, 0, 0, 0);
        var saveInlineBtn = UiTheme.Button("写回手改内容", (_, _) => ApplyManualEdits(), ButtonKind.Secondary, 112);
        saveInlineBtn.Margin = new Thickness(6, 0, 0, 0);
        var retranslateBtn = UiTheme.Button("一键补译勾选条目", (_, _) => RetranslateCheckedItems(), ButtonKind.Primary, 142);
        retranslateBtn.Margin = new Thickness(8, 0, 0, 0);

        actions.Children.Add(selectAllBtn);
        actions.Children.Add(selectNoneBtn);
        actions.Children.Add(locateBtn);
        actions.Children.Add(saveInlineBtn);
        actions.Children.Add(retranslateBtn);
        DockPanel.SetDock(actions, Dock.Right);
        bar.Children.Add(actions);

        var searchRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchRow.Children.Add(new TextBlock
        {
            Text = "筛选关键词：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 6, 0)
        });
        _searchBox.Height = 32;
        _searchBox.Width = 240;
        _searchBox.TextChanged += (_, _) => RefreshUntranslatedFilter();
        searchRow.Children.Add(_searchBox);
        bar.Children.Add(searchRow);
        grid.Children.Add(bar);

        ConfigureDataGridBase(_untranslatedGrid);
        _untranslatedGrid.MouseDoubleClick += (_, _) =>
        {
            if (_untranslatedGrid.CurrentColumn is DataGridColumn col && !col.IsReadOnly)
            {
                return;
            }
            LocateSelectedRow();
        };

        _untranslatedGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "勾选",
            Binding = new Binding(nameof(UntranslatedRowVm.IsSelected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(52)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "空间 / 图块",
            Binding = new Binding(nameof(UntranslatedRowVm.SpaceOrBlockLabel)),
            IsReadOnly = true,
            Width = new DataGridLength(135)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "图层",
            Binding = new Binding(nameof(UntranslatedRowVm.Layer)),
            IsReadOnly = true,
            Width = new DataGridLength(120)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "对象类型",
            Binding = new Binding(nameof(UntranslatedRowVm.ObjectType)),
            IsReadOnly = true,
            Width = new DataGridLength(125)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "句柄",
            Binding = new Binding(nameof(UntranslatedRowVm.Handle)),
            IsReadOnly = true,
            Width = new DataGridLength(80)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "当前未译内容（双击定位 / 右侧可直接手改）",
            Binding = new Binding(nameof(UntranslatedRowVm.DisplayPreview)),
            IsReadOnly = true,
            Width = new DataGridLength(1.2, DataGridLengthUnitType.Star)
        });
        _untranslatedGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "手动补译写回（填入后点“写回手改内容”）",
            Binding = new Binding(nameof(UntranslatedRowVm.ManualFixText)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            IsReadOnly = false,
            Width = new DataGridLength(1.1, DataGridLengthUnitType.Star)
        });
        _untranslatedGrid.Columns.Add(CreateLocateButtonColumn("定位", "在 AutoCAD 视口中居中缩放并高亮该漏译图元", OnUntranslatedRowLocateClick, 64));

        var tableBorder = new Border
        {
            BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Background = UiTheme.Surface,
            Child = _untranslatedGrid
        };
        Grid.SetRow(tableBorder, 1);
        grid.Children.Add(tableBorder);
        return grid;
    }

    private UIElement BuildFontsTab()
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var fontActions = new StackPanel { Orientation = Orientation.Horizontal };
        var locateFontBtn = UiTheme.Button("定位样例图元", (_, _) => LocateSelectedFontSample(), ButtonKind.Secondary, 108);
        locateFontBtn.ToolTip = "在图纸中定位并高亮使用该风险文字样式的一处样例文字";
        var fixBtn = UiTheme.Button("一键修复勾选样式防 ??? 乱码", (_, _) => FixCheckedFontStyles(), ButtonKind.Primary, 210);
        fixBtn.Margin = new Thickness(8, 0, 0, 0);
        fontActions.Children.Add(locateFontBtn);
        fontActions.Children.Add(fixBtn);
        DockPanel.SetDock(fontActions, Dock.Right);
        bar.Children.Add(fontActions);
        bar.Children.Add(UiTheme.Caption("说明：当单字节 SHX 未配大字体却包含中文，或国产大字体包含俄文时，外方打开图纸会显示为满屏 ??? 问号。下方可直接选择推荐安全字体一键修复。"));
        grid.Children.Add(bar);

        ConfigureDataGridBase(_fontGrid);
        _fontGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "勾选",
            Binding = new Binding(nameof(FontRiskRowVm.IsSelected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(52)
        });
        _fontGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "风险等级",
            Binding = new Binding(nameof(FontRiskRowVm.Severity)),
            IsReadOnly = true,
            Width = new DataGridLength(76)
        });
        _fontGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "文字样式名",
            Binding = new Binding(nameof(FontRiskRowVm.StyleName)),
            IsReadOnly = true,
            Width = new DataGridLength(130)
        });
        _fontGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "当前字体配置",
            Binding = new Binding(nameof(FontRiskRowVm.CurrentFontSummary)),
            IsReadOnly = true,
            Width = new DataGridLength(210)
        });
        _fontGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "引用处数",
            Binding = new Binding(nameof(FontRiskRowVm.ReferencedEntityCount)),
            IsReadOnly = true,
            Width = new DataGridLength(78)
        });
        _fontGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "风险原因与影响",
            Binding = new Binding(nameof(FontRiskRowVm.Reason)),
            IsReadOnly = true,
            Width = new DataGridLength(1.5, DataGridLengthUnitType.Star)
        });
        _fontGrid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "目标安全字体（可切换）",
            ItemsSource = new[] { "Microsoft YaHei", "SimSun", "Arial", "Arial Unicode MS", "SimHei" },
            SelectedItemBinding = new Binding(nameof(FontRiskRowVm.TargetTypeFace)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(165)
        });
        _fontGrid.Columns.Add(CreateLocateButtonColumn("定位样例", "在图纸中缩放定位使用该文字样式的样例图元", OnFontRowLocateClick, 78));

        var tableBorder = new Border
        {
            BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Background = UiTheme.Surface,
            Child = _fontGrid
        };
        Grid.SetRow(tableBorder, 1);
        grid.Children.Add(tableBorder);
        return grid;
    }

    private UIElement BuildOverlapsTab()
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var locatePairBtn = UiTheme.Button("定位碰撞对", (_, _) => LocateSelectedOverlap(), ButtonKind.Secondary, 100);
        var fixCheckedBtn = UiTheme.Button("一键缩宽避让勾选条目", (_, _) => AutoFixCheckedOverlaps(), ButtonKind.Primary, 174);
        fixCheckedBtn.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(locatePairBtn);
        actions.Children.Add(fixCheckedBtn);
        DockPanel.SetDock(actions, Dock.Right);
        bar.Children.Add(actions);
        bar.Children.Add(UiTheme.Caption("说明：基于可见文字真实几何包围盒自动识别翻译后变长引发的叠字碰撞；点「定位」可同时高亮一对碰撞文字，点「避让」自动缩窄宽因子或字高。"));
        grid.Children.Add(bar);

        ConfigureDataGridBase(_overlapGrid);
        _overlapGrid.MouseDoubleClick += (_, _) => LocateSelectedOverlap();
        _overlapGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "勾选",
            Binding = new Binding(nameof(OverlapRowVm.IsSelected)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = new DataGridLength(52)
        });
        _overlapGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "严重度",
            Binding = new Binding(nameof(OverlapRowVm.Severity)),
            IsReadOnly = true,
            Width = new DataGridLength(78)
        });
        _overlapGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "重叠率",
            Binding = new Binding(nameof(OverlapRowVm.OverlapPercent)),
            IsReadOnly = true,
            Width = new DataGridLength(64)
        });
        _overlapGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "空间 / 图层",
            Binding = new Binding(nameof(OverlapRowVm.SpaceAndLayer)),
            IsReadOnly = true,
            Width = new DataGridLength(145)
        });
        _overlapGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "主文字内容（将优先调整）",
            Binding = new Binding(nameof(OverlapRowVm.PrimaryPreview)),
            IsReadOnly = true,
            Width = new DataGridLength(1.1, DataGridLengthUnitType.Star)
        });
        _overlapGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "被压盖对象内容",
            Binding = new Binding(nameof(OverlapRowVm.CollidingPreview)),
            IsReadOnly = true,
            Width = new DataGridLength(1.0, DataGridLengthUnitType.Star)
        });
        _overlapGrid.Columns.Add(CreateLocateButtonColumn("定位", "在 AutoCAD 视口中居中缩放并同时高亮碰撞双方文字", OnOverlapRowLocateClick, 64));
        _overlapGrid.Columns.Add(CreateActionButtonColumn("避让", "一键缩窄该文字宽度因子或字高以消除叠字碰撞", OnOverlapRowFixClick, 64));

        var tableBorder = new Border
        {
            BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Background = UiTheme.Surface,
            Child = _overlapGrid
        };
        Grid.SetRow(tableBorder, 1);
        grid.Children.Add(tableBorder);
        return grid;
    }

    private static void ConfigureDataGridBase(DataGrid dg)
    {
        dg.AutoGenerateColumns = false;
        dg.CanUserAddRows = false;
        dg.CanUserDeleteRows = false;
        dg.HeadersVisibility = DataGridHeadersVisibility.Column;
        dg.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        dg.HorizontalGridLinesBrush = UiTheme.Border;
        dg.RowBackground = UiTheme.Surface;
        dg.AlternatingRowBackground = UiTheme.SurfaceMuted;
        dg.BorderThickness = new Thickness(0);
        dg.RowHeight = 32;
        dg.SelectionMode = DataGridSelectionMode.Single;
    }

    private void RunScan()
    {
        if (_closingFromHost || !TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            return;
        }

        try
        {
            var settings = AppSettings.Load();
            using (_document.LockDocument())
            {
                _lastReport = DrawingQaService.ScanDatabase(_document.Database, settings);
            }

            _untranslatedRows = _lastReport.UntranslatedItems.Select(x => new UntranslatedRowVm(x)).ToList();
            _fontRows = _lastReport.FontIssues.Select(x => new FontRiskRowVm(x)).ToList();
            _overlapRows = _lastReport.SafeOverlapIssues.Select(x => new OverlapRowVm(x)).ToList();

            _tabUntranslated.Header = $"漏译与源语言残留扫描 ({_untranslatedRows.Count})";
            _tabFonts.Header = $"SHX 字体 ??? 乱码检测与修复 ({_fontRows.Count})";
            _tabOverlaps.Header = $"文字压盖与重叠碰撞检测 ({_overlapRows.Count})";
            _summaryBadge.Text = $"已扫文字 {_lastReport.TotalScannedTextCount} 处  |  疑似漏译 {_untranslatedRows.Count} 处  |  字体风险 {_fontRows.Count} 个  |  压盖碰撞 {_overlapRows.Count} 组";

            RefreshUntranslatedFilter();
            _fontGrid.ItemsSource = _fontRows;
            _overlapGrid.ItemsSource = _overlapRows;

            if (_untranslatedRows.Count == 0 && _fontRows.Count == 0 && _overlapRows.Count == 0)
            {
                SetFeedback("恭喜！全图未发现漏译残留、字体乱码风险或文字压盖碰撞，可放心出图。", isSuccess: true);
            }
            else
            {
                SetFeedback($"扫描完成：发现 {_untranslatedRows.Count} 处疑似漏译、{_fontRows.Count} 个字体风险与 {_overlapRows.Count} 组压盖碰撞。", isSuccess: false);
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"质检扫描异常：{ex.Message}", isSuccess: false);
        }
    }

    private void RefreshUntranslatedFilter()
    {
        var kw = (_searchBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(kw))
        {
            _untranslatedGrid.ItemsSource = _untranslatedRows;
            return;
        }

        _untranslatedGrid.ItemsSource = _untranslatedRows
            .Where(r =>
                RuntimeCompatibility.Contains(r.DisplayPreview, kw, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Layer, kw, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.SpaceOrBlockLabel, kw, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Handle, kw, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void SetAllUntranslatedChecked(bool value)
    {
        if (_untranslatedGrid.ItemsSource is IEnumerable<UntranslatedRowVm> visible)
        {
            foreach (var row in visible)
            {
                row.IsSelected = value;
            }
        }
    }

    private static DataGridTemplateColumn CreateLocateButtonColumn(
        string buttonText,
        string tooltip,
        RoutedEventHandler clickHandler,
        double width)
    {
        var template = new DataTemplate();
        var btnFactory = new FrameworkElementFactory(typeof(Button));
        btnFactory.SetValue(Button.ContentProperty, buttonText);
        btnFactory.SetValue(Button.HeightProperty, 24.0);
        btnFactory.SetValue(Button.MinWidthProperty, width - 16);
        btnFactory.SetValue(Button.FontSizeProperty, 11.5);
        btnFactory.SetValue(Button.PaddingProperty, new Thickness(7, 0, 7, 0));
        btnFactory.SetValue(Button.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        btnFactory.SetValue(Button.VerticalAlignmentProperty, VerticalAlignment.Center);
        btnFactory.SetValue(Button.BackgroundProperty, UiTheme.Surface);
        btnFactory.SetValue(Button.ForegroundProperty, UiTheme.TextPrimary);
        btnFactory.SetValue(Button.BorderBrushProperty, UiTheme.BorderStrong);
        btnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        btnFactory.SetValue(Button.ToolTipProperty, tooltip);
        btnFactory.AddHandler(Button.ClickEvent, clickHandler);
        template.VisualTree = btnFactory;

        return new DataGridTemplateColumn
        {
            Header = "定位",
            Width = new DataGridLength(width),
            IsReadOnly = true,
            CellTemplate = template
        };
    }

    private static DataGridTemplateColumn CreateActionButtonColumn(
        string buttonText,
        string tooltip,
        RoutedEventHandler clickHandler,
        double width)
    {
        var template = new DataTemplate();
        var btnFactory = new FrameworkElementFactory(typeof(Button));
        btnFactory.SetValue(Button.ContentProperty, buttonText);
        btnFactory.SetValue(Button.HeightProperty, 24.0);
        btnFactory.SetValue(Button.MinWidthProperty, width - 16);
        btnFactory.SetValue(Button.FontSizeProperty, 11.5);
        btnFactory.SetValue(Button.PaddingProperty, new Thickness(7, 0, 7, 0));
        btnFactory.SetValue(Button.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        btnFactory.SetValue(Button.VerticalAlignmentProperty, VerticalAlignment.Center);
        btnFactory.SetValue(Button.BackgroundProperty, UiTheme.AccentSoft);
        btnFactory.SetValue(Button.ForegroundProperty, UiTheme.AccentText);
        btnFactory.SetValue(Button.BorderBrushProperty, UiTheme.Accent);
        btnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        btnFactory.SetValue(Button.ToolTipProperty, tooltip);
        btnFactory.AddHandler(Button.ClickEvent, clickHandler);
        template.VisualTree = btnFactory;

        return new DataGridTemplateColumn
        {
            Header = "避让",
            Width = new DataGridLength(width),
            IsReadOnly = true,
            CellTemplate = template
        };
    }

    private void OnOverlapRowLocateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OverlapRowVm row) return;
        _overlapGrid.SelectedItem = row;
        var ok = DrawingQaService.LocateOverlapFinding(_document, row.Finding, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void OnOverlapRowFixClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OverlapRowVm row) return;
        _overlapGrid.SelectedItem = row;
        var ok = DrawingQaService.AutoFixOverlapFinding(_document, row.Finding, AppSettings.Load(), out var msg);
        if (ok) RunScan();
        SetFeedback(msg, isSuccess: ok);
    }

    private void LocateSelectedOverlap()
    {
        if (_overlapGrid.SelectedItem is not OverlapRowVm row)
        {
            SetFeedback("请先在压盖碰撞列表中选中一行，或点击目标行右侧的「定位」按钮。", isSuccess: false);
            return;
        }
        var ok = DrawingQaService.LocateOverlapFinding(_document, row.Finding, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void AutoFixCheckedOverlaps()
    {
        var selected = _overlapRows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            SetFeedback("请先勾选需要一键缩宽避让的压盖条目。", isSuccess: false);
            return;
        }

        var settings = AppSettings.Load();
        var okCount = 0;
        var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in selected)
        {
            if (!seenHandles.Add(row.Finding.PrimaryHandle)) continue;
            if (DrawingQaService.AutoFixOverlapFinding(_document, row.Finding, settings, out _))
            {
                okCount++;
            }
        }

        RunScan();
        SetFeedback($"已完成 {okCount} 处压盖文字的一键避让调整并重新扫描复核。", isSuccess: okCount > 0);
    }

    private void OnUntranslatedRowLocateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UntranslatedRowVm row) return;
        _untranslatedGrid.SelectedItem = row;
        var ok = DrawingQaService.LocateUntranslatedItem(_document, row.Item, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void OnFontRowLocateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FontRiskRowVm row) return;
        _fontGrid.SelectedItem = row;
        var ok = DrawingQaService.LocateFontStyleSample(_document, row.Issue, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void LocateSelectedFontSample()
    {
        if (_fontGrid.SelectedItem is not FontRiskRowVm row)
        {
            SetFeedback("请先在字体风险列表中选中一行，或直接点击目标行右侧的「定位样例」按钮。", isSuccess: false);
            return;
        }
        var ok = DrawingQaService.LocateFontStyleSample(_document, row.Issue, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void LocateSelectedRow()
    {
        if (_untranslatedGrid.SelectedItem is not UntranslatedRowVm row)
        {
            SetFeedback("请先在列表中选中一行漏译条目。", isSuccess: false);
            return;
        }

        var ok = DrawingQaService.LocateUntranslatedItem(_document, row.Item, out var msg);
        SetFeedback(msg, isSuccess: ok);
    }

    private void ApplyManualEdits()
    {
        var edited = _untranslatedRows.Where(r => !string.IsNullOrWhiteSpace(r.ManualFixText)).ToList();
        if (edited.Count == 0)
        {
            SetFeedback("请先在右侧“手动补译写回”列输入修改后的译文，再点击写回。", isSuccess: false);
            return;
        }

        var settings = AppSettings.Load();
        var successCount = 0;
        var failedDrafts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lastErr = string.Empty;
        foreach (var row in edited)
        {
            if (DrawingQaService.ApplyManualTextFix(_document, row.Item, row.ManualFixText.Trim(), settings, out var msg))
            {
                successCount++;
            }
            else
            {
                failedDrafts[row.Item.Token] = row.ManualFixText;
                lastErr = msg;
            }
        }

        RunScan();

        // 保留写回失败的草稿文本，防止用户输入丢失
        if (failedDrafts.Count > 0)
        {
            foreach (var row in _untranslatedRows)
            {
                if (failedDrafts.TryGetValue(row.Item.Token, out var draft))
                {
                    row.ManualFixText = draft;
                }
            }
        }

        SetFeedback(
            failedDrafts.Count == 0
                ? $"已成功写回 {successCount} / {edited.Count} 处手改补译内容，并自动更新记忆库。"
                : $"已写回 {successCount} / {edited.Count} 处（{failedDrafts.Count} 处失败草稿已保留：{lastErr}）。",
            isSuccess: successCount > 0 && failedDrafts.Count == 0);
    }

    private void RetranslateCheckedItems()
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
        {
            SetFeedback("当前图纸正在执行其他命令，请先按 ESC 结束命令后再补译。", isSuccess: false);
            return;
        }

        var selected = _untranslatedRows.Where(r => r.IsSelected).Select(r => r.Item).ToList();
        if (selected.Count == 0)
        {
            SetFeedback("请先勾选至少一条需要补译的条目。", isSuccess: false);
            return;
        }

        var textIds = new HashSet<ObjectId>();
        var tableIds = new HashSet<ObjectId>();

        using (_document.LockDocument())
        using (var tx = _document.Database.TransactionManager.StartTransaction())
        {
            foreach (var item in selected)
            {
                try
                {
                    var handle = new Handle(Convert.ToInt64(item.Handle, 16));
                    if (!_document.Database.TryGetObjectId(handle, out var id) || !id.IsValid || id.IsErased)
                    {
                        continue;
                    }

                    if (item.IsTableCell)
                    {
                        tableIds.Add(id);
                    }
                    else
                    {
                        textIds.Add(id);
                    }
                }
                catch { }
            }
            tx.Commit();
        }

        if (textIds.Count == 0 && tableIds.Count == 0)
        {
            SetFeedback("未能解析任何有效图元句柄，请先点击“重新扫描全图”。", isSuccess: false);
            return;
        }

        if (textIds.Count > 0)
        {
            Action? chainTables = tableIds.Count > 0
                ? () => TableTranslationCoordinator.Run(_document, tableIds.ToArray())
                : null;
            TranslationCoordinator.Run(_document, textIds.ToArray(), TranslationMode.NormalText, onSessionCompleted: chainTables);
        }
        else if (tableIds.Count > 0)
        {
            TableTranslationCoordinator.Run(_document, tableIds.ToArray());
        }

        SetFeedback(
            textIds.Count > 0 && tableIds.Count > 0
                ? $"已启动 {textIds.Count} 个文字对象的自动补译，完成后将自动衔接补译其余 {tableIds.Count} 张表格！"
                : "已启动后台自动补译任务！翻译完成后点击右上角“重新扫描全图”即可核验清零。",
            isSuccess: true);
    }

    private void FixCheckedFontStyles()
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
        {
            SetFeedback("当前图纸正在执行其他命令，请先按 ESC 结束命令后再修复字体。", isSuccess: false);
            return;
        }

        var selected = _fontRows
            .Where(r => r.IsSelected)
            .Select(r => (r.StyleName, r.TargetTypeFace))
            .ToList();

        if (selected.Count == 0)
        {
            SetFeedback("请先勾选至少一个存在乱码风险的文字样式。", isSuccess: false);
            return;
        }

        try
        {
            int count;
            using (_document.LockDocument())
            {
                count = DrawingQaService.FixFontStylesInDatabase(_document.Database, selected);
                try { _document.Editor.Regen(); } catch { }
            }

            RunScan();
            SetFeedback($"已一键修复 {count} 个文字样式并刷新图面（如需回退可执行 UNDO）。", isSuccess: count > 0);
        }
        catch (Exception ex)
        {
            SetFeedback($"修复文字样式失败：{TranslationSessionRegistry.DescribeWriteError(ex)}", isSuccess: false);
        }
    }

    private void ExportReport()
    {
        if (_lastReport is null)
        {
            RunScan();
        }
        if (_lastReport is null) return;

        var baseName = Path.GetFileNameWithoutExtension(_document.Name ?? "Drawing");
        var dialog = new SaveFileDialog
        {
            Title = "导出出图质检报告",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            FileName = $"{baseName}_出图质检报告_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            DrawingQaService.ExportQaReportToExcel(dialog.FileName, baseName, _lastReport);
            SetFeedback($"已导出质检报告：{dialog.FileName}", isSuccess: true);
            try { Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true }); } catch { }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出质检报告失败：{ex.Message}", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetFeedback(string text, bool isSuccess)
    {
        _feedbackText.Text = text;
        _feedbackText.Foreground = isSuccess ? UiTheme.Success : UiTheme.TextPrimary;
    }

    private void FitToWorkArea()
    {
        var work = SystemParameters.WorkArea;
        if (Width > work.Width * 0.94) Width = work.Width * 0.94;
        if (Height > work.Height * 0.92) Height = work.Height * 0.92;
    }

    private sealed class UntranslatedRowVm : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private string _manualFixText = string.Empty;

        public UntranslatedRowVm(QaUntranslatedItem item) => Item = item;

        public QaUntranslatedItem Item { get; }
        public string SpaceOrBlockLabel => Item.SpaceOrBlockLabel;
        public string Layer => Item.Layer;
        public string ObjectType => Item.ObjectType;
        public string Handle => Item.Handle;
        public string DisplayPreview => Item.DisplayPreview;

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; Notify(); }
        }

        public string ManualFixText
        {
            get => _manualFixText;
            set { _manualFixText = value; Notify(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class FontRiskRowVm : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private string _targetTypeFace;

        public FontRiskRowVm(QaFontStyleIssue issue)
        {
            Issue = issue;
            _targetTypeFace = issue.RecommendedTypeFace;
        }

        public QaFontStyleIssue Issue { get; }
        public string Severity => Issue.Severity;
        public string StyleName => Issue.StyleName;
        public string CurrentFontSummary => Issue.CurrentFontSummary;
        public int ReferencedEntityCount => Issue.ReferencedEntityCount;
        public string Reason => Issue.Reason;

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; Notify(); }
        }

        public string TargetTypeFace
        {
            get => _targetTypeFace;
            set { _targetTypeFace = value; Notify(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private sealed class OverlapRowVm : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        public OverlapRowVm(QaOverlapFinding finding) => Finding = finding;

        public QaOverlapFinding Finding { get; }
        public string Severity => Finding.Severity;
        public string OverlapPercent => Finding.OverlapPercentText;
        public string SpaceAndLayer => $"{Finding.SpaceLabel} · {Finding.Layer}";
        public string PrimaryPreview => $"#{Finding.PrimaryHandle} {Finding.PrimaryPreview}";
        public string CollidingPreview => $"#{Finding.CollidingHandle} {Finding.CollidingPreview}";

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; Notify(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
