using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

/// <summary>
/// 写回前译文校对与单条编辑窗口（非模态浮动，支持一键定位原图文字位置）：
/// - 支持筛选、勾选、双击微调单条字高与译文（及批量设字高）后单次事务统一写回（一次 UNDO 全部撤回）；
/// - 每行及工具栏均内置「定位」按钮，点击即自动切换空间/布局并在 CAD 视口中居中缩放高亮原图文字；
/// - 非模态浮动 + 「贴边看图」折叠模式，定位后无需关闭窗口即可直接在 CAD 中滚轮缩放核对图纸上下文。
/// </summary>
public sealed class TranslationPreviewWindow : Window
{
    private static readonly List<TranslationPreviewWindow> OpenWindows = new();
    private static bool _docDestroyHooked;

    private readonly Document? _document;
    private readonly List<PreviewRowItem> _allRows;
    private readonly string _heightPolicySummary;
    private readonly string _standardSummary;
    private readonly Action<bool>? _onCompleted;
    private readonly bool _isModeless;

    private readonly TextBox _search = new();
    private readonly TextBox _batchHeightBox = new();
    private readonly DataGrid _grid = new();
    private readonly TextBlock _summary = new();
    private readonly TextBlock _feedbackText = new();
    private readonly Border _feedbackPanel = new();
    private UIElement _bodyCard = null!;
    private UIElement _footerPanel = null!;
    private Button _dockToggleButton = null!;

    private bool _decisionDelivered;
    private bool _confirmedResult;
    private bool _isCompactPeek;
    private Rect _savedNormalBounds;

    private TranslationPreviewWindow(
        Document? document,
        List<PreviewRowItem> rows,
        TranslationMode mode,
        LayoutSettings? layout,
        string? drawingStandard,
        bool isModeless,
        Action<bool>? onCompleted)
    {
        _document = document;
        _allRows = rows;
        _isModeless = isModeless;
        _onCompleted = onCompleted;
        _heightPolicySummary = TextStyleAdjustCalculator.FormatSummary(layout);
        _standardSummary = DrawingStandards.GetShortName(drawingStandard);
        var modeLabel = mode == TranslationMode.DesignNote ? "设计说明" : "工程文字";
        Title = $"译文校对与确认（{modeLabel} · {_standardSummary}） - {AppVersionInfo.ProductName}";
        Width = 1220;
        Height = 690;
        MinWidth = 880;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        foreach (var row in _allRows)
        {
            row.PropertyChanged += OnRowPropertyChanged;
        }

        Closed += (_, _) =>
        {
            foreach (var row in _allRows)
            {
                row.PropertyChanged -= OnRowPropertyChanged;
            }
            OpenWindows.Remove(this);
            if (_isModeless)
            {
                TranslationSessionRegistry.UnregisterPreview(_document);
            }
            DeliverDecisionOnce(_confirmedResult);
        };

        Content = BuildContent(modeLabel);
        RefreshFilter();
        Loaded += (_, _) => FitToWorkArea();
    }

    /// <summary>
    /// 以非模态浮动窗口打开译文校对界面，允许用户在点击「定位」后直接在 AutoCAD 视口中滚轮缩放与查看周边图元。
    /// </summary>
    public static TranslationPreviewWindow ShowModeless(
        Document document,
        List<PreviewRowItem> rows,
        TranslationMode mode,
        LayoutSettings? layout,
        string? drawingStandard,
        Action<bool> onCompleted)
    {
        EnsureDocumentDestroyHook();
        var window = new TranslationPreviewWindow(document, rows, mode, layout, drawingStandard, isModeless: true, onCompleted);
        _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        OpenWindows.Add(window);
        TranslationSessionRegistry.RegisterPreview(document);
        window.Show();
        return window;
    }

    public static bool ShowDialogWindow(
        List<PreviewRowItem> rows,
        TranslationMode mode,
        LayoutSettings? layout = null,
        string? drawingStandard = null,
        Document? document = null)
    {
        var window = new TranslationPreviewWindow(document, rows, mode, layout, drawingStandard, isModeless: false, onCompleted: null);
        _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        return window.ShowDialog() == true;
    }

