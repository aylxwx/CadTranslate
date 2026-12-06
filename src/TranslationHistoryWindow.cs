using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Microsoft.Win32;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

/// <summary>
/// 每张图纸独立的非模态“翻译历史”窗口：
/// - 展示本张图纸本地持久化的翻译前/翻译后内容、状态与对象信息；
/// - 支持双击修改翻译后内容并写回图纸、单条一键撤销翻译（含合并多行设计说明还原）、定位高亮图元；
/// - 支持一键导出原生 Excel (.xlsx)。
/// </summary>
public sealed class TranslationHistoryWindow : Window
{
    private enum StatusFilterKind { All, Applied, Edited, Reverted }

    private static readonly Dictionary<Document, TranslationHistoryWindow> OpenWindows = new();
    private static bool _docDestroyHooked;

    private readonly Document _document;
    private DrawingIdentity _identity;
    private readonly List<HistoryRowViewModel> _allRows = new();
    private readonly Dictionary<StatusFilterKind, Button> _filterChips = new();
    private readonly TextBox _search = new();
    private readonly DataGrid _grid = new();
    private readonly TextBlock _drawingBadgeText = new();
    private readonly TextBlock _statsText = new();
    private readonly TextBlock _feedbackText = new();
    private readonly Border _feedbackPanel = new();
    private readonly Button _saveAllButton;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };

    private StatusFilterKind _activeFilter = StatusFilterKind.All;
    private bool _closingFromHost;
    private bool _suppressExternalReload;
    private string _loadedFingerprintGuid = string.Empty;

    private TranslationHistoryWindow(Document document)
    {
        _document = document;
        _identity = TranslationHistoryApplier.ResolveIdentity(document);

        Title = $"翻译历史 - {_identity.DrawingName} - {AppVersionInfo.ProductName}";
        Width = 1220;
        Height = 740;
        MinWidth = 900;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        _saveAllButton = UiTheme.Button("保存全部修改", (_, _) => SaveAllDirtyRows(), ButtonKind.Primary, 118);
        _saveAllButton.IsEnabled = false;

        Content = BuildContent();
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            RefreshGridFilter();
        };

        Loaded += (_, _) => FitToWorkArea();
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        TranslationHistoryService.HistoryChanged += OnExternalHistoryChanged;
        ReloadFromDisk(preserveDirtyEdits: false);
    }

    public static void ShowForDocument(Document document)
    {
        EnsureDocumentDestroyHook();

        if (OpenWindows.TryGetValue(document, out var existing))
        {
            try
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }
                existing.ReloadFromDisk(preserveDirtyEdits: true);
                existing.Activate();
                return;
            }
            catch
            {
                OpenWindows.Remove(document);
            }
        }

        var window = new TranslationHistoryWindow(document);
        _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        OpenWindows[document] = window;
        window.Show();
    }

    public static void CloseAll()
    {
        foreach (var win in OpenWindows.Values.ToList())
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

    private static void EnsureDocumentDestroyHook()
    {
        if (_docDestroyHooked) return;
        try
        {
            AcadApp.DocumentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
            _docDestroyHooked = true;
        }
        catch
        {
            // Ignore if DocumentManager hook is unavailable.
        }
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

    private void OnExternalHistoryChanged(string changedDrawingKey)
    {
        if (_suppressExternalReload) return;

        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_suppressExternalReload || !IsLoaded || !TranslationSessionRegistry.IsDocumentAlive(_document))
                {
                    return;
                }

                // 实时重新解析图纸标识，确保 SAVEAS 另存为后仍能收到外部变更通知
                var liveIdentity = TranslationHistoryApplier.ResolveIdentity(_document);
                if (!string.Equals(changedDrawingKey, liveIdentity.DrawingKey, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(changedDrawingKey, _identity.DrawingKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                ReloadFromDisk(preserveDirtyEdits: true);
            }));
        }
        catch { }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closingFromHost) return;
        CommitPendingGridEdit();
        var dirtyCount = _allRows.Count(r => r.CanSave);
        if (dirtyCount > 0)
        {
            var answer = MessageBox.Show(
                this,
                $"当前有 {dirtyCount} 条已编辑但尚未保存到图纸的译文，确定放弃修改并关闭窗口吗？",
                "未保存的译文修改",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
            }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        TranslationHistoryService.HistoryChanged -= OnExternalHistoryChanged;
        OpenWindows.Remove(_document);
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部标题与图纸标识
        var header = new DockPanel();
        var rightHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var drawingBadge = new Border
        {
            Background = UiTheme.AccentSoft,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Child = _drawingBadgeText
        };
        _drawingBadgeText.Foreground = UiTheme.AccentText;
        _drawingBadgeText.FontWeight = FontWeights.SemiBold;
        _drawingBadgeText.FontSize = 12;
        rightHeader.Children.Add(drawingBadge);

        var exportBtn = UiTheme.Button("一键导出 Excel", (_, _) => ExportToExcel(), ButtonKind.Primary, 128);
        exportBtn.Margin = new Thickness(0);
        rightHeader.Children.Add(exportBtn);
        DockPanel.SetDock(rightHeader, Dock.Right);
        header.Children.Add(rightHeader);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("翻译历史", 20));
        titleStack.Children.Add(UiTheme.Caption("按当前图纸独立保存本地记录；双击“翻译后内容”可直接编辑并写回图纸，或点击“撤销翻译”单条还原。"));
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // 主卡片：工具栏 + 列表
        var bodyGrid = new Grid();
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var toolbar = new DockPanel();
        var rightTools = new StackPanel { Orientation = Orientation.Horizontal };
        var locateCurrentBtn = UiTheme.Button("定位当前行", (_, _) => LocateSelectedRow(), ButtonKind.Secondary, 96);
        locateCurrentBtn.ToolTip = "在 AutoCAD 视口中自动切换布局、居中缩放并高亮当前选中行对应的图元";
        locateCurrentBtn.Margin = new Thickness(0, 0, 6, 0);
        rightTools.Children.Add(locateCurrentBtn);
        var refreshBtn = UiTheme.Button("刷新", (_, _) => ReloadFromDisk(preserveDirtyEdits: true), ButtonKind.Secondary, 68);
        refreshBtn.Margin = new Thickness(0);
        rightTools.Children.Add(refreshBtn);
        rightTools.Children.Add(UiTheme.Button("清空本图记录", (_, _) => ClearDrawingHistory(), ButtonKind.Danger, 108));
        DockPanel.SetDock(rightTools, Dock.Right);
        toolbar.Children.Add(rightTools);

        var leftTools = new StackPanel { Orientation = Orientation.Horizontal };
        _search.Width = 260;
        _search.Height = 34;
        _search.ToolTip = "按翻译前内容、翻译后内容、图层、类型或句柄搜索";
        _search.TextChanged += (_, _) =>
        {
            _searchTimer.Stop();
            _searchTimer.Start();
        };
        leftTools.Children.Add(_search);

        var clearSearchBtn = UiTheme.Button("清除", (_, _) => _search.Clear(), ButtonKind.Ghost, 54);
        clearSearchBtn.Margin = new Thickness(4, 0, 12, 0);
        leftTools.Children.Add(clearSearchBtn);

        AddFilterChip(leftTools, StatusFilterKind.All, "全部");
        AddFilterChip(leftTools, StatusFilterKind.Applied, "已生效");
        AddFilterChip(leftTools, StatusFilterKind.Edited, "已修改");
        AddFilterChip(leftTools, StatusFilterKind.Reverted, "已撤销");
        toolbar.Children.Add(leftTools);

        Grid.SetRow(toolbar, 0);
        bodyGrid.Children.Add(toolbar);

        ConfigureGrid();
        Grid.SetRow(_grid, 2);
        bodyGrid.Children.Add(_grid);

        var bodyCard = UiTheme.Card(bodyGrid, new Thickness(14));
        Grid.SetRow(bodyCard, 2);
        root.Children.Add(bodyCard);

        // 底部状态条与按钮
        var footerStack = new StackPanel();
        _feedbackText.FontSize = 12.5;
        _feedbackText.Foreground = UiTheme.TextSecondary;
        _feedbackText.TextWrapping = TextWrapping.Wrap;
        _feedbackPanel.Background = UiTheme.SurfaceMuted;
        _feedbackPanel.BorderBrush = UiTheme.Border;
        _feedbackPanel.BorderThickness = new Thickness(1);
        _feedbackPanel.CornerRadius = new CornerRadius(6);
        _feedbackPanel.Padding = new Thickness(10, 7, 10, 7);
        _feedbackPanel.Margin = new Thickness(0, 0, 0, 10);
        _feedbackPanel.Child = _feedbackText;
        footerStack.Children.Add(_feedbackPanel);

        var footerBar = new DockPanel();
        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal };
        footerButtons.Children.Add(_saveAllButton);
        var closeBtn = UiTheme.Button("关闭", (_, _) => Close(), ButtonKind.Secondary, 82);
        closeBtn.IsCancel = true;
        footerButtons.Children.Add(closeBtn);
        DockPanel.SetDock(footerButtons, Dock.Right);
        footerBar.Children.Add(footerButtons);

        _statsText.VerticalAlignment = VerticalAlignment.Center;
        _statsText.Foreground = UiTheme.TextSecondary;
        _statsText.FontSize = 12.5;
        footerBar.Children.Add(_statsText);
        footerStack.Children.Add(footerBar);

        Grid.SetRow(footerStack, 4);
        root.Children.Add(footerStack);

        UpdateFilterChipVisuals();
        return root;
    }

    private void AddFilterChip(StackPanel host, StatusFilterKind kind, string text)
    {
        var chip = UiTheme.Button(text, (_, _) =>
        {
            _activeFilter = kind;
            UpdateFilterChipVisuals();
            RefreshGridFilter();
        }, ButtonKind.Secondary, 64);
        chip.Height = 30;
        chip.FontSize = 12;
        chip.Padding = new Thickness(10, 0, 10, 0);
        chip.Margin = new Thickness(0, 0, 6, 0);
        _filterChips[kind] = chip;
        host.Children.Add(chip);
    }

    private void UpdateFilterChipVisuals()
    {
        foreach (var pair in _filterChips)
        {
            var active = pair.Key == _activeFilter;
            pair.Value.Background = active ? UiTheme.AccentSoft : UiTheme.Surface;
            pair.Value.Foreground = active ? UiTheme.AccentText : UiTheme.TextSecondary;
            pair.Value.BorderBrush = active ? UiTheme.Accent : UiTheme.BorderStrong;
        }
    }

    private void ConfigureGrid()
    {
        _grid.AutoGenerateColumns = false;
        _grid.CanUserAddRows = false;
        _grid.CanUserDeleteRows = false;
        _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        _grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        _grid.HorizontalGridLinesBrush = UiTheme.Border;
        _grid.BorderBrush = UiTheme.Border;
        _grid.BorderThickness = new Thickness(1);
        _grid.MinRowHeight = 40;
        _grid.AlternatingRowBackground = UiTheme.SurfaceMuted;
        _grid.SelectionMode = DataGridSelectionMode.Single;

        var wrapDisplayStyle = new Style(typeof(TextBlock));
        wrapDisplayStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        wrapDisplayStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(3, 5, 3, 5)));
        wrapDisplayStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));

        var wrapEditStyle = new Style(typeof(TextBox));
        wrapEditStyle.Setters.Add(new Setter(TextBox.TextWrappingProperty, TextWrapping.Wrap));
        wrapEditStyle.Setters.Add(new Setter(TextBox.AcceptsReturnProperty, true));
        wrapEditStyle.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Top));
        wrapEditStyle.Setters.Add(new Setter(TextBox.PaddingProperty, new Thickness(6, 4, 6, 4)));

        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "时间",
            Width = new DataGridLength(96),
            IsReadOnly = true,
            ElementStyle = wrapDisplayStyle,
            Binding = new Binding(nameof(HistoryRowViewModel.TimeText))
        });

        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "对象 / 图层",
            Width = new DataGridLength(158),
            IsReadOnly = true,
            ElementStyle = wrapDisplayStyle,
            Binding = new Binding(nameof(HistoryRowViewModel.ObjectSummary))
        });

        // 状态徽章列
        var statusTemplate = new DataTemplate();
        var badgeFactory = new FrameworkElementFactory(typeof(Border));
        badgeFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        badgeFactory.SetValue(Border.PaddingProperty, new Thickness(8, 2, 8, 2));
        badgeFactory.SetValue(Border.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        badgeFactory.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);
        badgeFactory.SetBinding(Border.BackgroundProperty, new Binding(nameof(HistoryRowViewModel.StatusBackground)));
        var badgeTextFactory = new FrameworkElementFactory(typeof(TextBlock));
        badgeTextFactory.SetValue(TextBlock.FontSizeProperty, 11.5);
        badgeTextFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        badgeTextFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(HistoryRowViewModel.StatusLabel)));
        badgeTextFactory.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(HistoryRowViewModel.StatusForeground)));
        badgeFactory.AppendChild(badgeTextFactory);
        statusTemplate.VisualTree = badgeFactory;

        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "状态",
            Width = new DataGridLength(74),
            IsReadOnly = true,
            CellTemplate = statusTemplate
        });

        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "翻译前内容",
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            IsReadOnly = true,
            ElementStyle = wrapDisplayStyle,
            Binding = new Binding(nameof(HistoryRowViewModel.SourceDisplay))
        });

        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "翻译后内容（双击可修改）",
            Width = new DataGridLength(1.15, DataGridLengthUnitType.Star),
            ElementStyle = wrapDisplayStyle,
            EditingElementStyle = wrapEditStyle,
            Binding = new Binding(nameof(HistoryRowViewModel.EditableTranslatedText))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            }
        });

        // 操作按钮列：保存 / 撤销翻译（或恢复译文） / 定位
        var actionTemplate = new DataTemplate();
        var panelFactory = new FrameworkElementFactory(typeof(StackPanel));
        panelFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panelFactory.SetValue(StackPanel.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        panelFactory.SetValue(StackPanel.VerticalAlignmentProperty, VerticalAlignment.Center);

        var saveBtnFactory = new FrameworkElementFactory(typeof(Button));
        saveBtnFactory.SetValue(Button.ContentProperty, "保存");
        saveBtnFactory.SetValue(Button.HeightProperty, 26.0);
        saveBtnFactory.SetValue(Button.MinWidthProperty, 48.0);
        saveBtnFactory.SetValue(Button.FontSizeProperty, 11.5);
        saveBtnFactory.SetValue(Button.PaddingProperty, new Thickness(8, 0, 8, 0));
        saveBtnFactory.SetValue(Button.MarginProperty, new Thickness(0, 0, 5, 0));
        saveBtnFactory.SetValue(Button.BackgroundProperty, UiTheme.Accent);
        saveBtnFactory.SetValue(Button.ForegroundProperty, Brushes.White);
        saveBtnFactory.SetValue(Button.BorderBrushProperty, UiTheme.Accent);
        saveBtnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        saveBtnFactory.SetBinding(Button.IsEnabledProperty, new Binding(nameof(HistoryRowViewModel.CanSave)));
        saveBtnFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowSaveClick));
        panelFactory.AppendChild(saveBtnFactory);

        var revertBtnFactory = new FrameworkElementFactory(typeof(Button));
        revertBtnFactory.SetValue(Button.HeightProperty, 26.0);
        revertBtnFactory.SetValue(Button.MinWidthProperty, 68.0);
        revertBtnFactory.SetValue(Button.FontSizeProperty, 11.5);
        revertBtnFactory.SetValue(Button.PaddingProperty, new Thickness(8, 0, 8, 0));
        revertBtnFactory.SetValue(Button.MarginProperty, new Thickness(0, 0, 5, 0));
        revertBtnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        revertBtnFactory.SetBinding(Button.ContentProperty, new Binding(nameof(HistoryRowViewModel.RevertButtonText)));
        revertBtnFactory.SetBinding(Button.BackgroundProperty, new Binding(nameof(HistoryRowViewModel.RevertButtonBackground)));
        revertBtnFactory.SetBinding(Button.ForegroundProperty, new Binding(nameof(HistoryRowViewModel.RevertButtonForeground)));
        revertBtnFactory.SetBinding(Button.BorderBrushProperty, new Binding(nameof(HistoryRowViewModel.RevertButtonBorder)));
        revertBtnFactory.SetBinding(Button.IsEnabledProperty, new Binding(nameof(HistoryRowViewModel.CanClickRevertAction)));
        revertBtnFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowRevertOrReapplyClick));
        panelFactory.AppendChild(revertBtnFactory);

        var locateBtnFactory = new FrameworkElementFactory(typeof(Button));
        locateBtnFactory.SetValue(Button.ContentProperty, "定位");
        locateBtnFactory.SetValue(Button.HeightProperty, 26.0);
        locateBtnFactory.SetValue(Button.MinWidthProperty, 46.0);
        locateBtnFactory.SetValue(Button.FontSizeProperty, 11.5);
        locateBtnFactory.SetValue(Button.PaddingProperty, new Thickness(7, 0, 7, 0));
        locateBtnFactory.SetValue(Button.BackgroundProperty, UiTheme.Surface);
        locateBtnFactory.SetValue(Button.ForegroundProperty, UiTheme.TextPrimary);
        locateBtnFactory.SetValue(Button.BorderBrushProperty, UiTheme.BorderStrong);
        locateBtnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        locateBtnFactory.SetValue(Button.ToolTipProperty, "在 AutoCAD 视口中居中缩放并高亮选中该图元");
        locateBtnFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowLocateClick));
        panelFactory.AppendChild(locateBtnFactory);

        actionTemplate.VisualTree = panelFactory;

        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "操作",
            Width = new DataGridLength(194),
            IsReadOnly = true,
            CellTemplate = actionTemplate
        });

        _grid.BeginningEdit += OnGridBeginningEdit;
    }

    private void OnGridBeginningEdit(object? sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is HistoryRowViewModel row)
        {
            if (row.IsReverted)
            {
                e.Cancel = true;
                SetFeedback("该条翻译已撤销，暂不可直接编辑译文；如需修改请先点击“恢复译文”或重新翻译。", StatusKind.Warning);
            }
            else if (row.IsBilingualClonedTable)
            {
                e.Cancel = true;
                SetFeedback("双语分图层克隆表格为整表摘要记录，不可直接在此处编辑整表文本；可点击“定位”在图纸中修改或点击“撤销翻译”。", StatusKind.Warning);
            }
        }
    }

    private void ReloadFromDisk(bool preserveDirtyEdits)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            return;
        }

        // 若图纸刚刚另存为，自动刷新图纸标识
        _identity = TranslationHistoryApplier.ResolveIdentity(_document);
        Title = $"翻译历史 - {_identity.DrawingName} - {AppVersionInfo.ProductName}";
        _drawingBadgeText.Text = $"图纸：{_identity.DrawingName}";

        Dictionary<string, string>? dirtyDrafts = null;
        if (preserveDirtyEdits)
        {
            CommitPendingGridEdit();
            dirtyDrafts = _allRows
                .Where(r => r.CanSave)
                .ToDictionary(r => r.Entry.Id, r => r.EditableTranslatedText, StringComparer.Ordinal);
        }

        var doc = TranslationHistoryService.Default.Load(_identity);
        _loadedFingerprintGuid = doc.FingerprintGuid ?? string.Empty;
        _allRows.Clear();
        // 最新记录显示在最顶部
        foreach (var entry in doc.Entries.OrderByDescending(e => e.Timestamp))
        {
            var vm = new HistoryRowViewModel(entry, UpdateStatsAndSaveAllButton);
            if (dirtyDrafts is not null && dirtyDrafts.TryGetValue(entry.Id, out var draft) && !vm.IsReverted)
            {
                vm.EditableTranslatedText = draft;
            }
            _allRows.Add(vm);
        }

        RefreshGridFilter();
        if (_allRows.Count == 0)
        {
            SetFeedback("本张图纸暂无翻译历史记录。执行普通文字翻译、设计说明翻译或表格翻译后，记录会自动保存在本地。", StatusKind.Neutral);
        }
        else if (string.IsNullOrWhiteSpace(_feedbackText.Text))
        {
            SetFeedback($"已加载本张图纸 {_allRows.Count} 条历史记录（本地存储于 {TranslationHistoryService.Default.GetFilePath(_identity)}）。", StatusKind.Neutral);
        }
    }

    private void RefreshGridFilter()
    {
        var query = _search.Text.Trim();
        IEnumerable<HistoryRowViewModel> seq = _allRows;

        switch (_activeFilter)
        {
            case StatusFilterKind.Applied:
                seq = seq.Where(r => string.Equals(r.Entry.Status, HistoryEntryStatuses.Applied, StringComparison.OrdinalIgnoreCase));
                break;
            case StatusFilterKind.Edited:
                seq = seq.Where(r => string.Equals(r.Entry.Status, HistoryEntryStatuses.Edited, StringComparison.OrdinalIgnoreCase));
                break;
            case StatusFilterKind.Reverted:
                seq = seq.Where(r => r.IsReverted);
                break;
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            seq = seq.Where(r =>
                RuntimeCompatibility.Contains(r.SourceDisplay, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.EditableTranslatedText, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Entry.Layer, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Entry.EntityType, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Entry.LocationLabel, query, StringComparison.OrdinalIgnoreCase));
        }

        _grid.ItemsSource = seq.ToList();
        UpdateStatsAndSaveAllButton();
    }

    private void UpdateStatsAndSaveAllButton()
    {
        var total = _allRows.Count;
        var applied = _allRows.Count(r => string.Equals(r.Entry.Status, HistoryEntryStatuses.Applied, StringComparison.OrdinalIgnoreCase));
        var edited = _allRows.Count(r => string.Equals(r.Entry.Status, HistoryEntryStatuses.Edited, StringComparison.OrdinalIgnoreCase));
        var reverted = _allRows.Count(r => r.IsReverted);
        var dirty = _allRows.Count(r => r.CanSave);
        var visible = _grid.ItemsSource is ICollection<HistoryRowViewModel> col ? col.Count : total;

        _statsText.Text = $"显示 {visible} / 共 {total} 条 · 已生效 {applied} · 已修改 {edited} · 已撤销 {reverted}" +
                          (dirty > 0 ? $" · 待保存 {dirty}" : string.Empty);

        _saveAllButton.IsEnabled = dirty > 0;
        _saveAllButton.Content = dirty > 0 ? $"保存全部修改 ({dirty})" : "保存全部修改";
    }

    private void OnRowSaveClick(object sender, RoutedEventArgs e)
    {
        CommitPendingGridEdit();
        if ((sender as FrameworkElement)?.DataContext is not HistoryRowViewModel row) return;
        SaveSingleRow(row);
    }

    private bool SaveSingleRow(HistoryRowViewModel row, bool suppressIndividualSuccessMessage = false)
    {
        if (!EnsureDocumentAlive()) return false;
        if (!row.CanSave) return false;

        var result = TranslationHistoryApplier.ApplyEditedTranslation(
            _document,
            row.Entry,
            row.EditableTranslatedText,
            forceOverwrite: false,
            expectedFingerprintGuid: _loadedFingerprintGuid);
        if (result.Outcome == HistoryActionOutcome.Conflict)
        {
            var currentPreview = string.IsNullOrWhiteSpace(result.CurrentDrawingText)
                ? result.Message
                : Truncate(TranslationHistoryService.FormatForDisplay(result.CurrentDrawingText, row.Entry.SupportsMultiLine), 120);
            var targetPreview = Truncate(row.EditableTranslatedText, 120);
            var confirm = MessageBox.Show(
                this,
                $"图纸中对象 {row.Entry.LocationLabel} 检测到不一致：\n\n" +
                $"当前状态/内容：{currentPreview}\n" +
                $"准备写入内容：{targetPreview}\n\n" +
                "是否仍强制覆盖写入图纸？",
                "检测到内容不一致",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
            {
                SetFeedback($"已取消修改对象 {row.Entry.LocationLabel}。", StatusKind.Neutral);
                return false;
            }
            result = TranslationHistoryApplier.ApplyEditedTranslation(
                _document,
                row.Entry,
                row.EditableTranslatedText,
                forceOverwrite: true,
                expectedFingerprintGuid: _loadedFingerprintGuid);
        }

        if (result.Outcome != HistoryActionOutcome.Success)
        {
            SetFeedback($"保存失败（{row.Entry.LocationLabel}）：{result.Message}", StatusKind.Error);
            return false;
        }

        row.Entry.CurrentTranslatedContent = result.ActualWrittenCadText ??
            TranslationHistoryService.ConvertDisplayToCadText(row.EditableTranslatedText, row.Entry.SupportsMultiLine);
        row.Entry.Status = HistoryEntryStatuses.Edited;
        row.Entry.UpdatedAt = DateTimeOffset.Now;
        row.MarkSaved();

        _suppressExternalReload = true;
        try
        {
            TranslationHistoryService.Default.UpdateEntry(_identity, row.Entry);
        }
        finally
        {
            _suppressExternalReload = false;
        }
        UpdateStatsAndSaveAllButton();

        if (!suppressIndividualSuccessMessage)
        {
            SetFeedback($"已保存并写回图纸：{row.Entry.LocationLabel}。", StatusKind.Success);
        }
        return true;
    }

    private void SaveAllDirtyRows()
    {
        CommitPendingGridEdit();
        if (!EnsureDocumentAlive()) return;
        var dirtyRows = _allRows.Where(r => r.CanSave).ToList();
        if (dirtyRows.Count == 0) return;

        // 单次 CAD 事务批量写回（支持一次 UNDO）并单次原子落盘
        var batchInput = dirtyRows.Select(r => (r.Entry, r.EditableTranslatedText)).ToList();
        var outcomes = TranslationHistoryApplier.ApplyEditedTranslationsBatch(
            _document,
            batchInput,
            forceOverwrite: false,
            expectedFingerprintGuid: _loadedFingerprintGuid);

        var okEntries = new List<TranslationHistoryEntry>();
        var conflictRows = new List<HistoryRowViewModel>();
        var failed = 0;

        foreach (var row in dirtyRows)
        {
            if (!outcomes.TryGetValue(row.Entry.Id, out var res))
            {
                failed++;
                continue;
            }

            if (res.Outcome == HistoryActionOutcome.Success)
            {
                row.Entry.CurrentTranslatedContent = res.ActualWrittenCadText ??
                    TranslationHistoryService.ConvertDisplayToCadText(row.EditableTranslatedText, row.Entry.SupportsMultiLine);
                row.Entry.Status = HistoryEntryStatuses.Edited;
                row.Entry.UpdatedAt = DateTimeOffset.Now;
                row.MarkSaved();
                okEntries.Add(row.Entry);
            }
            else if (res.Outcome == HistoryActionOutcome.Conflict)
            {
                conflictRows.Add(row);
            }
            else
            {
                failed++;
            }
        }

        if (okEntries.Count > 0)
        {
            _suppressExternalReload = true;
            try
            {
                TranslationHistoryService.Default.UpdateEntriesBatch(_identity, okEntries);
            }
            finally
            {
                _suppressExternalReload = false;
            }
        }

        // 仅对少数存在内容冲突的条目逐条弹框确认
        var conflictSaved = 0;
        foreach (var cRow in conflictRows)
        {
            if (SaveSingleRow(cRow, suppressIndividualSuccessMessage: true))
            {
                conflictSaved++;
            }
            else
            {
                failed++;
            }
        }

        UpdateStatsAndSaveAllButton();
        var totalOk = okEntries.Count + conflictSaved;
        SetFeedback(
            failed == 0
                ? $"已成功单事务批量写回全部 {totalOk} 条修改。"
                : $"批量保存完成：成功 {totalOk} 条，未保存/失败 {failed} 条。",
            failed == 0 ? StatusKind.Success : StatusKind.Warning);
    }

    private void OnRowRevertOrReapplyClick(object sender, RoutedEventArgs e)
    {
        CommitPendingGridEdit();
        if ((sender as FrameworkElement)?.DataContext is not HistoryRowViewModel row) return;
        if (!EnsureDocumentAlive()) return;

        if (row.IsReverted)
        {
            var reapplyResult = TranslationHistoryApplier.ReapplyTranslation(_document, row.Entry, _loadedFingerprintGuid);
            if (reapplyResult.Outcome != HistoryActionOutcome.Success)
            {
                SetFeedback($"恢复译文失败（{row.Entry.LocationLabel}）：{reapplyResult.Message}", StatusKind.Error);
                return;
            }

            row.Entry.CurrentTranslatedContent = reapplyResult.ActualWrittenCadText ?? row.Entry.CurrentTranslatedContent;
            row.Entry.Status = string.Equals(row.Entry.CurrentTranslatedContent, row.Entry.InitialTranslatedContent, StringComparison.Ordinal)
                ? HistoryEntryStatuses.Applied
                : HistoryEntryStatuses.Edited;
            row.Entry.RevertedAt = null;
            row.Entry.UpdatedAt = DateTimeOffset.Now;
            row.RefreshAfterStatusChange();
            _suppressExternalReload = true;
            try
            {
                TranslationHistoryService.Default.UpdateEntry(_identity, row.Entry);
            }
            finally
            {
                _suppressExternalReload = false;
            }
            RefreshGridFilter();
            SetFeedback($"已重新应用译文到图纸：{row.Entry.LocationLabel}。", StatusKind.Success);
            return;
        }

        var revertResult = TranslationHistoryApplier.RevertTranslation(_document, row.Entry, forceOverwrite: false, expectedFingerprintGuid: _loadedFingerprintGuid);
        if (revertResult.Outcome == HistoryActionOutcome.Conflict)
        {
            var currentPreview = string.IsNullOrWhiteSpace(revertResult.CurrentDrawingText)
                ? revertResult.Message
                : Truncate(TranslationHistoryService.FormatForDisplay(revertResult.CurrentDrawingText, row.Entry.SupportsMultiLine), 120);
            var originalPreview = Truncate(row.SourceDisplay, 120);
            var confirm = MessageBox.Show(
                this,
                $"图纸中对象 {row.Entry.LocationLabel} 检测到不一致：\n\n" +
                $"当前状态/内容：{currentPreview}\n" +
                $"撤销后将还原为：{originalPreview}\n\n" +
                "是否仍强制撤销并还原为翻译前原文？",
                "确认撤销翻译",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
            {
                SetFeedback($"已取消撤销对象 {row.Entry.LocationLabel}。", StatusKind.Neutral);
                return;
            }
            revertResult = TranslationHistoryApplier.RevertTranslation(_document, row.Entry, forceOverwrite: true, expectedFingerprintGuid: _loadedFingerprintGuid);
        }

        if (revertResult.Outcome != HistoryActionOutcome.Success)
        {
            SetFeedback($"撤销翻译失败（{row.Entry.LocationLabel}）：{revertResult.Message}", StatusKind.Error);
            return;
        }

        row.Entry.Status = HistoryEntryStatuses.Reverted;
        row.Entry.RevertedAt = DateTimeOffset.Now;
        row.RefreshAfterStatusChange();
        _suppressExternalReload = true;
        try
        {
            TranslationHistoryService.Default.UpdateEntry(_identity, row.Entry);
        }
        finally
        {
            _suppressExternalReload = false;
        }
        RefreshGridFilter();
        SetFeedback($"{revertResult.Message}（{row.Entry.LocationLabel}）", StatusKind.Success);
    }

    private void LocateSelectedRow()
    {
        if (_grid.SelectedItem is not HistoryRowViewModel row)
        {
            SetFeedback("请先在列表中选中一行，或直接点击目标行右侧的「定位」按钮。", StatusKind.Warning);
            return;
        }
        if (!EnsureDocumentAlive()) return;

        if (TranslationHistoryApplier.TryZoomToEntity(_document, row.Entry, out var msg))
        {
            SetFeedback(msg, StatusKind.Info);
        }
        else
        {
            SetFeedback(msg, StatusKind.Warning);
        }
    }

    private void OnRowLocateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryRowViewModel row) return;
        _grid.SelectedItem = row;
        if (!EnsureDocumentAlive()) return;

        if (TranslationHistoryApplier.TryZoomToEntity(_document, row.Entry, out var msg))
        {
            SetFeedback(msg, StatusKind.Info);
        }
        else
        {
            SetFeedback(msg, StatusKind.Warning);
        }
    }

    private void ExportToExcel()
    {
        CommitPendingGridEdit();
        var visibleEntries = (_grid.ItemsSource as IEnumerable<HistoryRowViewModel>)?.Select(r => r.Entry).ToList()
                             ?? _allRows.Select(r => r.Entry).ToList();
        if (visibleEntries.Count == 0)
        {
            SetFeedback("当前没有可导出的翻译历史记录。", StatusKind.Warning);
            return;
        }

        var stem = Path.GetFileNameWithoutExtension(_identity.DrawingName);
        if (string.IsNullOrWhiteSpace(stem)) stem = "图纸";
        var dialog = new SaveFileDialog
        {
            Title = "导出翻译历史为 Excel",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
            DefaultExt = ".xlsx",
            FileName = $"{stem}_翻译历史_{DateTime.Now:yyyyMMdd-HHmm}.xlsx"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            ExcelXlsxExporter.ExportHistory(dialog.FileName, visibleEntries, "翻译历史");
            SetFeedback($"已成功导出 {visibleEntries.Count} 条记录至：{dialog.FileName}", StatusKind.Success);

            var openNow = MessageBox.Show(
                this,
                $"已成功导出 {visibleEntries.Count} 条翻译历史记录到：\n{dialog.FileName}\n\n是否立即打开该 Excel 文件？",
                "导出 Excel 成功",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                MessageBoxResult.Yes);
            if (openNow == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo { FileName = dialog.FileName, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            SetFeedback($"导出 Excel 失败：{ex.Message}", StatusKind.Error);
            MessageBox.Show(this, $"导出 Excel 文件失败：\n{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClearDrawingHistory()
    {
        if (_allRows.Count == 0)
        {
            SetFeedback("本张图纸当前没有可清空的历史记录。", StatusKind.Neutral);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"确定清空“{_identity.DrawingName}”本地保存的全部 {_allRows.Count} 条翻译历史记录吗？\n\n注意：此操作仅清理本地历史清单，不会撤销或修改图纸中现有的文字。",
            "确认清空本图记录",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        TranslationHistoryService.Default.Clear(_identity);
        ReloadFromDisk(preserveDirtyEdits: false);
        SetFeedback($"已清空“{_identity.DrawingName}”的本地翻译历史记录。", StatusKind.Info);
    }

    private bool EnsureDocumentAlive()
    {
        if (TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            return true;
        }

        SetFeedback("目标图纸已关闭，无法写回或定位。请关闭本窗口。", StatusKind.Error);
        return false;
    }

    private void CommitPendingGridEdit()
    {
        try
        {
            _grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _grid.CommitEdit(DataGridEditingUnit.Row, true);
        }
        catch { }
    }

    private void SetFeedback(string message, StatusKind kind)
    {
        _feedbackText.Text = message;
        var (fg, bg) = kind switch
        {
            StatusKind.Success => (UiTheme.Success, UiTheme.SuccessSoft),
            StatusKind.Warning => (UiTheme.Warning, UiTheme.WarningSoft),
            StatusKind.Error => (UiTheme.Danger, UiTheme.DangerSoft),
            StatusKind.Info => (UiTheme.AccentText, UiTheme.AccentSoft),
            _ => (UiTheme.TextSecondary, UiTheme.SurfaceMuted)
        };
        _feedbackText.Foreground = fg;
        _feedbackPanel.Background = bg;
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }

    private static string Truncate(string? value, int maxLen)
    {
        var text = (value ?? string.Empty).Replace("\r\n", " ").Replace("\n", " ");
        return text.Length <= maxLen ? text : text.Substring(0, maxLen) + "...";
    }

    private sealed class HistoryRowViewModel : INotifyPropertyChanged
    {
        private readonly Action _onDirtyChanged;
        private string _savedTranslatedDisplay;
        private string _editableTranslatedText;

        public HistoryRowViewModel(TranslationHistoryEntry entry, Action onDirtyChanged)
        {
            Entry = entry;
            _onDirtyChanged = onDirtyChanged;
            _savedTranslatedDisplay = TranslationHistoryService.FormatForDisplay(entry.CurrentTranslatedContent, entry.SupportsMultiLine);
            _editableTranslatedText = _savedTranslatedDisplay;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public TranslationHistoryEntry Entry { get; }
        public string TimeText => Entry.Timestamp.ToLocalTime().ToString("MM-dd HH:mm");
        public string ObjectSummary => $"{Entry.EntityType}\n{(string.IsNullOrWhiteSpace(Entry.Layer) ? "0" : Entry.Layer)} · #{Entry.LocationLabel}";
        public string SourceDisplay => TranslationHistoryService.FormatForDisplay(Entry.SourceContent, Entry.SupportsMultiLine);

        public bool IsReverted => string.Equals(Entry.Status, HistoryEntryStatuses.Reverted, StringComparison.OrdinalIgnoreCase);
        public bool IsMergedBlock => string.Equals(Entry.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase);
        public bool IsBilingualClonedTable => string.Equals(Entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase);

        public bool IsDirty =>
            !IsReverted &&
            !IsBilingualClonedTable &&
            !string.Equals(
                _editableTranslatedText.Replace("\r\n", "\n"),
                _savedTranslatedDisplay.Replace("\r\n", "\n"),
                StringComparison.Ordinal);

        public bool CanSave => IsDirty;

        public string EditableTranslatedText
        {
            get => _editableTranslatedText;
            set
            {
                var next = value ?? string.Empty;
                if (string.Equals(_editableTranslatedText, next, StringComparison.Ordinal)) return;
                _editableTranslatedText = next;
                NotifyAllVisualProperties();
                _onDirtyChanged();
            }
        }

        public string StatusLabel => IsDirty ? "待保存" : HistoryEntryStatuses.GetDisplayName(Entry.Status);

        public Brush StatusBackground => IsDirty
            ? UiTheme.WarningSoft
            : IsReverted
                ? UiTheme.SurfaceMuted
                : string.Equals(Entry.Status, HistoryEntryStatuses.Edited, StringComparison.OrdinalIgnoreCase)
                    ? UiTheme.AccentSoft
                    : UiTheme.SuccessSoft;

        public Brush StatusForeground => IsDirty
            ? UiTheme.Warning
            : IsReverted
                ? UiTheme.TextMuted
                : string.Equals(Entry.Status, HistoryEntryStatuses.Edited, StringComparison.OrdinalIgnoreCase)
                    ? UiTheme.AccentText
                    : UiTheme.Success;

        public string RevertButtonText => IsReverted
            ? (IsMergedBlock ? "已撤销" : "恢复译文")
            : "撤销翻译";

        public bool CanClickRevertAction => !IsReverted || !IsMergedBlock;

        public Brush RevertButtonBackground => IsReverted ? UiTheme.Surface : UiTheme.DangerSoft;
        public Brush RevertButtonForeground => IsReverted ? UiTheme.AccentText : UiTheme.Danger;
        public Brush RevertButtonBorder => IsReverted ? UiTheme.BorderStrong : UiTheme.DangerBorder;

        public void MarkSaved()
        {
            _savedTranslatedDisplay = TranslationHistoryService.FormatForDisplay(Entry.CurrentTranslatedContent, Entry.SupportsMultiLine);
            _editableTranslatedText = _savedTranslatedDisplay;
            NotifyAllVisualProperties();
        }

        public void RefreshAfterStatusChange()
        {
            _savedTranslatedDisplay = TranslationHistoryService.FormatForDisplay(Entry.CurrentTranslatedContent, Entry.SupportsMultiLine);
            _editableTranslatedText = _savedTranslatedDisplay;
            NotifyAllVisualProperties();
        }

        private void NotifyAllVisualProperties()
        {
            OnPropertyChanged(nameof(EditableTranslatedText));
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(IsReverted));
            OnPropertyChanged(nameof(StatusLabel));
            OnPropertyChanged(nameof(StatusBackground));
            OnPropertyChanged(nameof(StatusForeground));
            OnPropertyChanged(nameof(RevertButtonText));
            OnPropertyChanged(nameof(CanClickRevertAction));
            OnPropertyChanged(nameof(RevertButtonBackground));
            OnPropertyChanged(nameof(RevertButtonForeground));
            OnPropertyChanged(nameof(RevertButtonBorder));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
