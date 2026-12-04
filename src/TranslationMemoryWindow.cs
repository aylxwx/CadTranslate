using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;

namespace CadTranslate;

/// <summary>
/// 项目级持久翻译记忆库管理窗口（CADTRANSLATETM）：
/// 支持搜索、按标准/人工确认状态筛选、双击直接修订译文（自动提升为人工确认）、JSON 团队共享导入导出与清理未确认缓存。
/// </summary>
public sealed class TranslationMemoryWindow : Window
{
    private readonly TranslationMemoryService _service = TranslationMemoryService.Default;
    private List<TranslationMemoryEntry> _allEntries = new();
    private readonly TextBox _search = new();
    private readonly ComboBox _standardFilter = new();
    private readonly CheckBox _verifiedOnly = new();
    private readonly DataGrid _grid = new();
    private readonly TextBlock _summary = new();
    private bool _isDirty;

    private TranslationMemoryWindow()
    {
        Title = $"项目翻译记忆库管理 - {AppVersionInfo.ProductName}";
        Width = 1080;
        Height = 680;
        MinWidth = 820;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        _allEntries = _service.LoadAllSnapshot();
        Content = BuildContent();
        RefreshFilter();
        Loaded += (_, _) => FitToWorkArea();
    }

    public static void ShowDialogWindow(Window? owner = null)
    {
        var win = new TranslationMemoryWindow();
        if (owner is not null)
        {
            win.Owner = owner;
        }
        else
        {
            _ = new WindowInteropHelper(win) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        }
        win.ShowDialog();
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel();
        var ioBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        ioBtns.Children.Add(UiTheme.Button("导入共享记忆库...", (_, _) => ImportMemory(), ButtonKind.Secondary, 132));
        ioBtns.Children.Add(UiTheme.Button("导出记忆库...", (_, _) => ExportMemory(), ButtonKind.Secondary, 112));
        ioBtns.Children.Add(UiTheme.Button("清理未确认缓存", (_, _) => ClearUnverified(), ButtonKind.Ghost, 118));
        DockPanel.SetDock(ioBtns, Dock.Right);
        header.Children.Add(ioBtns);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("跨图纸持久翻译记忆库（TM）", 20));
        titleStack.Children.Add(UiTheme.Caption("人工校对确认过的词句优先 0ms 离线秒出，确保整套数十张施工图译法 100% 统一；双击“目标译文”可直接修订并锁定。"));
        header.Children.Add(titleStack);
        root.Children.Add(header);

        var cardGrid = new Grid();
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var toolbar = new DockPanel();
        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var delBtn = UiTheme.Button("删除选中行", (_, _) => DeleteSelected(), ButtonKind.Danger, 96);
        rightTools.Children.Add(delBtn);
        DockPanel.SetDock(rightTools, Dock.Right);
        toolbar.Children.Add(rightTools);

        var filters = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _search.Width = 260;
        _search.Height = 34;
        _search.ToolTip = "搜索原文或译文";
        _search.TextChanged += (_, _) => RefreshFilter();
        filters.Children.Add(_search);
        filters.Children.Add(UiTheme.Button("清除", (_, _) => _search.Clear(), ButtonKind.Ghost, 58));

        _standardFilter.Width = 148;
        _standardFilter.Height = 34;
        _standardFilter.Margin = new Thickness(8, 0, 12, 0);
        _standardFilter.Items.Add(new ComboBoxItem { Content = "全部图纸标准", Tag = "" });
        foreach (var std in DrawingStandards.All)
        {
            _standardFilter.Items.Add(new ComboBoxItem { Content = std.ShortName, Tag = std.Code });
        }
        _standardFilter.SelectedIndex = 0;
        _standardFilter.SelectionChanged += (_, _) => RefreshFilter();
        filters.Children.Add(_standardFilter);

        _verifiedOnly.Content = "仅看人工审定项";
        _verifiedOnly.VerticalAlignment = VerticalAlignment.Center;
        _verifiedOnly.Checked += (_, _) => RefreshFilter();
        _verifiedOnly.Unchecked += (_, _) => RefreshFilter();
        filters.Children.Add(_verifiedOnly);

        toolbar.Children.Add(filters);
        cardGrid.Children.Add(toolbar);

        ConfigureGrid();
        Grid.SetRow(_grid, 2);
        cardGrid.Children.Add(_grid);
        var card = UiTheme.Card(cardGrid, new Thickness(14));
        Grid.SetRow(card, 2);
        root.Children.Add(card);

        var footer = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = UiTheme.Button("取消", (_, _) => Close(), ButtonKind.Secondary, 82);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(UiTheme.Button("保存修改", (_, _) => SaveAndClose(), ButtonKind.Primary, 106));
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
        _grid.SelectionMode = DataGridSelectionMode.Extended;
        _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        _grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        _grid.HorizontalGridLinesBrush = UiTheme.Border;
        _grid.BorderBrush = UiTheme.Border;
        _grid.BorderThickness = new Thickness(1);
        _grid.MinRowHeight = 35;
        _grid.AlternatingRowBackground = UiTheme.SurfaceMuted;

