using Microsoft.Win32;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CadTranslate;

public sealed class GlossaryManagementWindow : Window
{
    private enum TermFilterKind { All, Enabled, Disabled, Duplicates }

    private readonly GlossaryService _service = new();
    private readonly string _path;
    private GlossaryDocument _document;
    private readonly ComboBox _direction = new();
    private readonly TextBox _search = new();
    private readonly TreeView _categories = new();
    private readonly DataGrid _terms = new();
    private readonly TextBlock _summary = new();
    private readonly TextBlock _feedback = new();
    private readonly Border _feedbackPanel = new();
    private readonly Button _deleteTermButton;
    private readonly Dictionary<TermFilterKind, Button> _filterChips = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private string? _selectedCategoryId;
    private TermFilterKind _activeFilter = TermFilterKind.All;
    private bool _isDirty;
    private bool _backupOnSave;
    private bool _suppressSelectionRefresh;

    private GlossaryManagementWindow()
    {
        _path = AppSettings.Load().ResolveGlossaryPath();
        _document = Clone(_service.LoadDocument(_path));
        UpdateWindowTitle();
        Width = 1200;
        Height = 780;
        MinWidth = 880;
        MinHeight = 580;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        _deleteTermButton = UiTheme.Button("删除词条", DeleteSelectedTerms, ButtonKind.Danger, 92);
        _deleteTermButton.IsEnabled = false;
        Content = BuildContent();

        Loaded += (_, _) => FitToWorkArea();
        Closing += OnWindowClosing;
        Closed += (_, _) => _searchTimer.Stop();

        RefreshCategories();
        RefreshTerms();

        if (!string.IsNullOrWhiteSpace(GlossaryService.LastLoadWarning))
        {
            // 词库文件损坏时，保存前强制再备份一次，并明确提示用户
            _backupOnSave = true;
            SetFeedback(GlossaryService.LastLoadWarning! + " 保存前请确认词条内容。", StatusKind.Warning);
        }
    }

    public static void ShowDialogWindow(Window? owner = null)
    {
        var window = new GlossaryManagementWindow();
        if (owner is not null)
        {
            window.Owner = owner;
        }
        else
        {
            _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        }
        window.ShowDialog();
    }

    private void UpdateWindowTitle()
    {
        var dirtyMark = _isDirty ? " *" : string.Empty;
        Title = $"专业词库管理{dirtyMark} - {AppVersionInfo.ProductName}";
    }

