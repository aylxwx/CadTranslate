using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;

namespace CadTranslate;

/// <summary>
/// 写回前译文校对与单条编辑窗口：
/// 适合重要出图审校，支持筛选、勾选、双击微调单条字高与译文（及批量设字高）后单次事务统一写回（一次 UNDO 全部撤回）。
/// </summary>
public sealed class TranslationPreviewWindow : Window
{
    private readonly List<PreviewRowItem> _allRows;
    private readonly string _heightPolicySummary;
    private readonly string _standardSummary;
    private readonly TextBox _search = new();
    private readonly TextBox _batchHeightBox = new();
    private readonly DataGrid _grid = new();
    private readonly TextBlock _summary = new();

    private TranslationPreviewWindow(List<PreviewRowItem> rows, TranslationMode mode, LayoutSettings? layout, string? drawingStandard)
    {
        _allRows = rows;
        _heightPolicySummary = TextStyleAdjustCalculator.FormatSummary(layout);
        _standardSummary = DrawingStandards.GetShortName(drawingStandard);
        var modeLabel = mode == TranslationMode.DesignNote ? "设计说明" : "工程文字";
        Title = $"译文校对与确认（{modeLabel} · {_standardSummary}） - {AppVersionInfo.ProductName}";
        Width = 1160;
        Height = 680;
        MinWidth = 840;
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
        };

        Content = BuildContent(modeLabel);
        RefreshFilter();
        Loaded += (_, _) => FitToWorkArea();
    }

    public static bool ShowDialogWindow(List<PreviewRowItem> rows, TranslationMode mode, LayoutSettings? layout = null, string? drawingStandard = null)
    {
        var window = new TranslationPreviewWindow(rows, mode, layout, drawingStandard);
        _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        return window.ShowDialog() == true;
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
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel();
        var badge = UiTheme.Badge($"{modeLabel} · {_standardSummary} · 共 {_allRows.Count} 项 · {_heightPolicySummary}", StatusKind.Info);
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("译文校对确认", 20));
        titleStack.Children.Add(UiTheme.Caption("双击“字高”或“待写回译文”列可直接修改单条记录；手动修改的字高写回时将严格锁定不再自动缩小。确认后单次事务写入图纸，支持一次 UNDO 撤回。"));
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var cardContent = new Grid();
        cardContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        cardContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var toolbar = new DockPanel();
        var quickButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var batchLabel = new TextBlock
        {
            Text = "批量字高：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 4, 0)
        };
        quickButtons.Children.Add(batchLabel);

        _batchHeightBox.Width = 76;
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

        var divider = new Border
        {
            Width = 1,
            Height = 20,
            Background = UiTheme.Border,
            Margin = new Thickness(8, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        quickButtons.Children.Add(divider);
        quickButtons.Children.Add(UiTheme.Button("全选", (_, _) => SetAllSelected(true), ButtonKind.Secondary, 72));
        quickButtons.Children.Add(UiTheme.Button("全不选", (_, _) => SetAllSelected(false), ButtonKind.Secondary, 78));
        DockPanel.SetDock(quickButtons, Dock.Right);
        toolbar.Children.Add(quickButtons);

        var searchWrap = new StackPanel { Orientation = Orientation.Horizontal };
        _search.Width = 240;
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

        var bodyCard = UiTheme.Card(cardContent, new Thickness(14));
        Grid.SetRow(bodyCard, 2);
        root.Children.Add(bodyCard);

        var footer = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = UiTheme.Button("放弃写回", (_, _) => { DialogResult = false; Close(); }, ButtonKind.Secondary, 96);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(UiTheme.Button("确认写回图纸", (_, _) =>
        {
            _grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _grid.CommitEdit(DataGridEditingUnit.Row, true);
            DialogResult = true;
            Close();
        }, ButtonKind.Primary, 124));
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);

        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.Foreground = UiTheme.TextSecondary;
        footer.Children.Add(_summary);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        return root;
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
            Width = new DataGridLength(54),
            Binding = new Binding("Selected") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "类型",
            Width = new DataGridLength(138),
            IsReadOnly = true,
            Binding = new Binding("EntityType")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "图层",
            Width = new DataGridLength(104),
            IsReadOnly = true,
            Binding = new Binding("Layer")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = heightHeader,
            Width = new DataGridLength(90),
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
            Width = new DataGridLength(1.25, DataGridLengthUnitType.Star),
            ElementStyle = wrapDisplayStyle,
            EditingElementStyle = wrapEditStyle,
            Binding = new Binding("EditablePreviewText") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }
        });

        _grid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateSummary));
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