        var wrapStyle = new Style(typeof(TextBlock));
        wrapStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        wrapStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(4, 4, 4, 4)));

        _grid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "人工审定",
            Width = new DataGridLength(74),
            Binding = new Binding("IsVerified") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "方向",
            Width = new DataGridLength(72),
            IsReadOnly = true,
            Binding = new Binding("SourceLanguage")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "目标",
            Width = new DataGridLength(64),
            IsReadOnly = true,
            Binding = new Binding("TargetLanguage")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "标准",
            Width = new DataGridLength(70),
            IsReadOnly = true,
            Binding = new Binding("DrawingStandard")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "原文",
            Width = new DataGridLength(1.05, DataGridLengthUnitType.Star),
            IsReadOnly = true,
            ElementStyle = wrapStyle,
            Binding = new Binding("SourceText")
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "目标译文（双击可直接修订）",
            Width = new DataGridLength(1.25, DataGridLengthUnitType.Star),
            ElementStyle = wrapStyle,
            Binding = new Binding("TranslatedText") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }
        });
        _grid.Columns.Add(new DataGridTextColumn
        {
            Header = "复用次数",
            Width = new DataGridLength(78),
            IsReadOnly = true,
            Binding = new Binding("HitCount")
        });

        _grid.CellEditEnding += (_, e) =>
        {
            if (e.EditAction == DataGridEditAction.Commit && e.Row.Item is TranslationMemoryEntry entry)
            {
                entry.IsVerified = true;
                entry.UpdatedAt = DateTimeOffset.Now;
                _isDirty = true;
                Dispatcher.BeginInvoke(new Action(UpdateSummary));
            }
        };

        _grid.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && _grid.SelectedItems.Count > 0 && Keyboard.FocusedElement is not TextBox)
            {
                DeleteSelected();
                e.Handled = true;
            }
        };
    }

    private void RefreshFilter()
    {
        var query = _search.Text.Trim();
        var stdTag = (_standardFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var onlyVerified = _verifiedOnly.IsChecked == true;

        IEnumerable<TranslationMemoryEntry> items = _allEntries;
        if (!string.IsNullOrWhiteSpace(stdTag))
        {
            items = items.Where(x => string.Equals(x.DrawingStandard, stdTag, StringComparison.OrdinalIgnoreCase));
        }
        if (onlyVerified)
        {
            items = items.Where(x => x.IsVerified);
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            items = items.Where(x =>
                RuntimeCompatibility.Contains(x.SourceText, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(x.TranslatedText, query, StringComparison.OrdinalIgnoreCase));
        }

        _grid.ItemsSource = items.ToList();
        UpdateSummary();
    }

    private void DeleteSelected()
    {
        var selected = _grid.SelectedItems.Cast<TranslationMemoryEntry>().ToList();
        if (selected.Count == 0) return;
        foreach (var item in selected)
        {
            _allEntries.Remove(item);
        }
        _isDirty = true;
        RefreshFilter();
    }

    private void ClearUnverified()
    {
        if (_isDirty)
        {
            _service.SaveAllFromEditor(_allEntries);
            _isDirty = false;
        }
        var removed = _service.ClearUnverified();
        _allEntries = _service.LoadAllSnapshot();
        RefreshFilter();
        MessageBox.Show(this, $"已清理 {removed} 条未人工确认的自动缓存项（人工审定项已全部保留）。", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ImportMemory()
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入共享翻译记忆库",
            Filter = "翻译记忆库 (*.json)|*.json|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            if (_isDirty)
            {
                _service.SaveAllFromEditor(_allEntries);
                _isDirty = false;
            }
            var (added, updated) = _service.ImportJson(dlg.FileName);
            _allEntries = _service.LoadAllSnapshot();
            RefreshFilter();
            MessageBox.Show(this, $"导入成功：新增 {added} 条，更新 {updated} 条。", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导入记忆库失败：{ex.Message}", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportMemory()
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出翻译记忆库供团队共享",
            FileName = $"同圆CAD翻译记忆库-{DateTime.Now:yyyyMMdd}.json",
            Filter = "翻译记忆库 JSON (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            if (_isDirty)
            {
                _service.SaveAllFromEditor(_allEntries);
                _isDirty = false;
            }
            _service.ExportJson(dlg.FileName);
            MessageBox.Show(this, $"记忆库已导出至：\n{dlg.FileName}", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败：{ex.Message}", AppVersionInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveAndClose()
    {
        _grid.CommitEdit(DataGridEditingUnit.Cell, true);
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        _service.SaveAllFromEditor(_allEntries);
        _isDirty = false;
        DialogResult = true;
        Close();
    }

    private void UpdateSummary()
    {
        var verifiedCount = _allEntries.Count(x => x.IsVerified);
        _summary.Text = $"记忆库共 {_allEntries.Count:N0} 条（人工审定锁定 {verifiedCount:N0} 条）";
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }
}