    private void MarkDirty()
    {
        if (!_isDirty)
        {
            _isDirty = true;
            UpdateWindowTitle();
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isDirty && DialogResult != true)
        {
            var answer = MessageBox.Show(
                this,
                "当前词库存在未保存的修改，确定放弃修改并关闭吗？",
                "未保存的修改",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
            }
        }
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = BuildHeader();
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var body = BuildBody();
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var footer = BuildFooter();
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);
        return root;
    }

    private UIElement BuildHeader()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel();
        title.Children.Add(UiTheme.Heading("建筑工程专业词库", 20));
        title.Children.Add(new TextBlock
        {
            Text = "左侧勾选可快速启停专业与标准分类；双击表格可编辑中文、通用英文（国标）、美标英文（US）、欧标英文（EU）与俄文（美/欧留空自动继承通用英文）。",
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        grid.Children.Add(title);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        tools.Children.Add(new TextBlock
        {
            Text = "显示方向",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 8, 0)
        });
        _direction.Items.Add("中文 → 英语");
        _direction.Items.Add("英语 → 中文");
        _direction.Items.Add("中文 → 俄语");
        _direction.SelectedIndex = 0;
        _direction.MinWidth = 148;
        _direction.Height = 34;
        _direction.SelectionChanged += (_, _) => { ConfigureTermColumns(); RefreshTerms(); };
        tools.Children.Add(_direction);
        Grid.SetColumn(tools, 1);
        grid.Children.Add(tools);
        return grid;
    }

    private UIElement BuildBody()
    {
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260), MinWidth = 210, MaxWidth = 340 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 520 });

        var categoryCard = UiTheme.Card(BuildCategoryPanel(), new Thickness(14));
        Grid.SetColumn(categoryCard, 0);
        split.Children.Add(categoryCard);

        var termCard = UiTheme.Card(BuildTermPanel(), new Thickness(14));
        Grid.SetColumn(termCard, 2);
        split.Children.Add(termCard);
        return split;
    }

    private UIElement BuildCategoryPanel()
    {
        var panel = new DockPanel();
        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(UiTheme.Heading("专业分类", 15));
        var addCategory = UiTheme.Button("+ 新建", (_, _) => AddCategory(null), ButtonKind.Ghost, 62);
        addCategory.Height = 28;
        addCategory.Padding = new Thickness(6, 0, 6, 0);
        Grid.SetColumn(addCategory, 1);
        header.Children.Add(addCategory);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var hint = UiTheme.Caption("勾选启停分类；右键分类可新建子分类、重命名或删除。");
        hint.Margin = new Thickness(0, 10, 0, 0);
        DockPanel.SetDock(hint, Dock.Bottom);
        panel.Children.Add(hint);

        _categories.BorderThickness = new Thickness(0);
        _categories.Background = Brushes.Transparent;
        _categories.Padding = new Thickness(2);
        _categories.PreviewMouseRightButtonDown += OnCategoryRightMouseDown;
        _categories.SelectedItemChanged += (_, args) =>
        {
            if (_suppressSelectionRefresh) return;
            _selectedCategoryId = (args.NewValue as TreeViewItem)?.Tag as string;
            RefreshTerms();
        };
        _categories.ContextMenu = BuildCategoryMenu();
        panel.Children.Add(_categories);
        return panel;
    }

    private void OnCategoryRightMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 修复 WPF TreeView 右键不切换选中节点导致误删旧分类的问题
        var item = FindVisualParent<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item is not null)
        {
            item.IsSelected = true;
            item.Focus();
            _selectedCategoryId = item.Tag as string;
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T target) return target;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private UIElement BuildTermPanel()
    {
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toolbar = new Grid();
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchPanel = new Grid { MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left };
        searchPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _search.MinWidth = 250;
        _search.Height = 34;
        _search.ToolTip = "搜索中文、通用英文、美标英文、欧标英文或俄文术语（Esc 清空）";
        _search.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RefreshTerms(); };
        _search.KeyDown += (_, args) => { if (args.Key == Key.Escape) { _searchTimer.Stop(); _search.Clear(); RefreshTerms(); args.Handled = true; } };
        searchPanel.Children.Add(_search);
        var clear = UiTheme.Button("清除", (_, _) => { _searchTimer.Stop(); _search.Clear(); RefreshTerms(); }, ButtonKind.Ghost, 54);
        clear.Height = 34;
        Grid.SetColumn(clear, 1);
        searchPanel.Children.Add(clear);
        toolbar.Children.Add(searchPanel);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var add = UiTheme.Button("+ 新增词条", AddTerm, ButtonKind.Primary, 102);
        add.IsDefault = false;
        actions.Children.Add(add);
        actions.Children.Add(_deleteTermButton);
        Grid.SetColumn(actions, 1);
        toolbar.Children.Add(actions);
        panel.Children.Add(toolbar);

        // 快速状态筛选条
        var filterBar = new WrapPanel();
        AddFilterChip(filterBar, TermFilterKind.All, "全部词条");
        AddFilterChip(filterBar, TermFilterKind.Enabled, "仅已启用");
        AddFilterChip(filterBar, TermFilterKind.Disabled, "仅已禁用");
        AddFilterChip(filterBar, TermFilterKind.Duplicates, "重复中文词条");
        Grid.SetRow(filterBar, 2);
        panel.Children.Add(filterBar);

        ConfigureDataGrid();
        ConfigureTermColumns();
        Grid.SetRow(_terms, 4);
        panel.Children.Add(_terms);

        var summaryPanel = new Grid();
        summaryPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        summaryPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _summary.Foreground = UiTheme.TextSecondary;
        _summary.VerticalAlignment = VerticalAlignment.Center;
        summaryPanel.Children.Add(_summary);
        var editHint = UiTheme.Caption("双击编辑，Enter 提交，Delete 删除选中行");
        editHint.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(editHint, 1);
        summaryPanel.Children.Add(editHint);
        Grid.SetRow(summaryPanel, 6);
        panel.Children.Add(summaryPanel);
        return panel;
    }

    private void AddFilterChip(Panel container, TermFilterKind kind, string label)
    {
        var chip = UiTheme.ChipButton(label, (_, _) =>
        {
            _activeFilter = kind;
            foreach (var pair in _filterChips)
            {
                UiTheme.SetChipState(pair.Value, pair.Key == _activeFilter);
            }
            RefreshTerms();
        }, active: kind == _activeFilter);
        _filterChips[kind] = chip;
        container.Children.Add(chip);
    }

    private void ConfigureDataGrid()
    {
        _terms.AutoGenerateColumns = false;
        _terms.CanUserAddRows = false;
        _terms.CanUserDeleteRows = false;
        _terms.CanUserReorderColumns = true;
        _terms.CanUserResizeColumns = true;
        _terms.CanUserSortColumns = true;
        _terms.SelectionMode = DataGridSelectionMode.Extended;
        _terms.SelectionUnit = DataGridSelectionUnit.FullRow;
        _terms.HeadersVisibility = DataGridHeadersVisibility.Column;
        _terms.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        _terms.HorizontalGridLinesBrush = UiTheme.Border;
        _terms.VerticalGridLinesBrush = Brushes.Transparent;
        _terms.BorderBrush = UiTheme.Border;
        _terms.BorderThickness = new Thickness(1);
        _terms.RowHeight = 35;
        _terms.ColumnHeaderHeight = 36;
        _terms.AlternatingRowBackground = UiTheme.SurfaceMuted;
        _terms.SelectionChanged += (_, _) => _deleteTermButton.IsEnabled = _terms.SelectedItems.Count > 0;
        _terms.CellEditEnding += (_, args) =>
        {
            if (args.EditAction == DataGridEditAction.Commit)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _terms.CommitEdit(DataGridEditingUnit.Row, true);
                    MarkDirty();
                    SetFeedback("编辑已应用到当前词库，点击“保存并关闭”后写入磁盘。", StatusKind.Success);
                    UpdateSummary();
                }), DispatcherPriority.Background);
            }
        };
        _terms.PreviewKeyDown += (_, args) =>
        {
            // 修复原逻辑反转：仅在非单元格文本编辑状态按 Delete 时触发删除确认
            if (args.Key == Key.Delete && _terms.SelectedItems.Count > 0 && Keyboard.FocusedElement is not TextBox)
            {
                DeleteSelectedTerms(this, new RoutedEventArgs());
                args.Handled = true;
            }
        };
    }

    private void ConfigureTermColumns()
    {
        _terms.Columns.Clear();
        _terms.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = "启用",
            Width = new DataGridLength(60),
            Binding = new Binding("Enabled") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });

        var dir = _direction.SelectedIndex;
        if (dir == 1)
        {
            _terms.Columns.Add(TextColumn("通用英文(国标)", "En", 1.00));
            _terms.Columns.Add(TextColumn("美标英文(US)", "EnUs", 0.95));
            _terms.Columns.Add(TextColumn("欧标英文(EU)", "EnEu", 0.95));
            _terms.Columns.Add(TextColumn("中文", "Zh", 0.95));
            _terms.Columns.Add(TextColumn("俄文", "Ru", 0.75));
        }
        else if (dir == 2)
        {
            _terms.Columns.Add(TextColumn("中文", "Zh", 0.95));
            _terms.Columns.Add(TextColumn("俄文", "Ru", 1.05));
            _terms.Columns.Add(TextColumn("通用英文(国标)", "En", 0.90));
            _terms.Columns.Add(TextColumn("美标英文(US)", "EnUs", 0.85));
            _terms.Columns.Add(TextColumn("欧标英文(EU)", "EnEu", 0.85));
        }
        else
        {
            _terms.Columns.Add(TextColumn("中文", "Zh", 0.95));
            _terms.Columns.Add(TextColumn("通用英文(国标)", "En", 1.00));
            _terms.Columns.Add(TextColumn("美标英文(US)", "EnUs", 0.95));
            _terms.Columns.Add(TextColumn("欧标英文(EU)", "EnEu", 0.95));
            _terms.Columns.Add(TextColumn("俄文", "Ru", 0.75));
        }

        _terms.Columns.Add(new DataGridTextColumn
        {
            Header = "优先级",
            Width = new DataGridLength(74),
            Binding = new Binding("Priority") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus, ValidatesOnExceptions = true }
        });
    }

    private static DataGridTextColumn TextColumn(string header, string property, double star) => new()
    {
        Header = header,
        Width = new DataGridLength(star, DataGridLengthUnitType.Star),
        MinWidth = 120,
        Binding = new Binding(property) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus }
    };

    private UIElement BuildFooter()
    {
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _feedbackPanel.Background = UiTheme.AccentSoft;
        _feedbackPanel.CornerRadius = new CornerRadius(6);
        _feedbackPanel.Padding = new Thickness(11, 7, 11, 7);
        _feedback.Text = "所有修改仅在点击“保存并关闭”后写入词库文件。";
        _feedback.Foreground = UiTheme.AccentText;
        _feedback.TextWrapping = TextWrapping.Wrap;
        _feedbackPanel.Child = _feedback;
        panel.Children.Add(_feedbackPanel);

        var buttons = new Grid();
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        var importBtn = UiTheme.Button("导入 JSON/CSV", Import, ButtonKind.Secondary, 114);
        importBtn.Margin = new Thickness(0);
        left.Children.Add(importBtn);
        left.Children.Add(UiTheme.Button("导出 JSON", ExportJson, ButtonKind.Secondary, 90));
        left.Children.Add(UiTheme.Button("导出 CSV", ExportCsv, ButtonKind.Secondary, 86));
        left.Children.Add(UiTheme.Button("恢复默认", RestoreDefault, ButtonKind.Secondary, 90));
        buttons.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = UiTheme.Button("取消", (_, _) => Close(), ButtonKind.Secondary, 80);
        cancel.IsCancel = true;
        right.Children.Add(cancel);
        right.Children.Add(UiTheme.Button("保存并关闭", SaveAndClose, ButtonKind.Primary, 112));
        Grid.SetColumn(right, 1);
        buttons.Children.Add(right);

        Grid.SetRow(buttons, 2);
        panel.Children.Add(buttons);
        return panel;
    }

    private ContextMenu BuildCategoryMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("新建顶层分类", (_, _) => AddCategory(null)));
        menu.Items.Add(MenuItem("新建子分类", (_, _) => AddCategory(_selectedCategoryId)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("启用 / 禁用该分类", (_, _) => ToggleSelectedCategoryEnabled()));
        menu.Items.Add(MenuItem("重命名分类", (_, _) => RenameCategory()));
        menu.Items.Add(MenuItem("删除分类...", (_, _) => DeleteCategory()));
        return menu;
    }

    private static MenuItem MenuItem(string text, RoutedEventHandler action)
    {
        var item = new MenuItem { Header = text, Padding = new Thickness(12, 6, 12, 6) };
        item.Click += action;
        return item;
    }

    private void RefreshCategories()
    {
        _suppressSelectionRefresh = true;
        try
        {
            // 预统计每个分类的直接与子孙词条数，避免 O(C*N) 重复扫描
            var directCounts = _document.Terms
                .GroupBy(x => x.CategoryId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            _categories.Items.Clear();
            var all = new TreeViewItem
            {
                Header = $"全部分类  ({_document.Terms.Count:N0})",
                Tag = (string?)null,
                IsSelected = _selectedCategoryId is null,
                IsExpanded = true,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(2, 4, 2, 4)
            };
            _categories.Items.Add(all);

            foreach (var category in _document.Categories.Where(x => x.ParentId is null).OrderBy(x => x.SortOrder))
            {
                all.Items.Add(CreateCategoryNode(category, directCounts));
            }
        }
        finally
        {
            _suppressSelectionRefresh = false;
        }
    }

    private TreeViewItem CreateCategoryNode(GlossaryCategory category, Dictionary<string, int> directCounts)
    {
        var descendantIds = GetDescendantIds(category.Id);
        var totalCount = descendantIds.Sum(id => directCounts.TryGetValue(id, out var c) ? c : 0);

        var headerPanel = new StackPanel { Orientation = Orientation.Horizontal };
        var check = new CheckBox
        {
            IsChecked = category.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "勾选启用该专业分类，取消勾选则在翻译时忽略此分类"
        };
        check.Click += (_, e) =>
        {
            e.Handled = true;
            category.Enabled = check.IsChecked == true;
            MarkDirty();
            SetFeedback($"分类“{category.Name}”已{(category.Enabled ? "启用" : "禁用")}，保存后生效。", StatusKind.Success);
            RefreshCategories();
        };
        headerPanel.Children.Add(check);
        headerPanel.Children.Add(new TextBlock
        {
            Text = $"{category.Name} ({totalCount:N0})",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = category.Enabled ? UiTheme.TextPrimary : UiTheme.TextMuted
        });

        var node = new TreeViewItem
        {
            Header = headerPanel,
            Tag = category.Id,
            IsSelected = string.Equals(category.Id, _selectedCategoryId, StringComparison.OrdinalIgnoreCase),
            IsExpanded = true,
            Padding = new Thickness(2, 3, 2, 3),
            ContextMenu = _categories.ContextMenu
        };

        foreach (var child in _document.Categories.Where(x => x.ParentId == category.Id).OrderBy(x => x.SortOrder))
        {
            node.Items.Add(CreateCategoryNode(child, directCounts));
        }

        return node;
    }

    private void RefreshTerms()
    {
        var query = _search.Text.Trim();
        var categoryIds = _selectedCategoryId is null
            ? _document.Categories.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : GetDescendantIds(_selectedCategoryId);

        IEnumerable<GlossaryEntry> filtered = _document.Terms.Where(x => categoryIds.Contains(x.CategoryId));

        switch (_activeFilter)
        {
            case TermFilterKind.Enabled:
                filtered = filtered.Where(x => x.Enabled);
                break;
            case TermFilterKind.Disabled:
                filtered = filtered.Where(x => !x.Enabled);
                break;
            case TermFilterKind.Duplicates:
                var dupSet = _document.Terms
                    .Where(x => !string.IsNullOrWhiteSpace(x.Zh))
                    .GroupBy(x => x.Zh.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                filtered = filtered.Where(x => dupSet.Contains(x.Zh.Trim()));
                break;
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(term =>
                RuntimeCompatibility.Contains(term.Zh, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(term.En, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(term.EnUs, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(term.EnEu, query, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(term.Ru, query, StringComparison.OrdinalIgnoreCase));
        }

        _terms.ItemsSource = filtered
            .OrderByDescending(x => x.Enabled)
            .ThenByDescending(x => x.Priority)
            .ThenBy(x => x.Zh, StringComparer.Ordinal)
            .ToList();
        _deleteTermButton.IsEnabled = false;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var visible = (_terms.ItemsSource as ICollection<GlossaryEntry>)?.Count ?? _terms.Items.Count;
        var enabledCount = _document.Terms.Count(x => x.Enabled);
        var singleCharCount = _document.Terms.Count(x => x.Enabled && x.Zh.Trim().Length == 1);
        _summary.Text = $"显示 {visible:N0} 条 · 全部 {_document.Terms.Count:N0} 条 · 已启用 {enabledCount:N0} 条（单字词 {singleCharCount} 条已自动开启防误替换保护）";
    }

    private void AddTerm(object? sender, RoutedEventArgs args)
    {
        var category = _selectedCategoryId ?? _document.Categories.FirstOrDefault()?.Id;
        if (category is null)
        {
            SetFeedback("请先新建一个专业分类。", StatusKind.Warning);
            AddCategory(null);
            category = _selectedCategoryId;
        }
        if (category is null) return;

        var term = new GlossaryEntry { CategoryId = category, Id = Guid.NewGuid().ToString("N"), Enabled = true, Priority = 100 };
        _document.Terms.Add(term);
        MarkDirty();

        // 先停止防抖定时器再清空搜索框，避免 200ms 后 RefreshTerms 打断正在进行的行内编辑。
        _searchTimer.Stop();
        if (!string.IsNullOrEmpty(_search.Text))
        {
            _search.Text = string.Empty;
            _searchTimer.Stop();
        }
        if (_activeFilter != TermFilterKind.All)
        {
            _activeFilter = TermFilterKind.All;
            foreach (var pair in _filterChips) UiTheme.SetChipState(pair.Value, pair.Key == TermFilterKind.All);
        }

        RefreshCategories();
        RefreshTerms();
        _terms.SelectedItem = term;
        _terms.ScrollIntoView(term);
        _terms.CurrentCell = new DataGridCellInfo(term, _terms.Columns[1]);
        _terms.Focus();
        _terms.BeginEdit();
        SetFeedback("已新增空白词条，请直接填写中英文内容。", StatusKind.Success);
    }

    private void DeleteSelectedTerms(object? sender, RoutedEventArgs args)
    {
        var selected = _terms.SelectedItems.Cast<GlossaryEntry>().ToList();
        if (selected.Count == 0)
        {
            SetFeedback("请先选择需要删除的词条。", StatusKind.Warning);
            return;
        }
        var preview = string.Join("、", selected.Take(3).Select(x => string.IsNullOrWhiteSpace(x.Zh) ? "空白词条" : x.Zh));
        if (selected.Count > 3) preview += $" 等 {selected.Count} 条";
        var message = $"确定删除“{preview}”吗？\n\n删除将在保存后生效。";
        if (MessageBox.Show(this, message, "确认删除词条", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var ids = selected.Select(x => x.Id).ToHashSet();
        _document.Terms.RemoveAll(x => ids.Contains(x.Id));
        MarkDirty();
        RefreshCategories();
        RefreshTerms();
        SetFeedback($"已移除 {selected.Count} 条词条，保存后生效。", StatusKind.Success);
    }

    private void ToggleSelectedCategoryEnabled()
    {
        var category = _document.Categories.FirstOrDefault(x => x.Id == _selectedCategoryId);
        if (category is null)
        {
            SetFeedback("请先选择一个具体分类。", StatusKind.Warning);
            return;
        }
        category.Enabled = !category.Enabled;
        MarkDirty();
        RefreshCategories();
        SetFeedback($"分类“{category.Name}”已{(category.Enabled ? "启用" : "禁用")}，保存后生效。", StatusKind.Success);
    }

    private void AddCategory(string? parentId)
    {
        var name = Prompt("新建分类", "分类名称", "新分类");
        if (string.IsNullOrWhiteSpace(name)) return;
        var trimmed = name!.Trim();
        if (_document.Categories.Any(x => x.ParentId == parentId && string.Equals(x.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "同一级中已存在同名分类。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var category = new GlossaryCategory { Name = trimmed, ParentId = parentId, SortOrder = (_document.Categories.Count + 1) * 10 };
        _document.Categories.Add(category);
        _selectedCategoryId = category.Id;
        MarkDirty();
        RefreshCategories();
        RefreshTerms();
        SetFeedback($"已新建分类“{category.Name}”。", StatusKind.Success);
    }

    private void RenameCategory()
    {
        var category = _document.Categories.FirstOrDefault(x => x.Id == _selectedCategoryId);
        if (category is null)
        {
            SetFeedback("请先选择需要重命名的分类。", StatusKind.Warning);
            return;
        }
        var name = Prompt("重命名分类", "新的分类名称", category.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        category.Name = name!.Trim();
        MarkDirty();
        RefreshCategories();
        SetFeedback("分类名称已更新，保存后生效。", StatusKind.Success);
    }

    private void DeleteCategory()
    {
        var category = _document.Categories.FirstOrDefault(x => x.Id == _selectedCategoryId);
        if (category is null)
        {
            SetFeedback("请先选择需要删除的分类。", StatusKind.Warning);
            return;
        }
        var ids = GetDescendantIds(category.Id);
        var childCount = ids.Count - 1;
        var termCount = _document.Terms.Count(x => ids.Contains(x.CategoryId));
        var message = $"确定删除分类“{category.Name}”吗？\n\n将同时删除 {childCount} 个子分类和 {termCount} 条词条。删除将在保存后生效。";
        if (MessageBox.Show(this, message, "确认删除分类", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        _document.Categories.RemoveAll(x => ids.Contains(x.Id));
        _document.Terms.RemoveAll(x => ids.Contains(x.CategoryId));
        _selectedCategoryId = null;
        MarkDirty();
        RefreshCategories();
        RefreshTerms();
        SetFeedback($"已移除分类“{category.Name}”及其内容。", StatusKind.Success);
    }

    private void Import(object? sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog { Filter = "词库文件 (*.json;*.csv)|*.json;*.csv|JSON 词库|*.json|Excel CSV 词库|*.csv|所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            GlossaryDocument imported = dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? GlossaryService.ImportCsv(dialog.FileName)
                : GlossaryService.ParseDocumentJson(File.ReadAllText(dialog.FileName, Encoding.UTF8));

            if (imported.Categories.Count == 0 || imported.Terms.Count == 0)
            {
                throw new InvalidOperationException("词库中没有可用的分类或词条。");
            }

            _document = imported;
            _selectedCategoryId = null;
            _backupOnSave = true;
            MarkDirty();
            RefreshCategories();
            RefreshTerms();
            SetFeedback($"导入成功：{imported.Categories.Count} 个分类，{imported.Terms.Count:N0} 条词条。保存时将自动备份旧词库。", StatusKind.Success);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            SetFeedback("词库导入失败，请检查文件格式。", StatusKind.Error);
        }
    }

    private void ExportJson(object? sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog { Filter = "JSON 词库|*.json", FileName = "同圆CAD翻译助手词库.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_document, AppSettings.JsonOptions), Encoding.UTF8);
            SetFeedback("JSON 词库已导出到：" + dialog.FileName, StatusKind.Success);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportCsv(object? sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog { Filter = "Excel CSV 词库|*.csv", FileName = "同圆CAD翻译助手词库.csv" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            GlossaryService.ExportCsv(dialog.FileName, _document);
            SetFeedback("CSV 词库已导出（UTF-8 BOM，可用 Excel 直接打开）：" + dialog.FileName, StatusKind.Success);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RestoreDefault(object? sender, RoutedEventArgs args)
    {
        if (MessageBox.Show(
                this,
                "确定恢复内置默认建筑专业词库吗？\n\n当前窗口中的所有未保存修改将丢失，点击“保存并关闭”时会自动备份现有磁盘词库。",
                "确认恢复默认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        var builtin = _service.CreateDefaultDocument();
        if (builtin.Terms.Count == 0)
        {
            MessageBox.Show(this, "未找到内置默认词库文件 glossary.default.json，无法恢复。", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _document = Clone(builtin);
        _selectedCategoryId = null;
        _backupOnSave = true;
        MarkDirty();
        RefreshCategories();
        RefreshTerms();
        SetFeedback($"已加载内置默认词库（{_document.Categories.Count} 个分类，{_document.Terms.Count:N0} 条），保存时将自动备份原词库。", StatusKind.Success);
    }

    private void SaveAndClose(object? sender, RoutedEventArgs args)
    {
        _terms.CommitEdit(DataGridEditingUnit.Cell, true);
        _terms.CommitEdit(DataGridEditingUnit.Row, true);
        var invalid = _document.Terms.Where(x => x.Enabled && (string.IsNullOrWhiteSpace(x.Zh) ||
            (string.IsNullOrWhiteSpace(x.En) && string.IsNullOrWhiteSpace(x.EnUs) && string.IsNullOrWhiteSpace(x.EnEu) && string.IsNullOrWhiteSpace(x.Ru)))).ToList();
        if (invalid.Count > 0)
        {
            var result = MessageBox.Show(
                this,
                $"有 {invalid.Count} 条已启用词条缺少中文或对应外文译文。\n\n是否自动禁用这些不完整词条并继续保存？",
                "词库完整性检查",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);
            if (result != MessageBoxResult.Yes) return;
            foreach (var term in invalid) term.Enabled = false;
        }

        _service.SaveDocument(_path, _document, createBackup: _backupOnSave);
        _isDirty = false;
        DialogResult = true;
        Close();
    }

    private void SetFeedback(string text, StatusKind kind)
    {
        var (fg, bg) = UiTheme.ResolveStatusColors(kind);
        _feedback.Text = text;
        _feedback.Foreground = fg;
        _feedbackPanel.Background = bg;
    }

    private HashSet<string> GetDescendantIds(string? root)
    {
        var ids = _document.Categories
            .Where(x => root is null || string.Equals(x.Id, root, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var item in _document.Categories.Where(x => x.ParentId is not null && ids.Contains(x.ParentId!)))
            {
                if (ids.Add(item.Id)) changed = true;
            }
        }
        return ids;
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }

    private string? Prompt(string title, string label, string initial)
    {
        var window = new Window
        {
            Title = title,
            Width = 420,
            Height = 188,
            MinWidth = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this
        };
        UiTheme.ApplyWindow(window);
        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.Medium });
        var input = new TextBox { Text = initial, Height = 34 };
        Grid.SetRow(input, 2);
        root.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = UiTheme.Button("取消", (_, _) => window.Close(), ButtonKind.Secondary, 74);
        cancel.IsCancel = true;
        var ok = UiTheme.Button("确定", (_, _) => { window.DialogResult = true; window.Close(); }, ButtonKind.Primary, 74);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);
        window.Content = root;
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return window.ShowDialog() == true ? input.Text : null;
    }

    private static GlossaryDocument Clone(GlossaryDocument document) =>
        JsonSerializer.Deserialize<GlossaryDocument>(JsonSerializer.Serialize(document, AppSettings.JsonOptions), AppSettings.JsonOptions) ?? new();
}