    public static void CloseAll()
    {
        foreach (var win in OpenWindows.ToArray())
        {
            try
            {
                win.SafeCancelClose();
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

    public void SafeCancelClose()
    {
        try
        {
            if (Dispatcher.CheckAccess())
            {
                _confirmedResult = false;
                Close();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        _confirmedResult = false;
                        Close();
                    }
                    catch { }
                }));
            }
        }
        catch { }
    }

    private static void EnsureDocumentDestroyHook()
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
        if (e.Document is null) return;
        foreach (var win in OpenWindows.Where(w => ReferenceEquals(w._document, e.Document)).ToArray())
        {
            win.SafeCancelClose();
        }
    }

    private void DeliverDecisionOnce(bool confirmed)
    {
        if (_decisionDelivered) return;
        _decisionDelivered = true;
        _onCompleted?.Invoke(confirmed);
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewRowItem.Selected) or nameof(PreviewRowItem.HeightManuallyEdited))
        {
            UpdateSummary();
        }
    }

    private UIElement BuildContent(string modeLabel)
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel();
        var rightHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var badge = UiTheme.Badge($"{modeLabel} · {_standardSummary} · 共 {_allRows.Count} 项 · {_heightPolicySummary}", StatusKind.Info);
        badge.Margin = new Thickness(0, 0, 8, 0);
        rightHeader.Children.Add(badge);

        _dockToggleButton = UiTheme.Button("贴边看图", (_, _) => ToggleCompactPeek(), ButtonKind.Secondary, 88);
        _dockToggleButton.ToolTip = "临时折叠为右上角迷你条以便完整查看已定位的原图位置，再次点击即可还原校对列表";
        _dockToggleButton.Margin = new Thickness(0);
        rightHeader.Children.Add(_dockToggleButton);

        DockPanel.SetDock(rightHeader, Dock.Right);
        header.Children.Add(rightHeader);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("译文校对确认", 20));
        titleStack.Children.Add(UiTheme.Caption("点击任意行右侧「定位」可自动切换布局并在原图中居中高亮该文字；双击“字高”或“待写回译文”列可直接修改。确认后单次事务写入图纸，支持一次 UNDO 撤回。"));
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var cardContent = new Grid();
        cardContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        cardContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var toolbar = new DockPanel();
        var quickButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var locateCurrentBtn = UiTheme.Button("定位当前行", (_, _) => LocateSelectedRow(), ButtonKind.Secondary, 96);
        locateCurrentBtn.ToolTip = "在 AutoCAD 视口中居中缩放并高亮当前选中行对应的原图文字";
        locateCurrentBtn.IsEnabled = _document is not null;
        quickButtons.Children.Add(locateCurrentBtn);

        quickButtons.Children.Add(CreateToolbarDivider());

        var batchLabel = new TextBlock
        {
            Text = "批量字高：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 4, 0)
        };
        quickButtons.Children.Add(batchLabel);

        _batchHeightBox.Width = 72;
        _batchHeightBox.Height = 34;
        _batchHeightBox.Margin = new Thickness(0, 0, 6, 0);
        _batchHeightBox.VerticalContentAlignment = VerticalAlignment.Center;
        _batchHeightBox.HorizontalContentAlignment = HorizontalAlignment.Right;
        _batchHeightBox.ToolTip = "输入字高（0.05–9999，输入 0 恢复各行原字高并锁定），点击右侧按钮批量应用到当前已勾选行";
        _batchHeightBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ApplyBatchHeight();
            }
        };
        quickButtons.Children.Add(_batchHeightBox);
        quickButtons.Children.Add(UiTheme.Button("应用字高", (_, _) => ApplyBatchHeight(), ButtonKind.Secondary, 84));

        quickButtons.Children.Add(CreateToolbarDivider());
        quickButtons.Children.Add(UiTheme.Button("全选", (_, _) => SetAllSelected(true), ButtonKind.Secondary, 68));
        quickButtons.Children.Add(UiTheme.Button("全不选", (_, _) => SetAllSelected(false), ButtonKind.Secondary, 74));
        DockPanel.SetDock(quickButtons, Dock.Right);
        toolbar.Children.Add(quickButtons);

        var searchWrap = new StackPanel { Orientation = Orientation.Horizontal };
        _search.Width = 230;
        _search.Height = 34;
        _search.ToolTip = "按原文、译文、图层、实体类型或字高筛选";
        _search.TextChanged += (_, _) => RefreshFilter();
        searchWrap.Children.Add(_search);
        searchWrap.Children.Add(UiTheme.Button("清除筛选", (_, _) => _search.Clear(), ButtonKind.Ghost, 74));
        toolbar.Children.Add(searchWrap);
        cardContent.Children.Add(toolbar);

        ConfigureGrid();
        Grid.SetRow(_grid, 2);
        cardContent.Children.Add(_grid);

        _bodyCard = UiTheme.Card(cardContent, new Thickness(14));
        Grid.SetRow(_bodyCard, 2);
        root.Children.Add(_bodyCard);

        var footerStack = new StackPanel();
        _feedbackText.FontSize = 12;
        _feedbackText.Foreground = UiTheme.TextSecondary;
        _feedbackText.TextWrapping = TextWrapping.Wrap;
        _feedbackText.Text = _document is not null
            ? "提示：点击任意行「定位」或上方「定位当前行」即可在原图中居中高亮该文字；非模态窗口支持直接在 CAD 中滚轮缩放核对上下文。"
            : "提示：双击“字高”或“待写回译文”列可直接编辑单条内容。";
        _feedbackPanel.Background = UiTheme.SurfaceMuted;
        _feedbackPanel.BorderBrush = UiTheme.Border;
        _feedbackPanel.BorderThickness = new Thickness(1);
        _feedbackPanel.CornerRadius = new CornerRadius(6);
        _feedbackPanel.Padding = new Thickness(10, 6, 10, 6);
        _feedbackPanel.Margin = new Thickness(0, 0, 0, 10);
        _feedbackPanel.Child = _feedbackText;
        footerStack.Children.Add(_feedbackPanel);

        var footer = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = UiTheme.Button("放弃写回", (_, _) => FinishAndClose(confirmed: false), ButtonKind.Secondary, 96);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(UiTheme.Button("确认写回图纸", (_, _) =>
        {
            _grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _grid.CommitEdit(DataGridEditingUnit.Row, true);
            if (_document is not null && !TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
            {
                SetFeedback("当前图纸正在执行其他 AutoCAD 命令（如夹点编辑/测量/移动），请先在 CAD 中按 ESC 结束命令后再点击「确认写回图纸」（您的校对修改已安全保留）。", StatusKind.Warning);
                MessageBox.Show(
                    this,
                    "当前 AutoCAD 图纸正在执行其他命令，暂时无法写回。\n\n请先点击 CAD 绘图区按 ESC 结束当前命令，再点击「确认写回图纸」（已校对的内容不会丢失）。",
                    AppVersionInfo.ProductName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
            FinishAndClose(confirmed: true);
        }, ButtonKind.Primary, 124));
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);

        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.Foreground = UiTheme.TextSecondary;
        footer.Children.Add(_summary);
        footerStack.Children.Add(footer);

        _footerPanel = footerStack;
        Grid.SetRow(_footerPanel, 4);
        root.Children.Add(_footerPanel);

        return root;
    }

    private static Border CreateToolbarDivider() => new()
    {
        Width = 1,
        Height = 20,
        Background = UiTheme.Border,
        Margin = new Thickness(8, 0, 10, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private void FinishAndClose(bool confirmed)
    {
        _confirmedResult = confirmed;
        if (!_isModeless)
        {
            DialogResult = confirmed;
        }
        Close();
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
        _grid.MinRowHeight = 36;
        _grid.AlternatingRowBackground = UiTheme.SurfaceMuted;
        _grid.SelectionMode = DataGridSelectionMode.Single;

        var wrapDisplayStyle = new Style(typeof(TextBlock));
        wrapDisplayStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        wrapDisplayStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(2, 4, 2, 4)));

        var wrapEditStyle = new Style(typeof(TextBox));
        wrapEditStyle.Setters.Add(new Setter(TextBox.TextWrappingProperty, TextWrapping.Wrap));
        wrapEditStyle.Setters.Add(new Setter(TextBox.AcceptsReturnProperty, true));
        wrapEditStyle.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Top));

        var heightDisplayStyle = new Style(typeof(TextBlock));
        heightDisplayStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        heightDisplayStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        heightDisplayStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(4, 4, 8, 4)));
        heightDisplayStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding("HeightToolTip")));
        var editedTrigger = new DataTrigger { Binding = new Binding("HeightManuallyEdited"), Value = true };
        editedTrigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, UiTheme.AccentText));
        editedTrigger.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
        heightDisplayStyle.Triggers.Add(editedTrigger);

        var heightEditStyle = new Style(typeof(TextBox));
        heightEditStyle.Setters.Add(new Setter(TextBox.TextAlignmentProperty, TextAlignment.Right));
        heightEditStyle.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        heightEditStyle.Setters.Add(new Setter(TextBox.PaddingProperty, new Thickness(4, 2, 6, 2)));

        var heightHeader = new TextBlock
        {
            Text = "字高",
            ToolTip = "双击可修改单条字高（0.05–9999，输入 0 恢复原字高并锁定）；修改后写回时严格锁定不再自动缩小"
        };

        _grid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "写回",
            Width = new DataGridLength(52),
            Binding = new Binding("Selected") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "类型",
            Width = new DataGridLength(128),
            IsReadOnly = true,
            Binding = new Binding("EntityType")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "图层",
            Width = new DataGridLength(98),
            IsReadOnly = true,
            Binding = new Binding("Layer")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = heightHeader,
            Width = new DataGridLength(84),
            ElementStyle = heightDisplayStyle,
            EditingElementStyle = heightEditStyle,
            Binding = new Binding("EditableHeightText") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "原文",
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
            IsReadOnly = true,
            ElementStyle = wrapDisplayStyle,
            Binding = new Binding("SourcePreview")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "待写回译文（可双击多行编辑）",
            Width = new DataGridLength(1.22, DataGridLengthUnitType.Star),
            ElementStyle = wrapDisplayStyle,
            EditingElementStyle = wrapEditStyle,
            Binding = new Binding("EditablePreviewText") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }
        });

        // 操作列：一键定位到原图文字位置
        var locateTemplate = new DataTemplate();
        var locateBtnFactory = new FrameworkElementFactory(typeof(Button));
        locateBtnFactory.SetValue(Button.ContentProperty, "定位");
        locateBtnFactory.SetValue(Button.HeightProperty, 26.0);
        locateBtnFactory.SetValue(Button.MinWidthProperty, 48.0);
        locateBtnFactory.SetValue(Button.FontSizeProperty, 11.5);
        locateBtnFactory.SetValue(Button.PaddingProperty, new Thickness(8, 0, 8, 0));
        locateBtnFactory.SetValue(Button.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        locateBtnFactory.SetValue(Button.VerticalAlignmentProperty, VerticalAlignment.Center);
        locateBtnFactory.SetValue(Button.BackgroundProperty, UiTheme.Surface);
        locateBtnFactory.SetValue(Button.ForegroundProperty, UiTheme.TextPrimary);
        locateBtnFactory.SetValue(Button.BorderBrushProperty, UiTheme.BorderStrong);
        locateBtnFactory.SetValue(Button.BorderThicknessProperty, new Thickness(1));
        locateBtnFactory.SetValue(Button.IsEnabledProperty, _document is not null);
        locateBtnFactory.SetValue(Button.ToolTipProperty, "在 AutoCAD 视口中自动切换布局、居中缩放并高亮该原图文字");
        locateBtnFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowLocateClick));
        locateTemplate.VisualTree = locateBtnFactory;

        _grid.Columns.Add(new DataGridTemplateColumn
        {
            Header = "定位",
            Width = new DataGridLength(68),
            IsReadOnly = true,
            CellTemplate = locateTemplate
        });

        _grid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateSummary));
    }

    private void OnRowLocateClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PreviewRowItem row)
        {
            return;
        }
        _grid.SelectedItem = row;
        LocateRow(row);
    }

    private void LocateSelectedRow()
    {
        if (_grid.SelectedItem is not PreviewRowItem row)
        {
            SetFeedback("请先在列表中选中一行，或直接点击目标行右侧的「定位」按钮。", StatusKind.Warning);
            return;
        }
        LocateRow(row);
    }

    private void LocateRow(PreviewRowItem row)
    {
        if (_document is null)
        {
            SetFeedback("当前预览未绑定活动图纸上下文，无法定位。", StatusKind.Warning);
            return;
        }

        if (CadEntityLocator.LocatePreviewRow(_document, row, out var msg))
        {
            SetFeedback(msg + "（如被窗口遮挡，可点右上角「贴边看图」快速折叠窗口）", StatusKind.Info);
        }
        else
        {
            SetFeedback(msg, StatusKind.Warning);
        }
    }

    private void ToggleCompactPeek()
    {
        if (!_isCompactPeek)
        {
            _savedNormalBounds = new Rect(Left, Top, Width, Height);
            _bodyCard.Visibility = Visibility.Collapsed;
            _footerPanel.Visibility = Visibility.Collapsed;
            MinHeight = 96;
            MinWidth = 420;
            Height = 104;
            Width = 560;
            var area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left + 16, area.Right - Width - 20);
            Top = area.Top + 16;
            _dockToggleButton.Content = "展开校对";
            _isCompactPeek = true;
        }
        else
        {
            _bodyCard.Visibility = Visibility.Visible;
            _footerPanel.Visibility = Visibility.Visible;
            MinHeight = 480;
            MinWidth = 880;
            if (_savedNormalBounds.Width >= 880 && _savedNormalBounds.Height >= 480)
            {
                Left = _savedNormalBounds.Left;
                Top = _savedNormalBounds.Top;
                Width = _savedNormalBounds.Width;
                Height = _savedNormalBounds.Height;
            }
            else
            {
                Width = 1220;
                Height = 690;
                FitToWorkArea();
            }
            _dockToggleButton.Content = "贴边看图";
            _isCompactPeek = false;
        }
    }

    private void SetFeedback(string message, StatusKind kind)
    {
        _feedbackText.Text = message;
        _feedbackText.Foreground = kind switch
        {
            StatusKind.Warning => UiTheme.Warning,
            StatusKind.Error => UiTheme.Danger,
            StatusKind.Success => UiTheme.Success,
            StatusKind.Info => UiTheme.AccentText,
            _ => UiTheme.TextSecondary
        };
    }

    private void ApplyBatchHeight()
    {
        _grid.CommitEdit(DataGridEditingUnit.Cell, true);
        _grid.CommitEdit(DataGridEditingUnit.Row, true);

        if (!TextStyleAdjustCalculator.TryParsePreviewHeight(_batchHeightBox.Text, out var parsed, out var restoreOriginal))
        {
            MessageBox.Show(
                this,
                "请输入 0.05～9999 之间的有效字高数值（输入 0 可恢复已勾选行的原字高并锁定）。",
                AppVersionInfo.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            _batchHeightBox.Focus();
            _batchHeightBox.SelectAll();
            return;
        }

        if (_grid.ItemsSource is not IEnumerable<PreviewRowItem> visible)
        {
            return;
        }

        var targets = visible.Where(r => r.Selected).ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(
                this,
                "当前筛选结果中没有已勾选的行，请先勾选需要修改字高的条目。",
                AppVersionInfo.ProductName,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        foreach (var row in targets)
        {
            row.SetManualHeight(restoreOriginal ? (double?)null : parsed, restoreOriginal);
        }

        UpdateSummary();
    }

    private void RefreshFilter()
    {
        var query = _search.Text.Trim();
        var filtered = string.IsNullOrWhiteSpace(query)
            ? _allRows
            : _allRows.Where(r =>
                RuntimeCompatibility.Contains(r.SourcePreview, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.FinalText, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.Layer, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.EntityType, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(r.EditableHeightText, query, StringComparison.OrdinalIgnoreCase)).ToList();
        _grid.ItemsSource = filtered;
        UpdateSummary();
    }

    private void SetAllSelected(bool selected)
    {
        if (_grid.ItemsSource is IEnumerable<PreviewRowItem> visible)
        {
            foreach (var row in visible) row.Selected = selected;
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        var selectedCount = _allRows.Count(x => x.Selected);
        var editedHeightCount = _allRows.Count(x => x.Selected && x.HeightManuallyEdited);
        _summary.Text = editedHeightCount > 0
            ? $"已勾选 {selectedCount} / {_allRows.Count} 项准备写回图纸 · 已手动锁定字高 {editedHeightCount} 项"
            : $"已勾选 {selectedCount} / {_allRows.Count} 项准备写回图纸";
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }
}
