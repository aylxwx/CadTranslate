using Autodesk.Windows;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace CadTranslate;

public sealed class TranslationSettingsWindow : Window
{
    private readonly ComboBox _providerType = new();
    private readonly TextBox _endpoint = new();
    private readonly Border _endpointSchemeBadge = new();
    private readonly TextBlock _endpointSchemeText = new();
    private readonly PasswordBox _apiKey = new();
    private readonly TextBox _apiKeyVisible = new();
    private readonly Button _toggleKeyButton;
    private readonly ComboBox _modelCombo = new();
    private readonly Button _fetchModelsButton;
    private readonly TextBlock _modelStatusText = new();
    private readonly Button _testConnectionButton;
    private readonly Border _testResultBanner = new();
    private readonly TextBlock _testResultText = new();
    private readonly Border _offlineNoticeCard = new();
    private readonly ComboBox _offlinePolicyCombo = new();

    private readonly TextBlock _currentLanguageBadgeText = new();
    private readonly ComboBox _discipline = new();
    private readonly ComboBox _drawingStandard = new();
    private readonly TextBlock _drawingStandardHint = new();
    private readonly CheckBox _usUppercaseStyle = new();
    private readonly ComboBox _outputMode = new();
    private readonly ComboBox _glossaryMode = new();
    private readonly CheckBox _useExactGlossaryFastPath = new();
    private readonly CheckBox _useTranslationMemory = new();
    private readonly CheckBox _mergeBrokenLinesInNormalMode = new();
    private readonly CheckBox _skipNonTranslatableCodes = new();
    private readonly CheckBox _includeMLeaders = new();
    private readonly CheckBox _includeBlockAttributes = new();
    private readonly CheckBox _penetrateBlockDefinitions = new();
    private readonly CheckBox _clonePenetratedBlocksLocally = new();
    private readonly CheckBox _includeDimensions = new();
    private readonly TextBox _protectedKeywords = new();

    private readonly TextBox _timeoutSeconds = new();
    private readonly TextBox _batchSize = new();
    private readonly TextBox _maxConcurrentRequests = new();
    private readonly TextBlock _currentHeightModeText = new();
    private readonly CheckBox _detectPseudoTableCells = new();
    private readonly CheckBox _offsetTranslatedLayerVertically = new();
    private readonly TextBox _dbTextMinWidthFactor = new();
    private readonly TextBox _dbTextMinScale = new();
    private readonly TextBox _tableMinScale = new();
    private readonly TextBox _tableMaxRowRatio = new();
    private readonly CheckBox _tableAllowExpansion = new();
    private readonly CheckBox _showProgressWindow = new();
    private readonly CheckBox _previewBeforeApply = new();
    private readonly CheckBox _allowOnlineTranslation = new();
    private TabControl _tabs = new();

    private readonly AppSettings _settings;
    private string _currentSourceLanguage;
    private string _currentTargetLanguage;
    private bool _keyVisible;
    private bool _clearApiKeyRequested;
    private string _lastAutoFetchKey = string.Empty;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _modelsCts;

    private TranslationSettingsWindow(AppSettings settings, int initialTabIndex = 0)
    {
        _settings = settings;
        _currentSourceLanguage = settings.Provider.SourceLanguage;
        _currentTargetLanguage = settings.Provider.TargetLanguage;

        Title = $"翻译设置 - {AppVersionInfo.ProductName}";
        Width = 800;
        Height = 740;
        MinWidth = 640;
        MinHeight = 560;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        UiTheme.ApplyWindow(this);

        _toggleKeyButton = UiTheme.Button("显示", ToggleKeyVisibility, ButtonKind.Secondary, 58);
        _fetchModelsButton = UiTheme.Button("获取模型", (_, _) => _ = FetchModelsAsync(openDropdownOnSuccess: true, silent: false), ButtonKind.Secondary, 90);
        _testConnectionButton = UiTheme.Button("测试连接", TestConnectionAsync, ButtonKind.Secondary, 92);

        Content = BuildContent();
        if (initialTabIndex >= 0 && initialTabIndex < _tabs.Items.Count)
        {
            _tabs.SelectedIndex = initialTabIndex;
        }
        Populate(settings);
        Loaded += (_, _) =>
        {
            FitToWorkArea();
            TriggerAutoFetchModelsIfReady();
        };
        Closed += (_, _) =>
        {
            try { _probeCts?.Cancel(); _probeCts?.Dispose(); } catch { }
            try { _modelsCts?.Cancel(); _modelsCts?.Dispose(); } catch { }
        };
        UpdateProviderUi();
        UpdateEndpointBadge();
        UpdateLanguageBadge();
    }

    public static void ShowDialogWindow() => ShowDialogWindow(null, 0);

    public static bool ShowDialogWindow(Window? owner, int initialTabIndex = 0)
    {
        var window = new TranslationSettingsWindow(AppSettings.Load(), initialTabIndex);
        if (owner is not null)
        {
            window.Owner = owner;
        }
        else
        {
            _ = new WindowInteropHelper(window) { Owner = ComponentManager.ApplicationWindow };
        }
        return window.ShowDialog() == true;
    }

    private UIElement BuildContent()
    {
        var root = new DockPanel { LastChildFill = true };

        var header = BuildHeader();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = BuildFooter();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        _tabs = new TabControl { Margin = new Thickness(20, 4, 20, 12) };
        _tabs.Items.Add(new TabItem { Header = "模型服务", Content = WrapScroll(BuildProviderTab()) });
        _tabs.Items.Add(new TabItem { Header = "工程翻译", Content = WrapScroll(BuildEngineeringTab()) });
        _tabs.Items.Add(new TabItem { Header = "排版与性能", Content = WrapScroll(BuildLayoutAndPerformanceTab()) });
        root.Children.Add(_tabs);

        return root;
    }

    private UIElement BuildHeader()
    {
        var border = new Border
        {
            Background = UiTheme.Surface,
            BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(22, 16, 22, 14)
        };
        var dock = new DockPanel();
        var version = UiTheme.Badge($"V{AppVersionInfo.Version}", StatusKind.Info);
        DockPanel.SetDock(version, Dock.Right);
        dock.Children.Add(version);

        var left = new StackPanel();
        left.Children.Add(UiTheme.Heading("翻译设置", 19));
        left.Children.Add(new TextBlock
        {
            Text = "配置模型服务与自动拉取模型、工程专业语境、内置词库策略及防重叠排版参数（翻译语言已在功能区独立切换）。",
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        dock.Children.Add(left);
        border.Child = dock;
        return border;
    }

    private static ScrollViewer WrapScroll(UIElement content) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Padding = new Thickness(0, 12, 4, 8),
        Content = content
    };

    private UIElement BuildProviderTab()
    {
        var stack = new StackPanel();

        // 快速预设条
        var presetPanel = new StackPanel();
        presetPanel.Children.Add(SectionHeader("常用服务商预设", "点击快速填入标准接口地址与推荐模型；填入 API Key 后会自动获取该服务商的可用模型列表。"));
        var chips = new WrapPanel();
        chips.Children.Add(UiTheme.ChipButton("DeepSeek", (_, _) => ApplyPreset("openai-compatible", "https://api.deepseek.com/chat/completions", "deepseek-chat")));
        chips.Children.Add(UiTheme.ChipButton("OpenAI", (_, _) => ApplyPreset("openai-compatible", "https://api.openai.com/v1/chat/completions", "gpt-4o-mini")));
        chips.Children.Add(UiTheme.ChipButton("阿里云百炼 (Qwen)", (_, _) => ApplyPreset("openai-compatible", "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions", "qwen-plus")));
        chips.Children.Add(UiTheme.ChipButton("硅基流动", (_, _) => ApplyPreset("openai-compatible", "https://api.siliconflow.cn/v1/chat/completions", "Qwen/Qwen2.5-32B-Instruct")));
        chips.Children.Add(UiTheme.ChipButton("自定义 REST", (_, _) => ApplyPreset("rest", "https://translate.example.internal/api/translate", "")));
        chips.Children.Add(UiTheme.ChipButton("非AI翻译 [灰度]", (_, _) => ApplyNonAiPreset()));
        presetPanel.Children.Add(chips);
        stack.Children.Add(UiTheme.Card(presetPanel, new Thickness(16)));
        stack.Children.Add(new Border { Height = 12 });

        // 接口与认证表单（API Key 位于模型名称上方，模型名称支持自动获取下拉选择 + 手动输入）
        var formPanel = new StackPanel();
        formPanel.Children.Add(SectionHeader("接口与认证", "先配置 API 地址与 API Key，再自动获取并下拉选择模型名称（同时支持随时手动输入）；或切换「非AI翻译 [灰度]」免 API 使用纯词库模式。"));
        var form = CreateForm(5);

        _providerType.Items.Add(new ComboBoxItem { Content = "OpenAI Compatible（推荐：支持长句与全语种）", Tag = ProviderTypes.OpenAiCompatible });
        _providerType.Items.Add(new ComboBoxItem { Content = "自定义 REST 中转接口", Tag = ProviderTypes.Rest });
        _providerType.Items.Add(new ComboBoxItem { Content = "非AI翻译 [灰度]（纯词库与独立英文词库，支持中英互译，不支持长句）", Tag = ProviderTypes.LocalOffline });
        _providerType.Height = 34;
        _providerType.SelectionChanged += (_, _) =>
        {
            UpdateProviderUi();
            UpdateEndpointBadge();
        };

        ConfigureTextInput(_endpoint);
        _endpoint.TextChanged += (_, _) => UpdateEndpointBadge();
        _endpoint.LostFocus += (_, _) => TriggerAutoFetchModelsIfReady();

        _endpointSchemeText.FontSize = 11;
        _endpointSchemeText.FontWeight = FontWeights.SemiBold;
        _endpointSchemeBadge.CornerRadius = new CornerRadius(10);
        _endpointSchemeBadge.Padding = new Thickness(8, 3, 8, 3);
        _endpointSchemeBadge.Margin = new Thickness(8, 0, 0, 0);
        _endpointSchemeBadge.VerticalAlignment = VerticalAlignment.Center;
        _endpointSchemeBadge.Child = _endpointSchemeText;

        var endpointRow = new Grid();
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        endpointRow.Children.Add(_endpoint);
        Grid.SetColumn(_endpointSchemeBadge, 1);
        endpointRow.Children.Add(_endpointSchemeBadge);

        // API Key（置顶在模型名称上方）
        _apiKey.Height = 34;
        ConfigureTextInput(_apiKeyVisible);
        _apiKeyVisible.Visibility = Visibility.Collapsed;
        _apiKey.PasswordChanged += (_, _) =>
        {
            if (!_keyVisible && !string.IsNullOrEmpty(_apiKey.Password)) _clearApiKeyRequested = false;
        };
        _apiKeyVisible.TextChanged += (_, _) =>
        {
            if (_keyVisible && !string.IsNullOrEmpty(_apiKeyVisible.Text)) _clearApiKeyRequested = false;
        };
        _apiKey.LostFocus += (_, _) => TriggerAutoFetchModelsIfReady();
        _apiKeyVisible.LostFocus += (_, _) => TriggerAutoFetchModelsIfReady();

        var keyRow = new Grid();
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyRow.Children.Add(_apiKey);
        keyRow.Children.Add(_apiKeyVisible);
        _toggleKeyButton.Height = 34;
        Grid.SetColumn(_toggleKeyButton, 1);
        keyRow.Children.Add(_toggleKeyButton);
        var clearKeyBtn = UiTheme.Button("清空", ClearApiKey, ButtonKind.Ghost, 52);
        clearKeyBtn.Height = 34;
        Grid.SetColumn(clearKeyBtn, 2);
        keyRow.Children.Add(clearKeyBtn);

        // 模型名称：可编辑下拉框 + 自动获取按钮 + 内联状态提示
        _modelCombo.Height = 34;
        _modelCombo.IsEditable = true;
        _modelCombo.IsTextSearchEnabled = true;
        _modelCombo.StaysOpenOnEdit = true;
        _modelCombo.VerticalContentAlignment = VerticalAlignment.Center;
        // 避免全局圆角 TextBox 模板在可编辑 ComboBox 内出现双层边框
        var innerTextBoxStyle = new Style(typeof(TextBox));
        innerTextBoxStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        innerTextBoxStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        innerTextBoxStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 2, 4, 2)));
        innerTextBoxStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
        innerTextBoxStyle.Setters.Add(new Setter(Control.FontFamilyProperty, UiTheme.Font));
        innerTextBoxStyle.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
        _modelCombo.Resources.Add(typeof(TextBox), innerTextBoxStyle);

        _fetchModelsButton.Height = 34;
        var modelInputRow = new Grid();
        modelInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        modelInputRow.Children.Add(_modelCombo);
        Grid.SetColumn(_fetchModelsButton, 1);
        modelInputRow.Children.Add(_fetchModelsButton);

        _modelStatusText.FontSize = 11.5;
        _modelStatusText.Foreground = UiTheme.TextMuted;
        _modelStatusText.Margin = new Thickness(0, 4, 0, 0);
        _modelStatusText.TextWrapping = TextWrapping.Wrap;
        _modelStatusText.Text = "支持点击“获取模型”自动拉取服务商模型下拉选择，也可直接手动输入任意模型名。";

        var modelBlock = new StackPanel();
        modelBlock.Children.Add(modelInputRow);
        modelBlock.Children.Add(_modelStatusText);

        // 连通性验证
        _testConnectionButton.Margin = new Thickness(0);
        _testResultText.FontSize = 12;
        _testResultText.TextWrapping = TextWrapping.Wrap;
        _testResultText.Foreground = UiTheme.TextSecondary;
        _testResultText.Text = "点击“测试连接”可立即验证接口地址、API Key 与所选模型是否可用。";
        _testResultBanner.Background = UiTheme.SurfaceMuted;
        _testResultBanner.BorderBrush = UiTheme.Border;
        _testResultBanner.BorderThickness = new Thickness(1);
        _testResultBanner.CornerRadius = new CornerRadius(6);
        _testResultBanner.Padding = new Thickness(10, 7, 10, 7);
        _testResultBanner.Margin = new Thickness(10, 0, 0, 0);
        _testResultBanner.Child = _testResultText;

        var testRow = new Grid();
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        testRow.Children.Add(_testConnectionButton);
        Grid.SetColumn(_testResultBanner, 1);
        testRow.Children.Add(_testResultBanner);

        AddRow(form, 0, "服务协议", _providerType, "DeepSeek、OpenAI、通义千问、硅基流动、Ollama、vLLM 等均选择 OpenAI Compatible。");
        AddRow(form, 1, "API 地址", endpointRow, "支持完整 chat/completions 地址或 /v1 根路径，兼容 Azure 查询参数与本机/内网 HTTP。");
        AddRow(form, 2, "API Key", keyRow, $"毫秒级写入当前用户环境变量（{_settings.Provider.ApiKeyEnvironmentVariable}），不写入 JSON；本机 localhost 可留空。");
        AddRow(form, 3, "模型名称", modelBlock);
        AddRow(form, 4, "连通性验证", testRow);

        formPanel.Children.Add(form);

        // 非AI翻译 [灰度] 专属说明与降级策略卡片（仅选中 local-offline 时显示）
        var offlineStack = new StackPanel();
        offlineStack.Children.Add(new TextBlock
        {
            Text = "非AI翻译 [灰度] — 纯词库引擎说明（零 API / 不污染专业词库）",
            FontWeight = FontWeights.SemiBold,
            Foreground = UiTheme.AccentText,
            FontSize = 13
        });
        offlineStack.Children.Add(new TextBlock
        {
            Text = $"• 免 API Key、免勾选在线发送权限，0ms 响应；内置独立英文词库（{NonAiEnglishDictionary.Instance.EntryCount:N0} 条）与专业工程词库物理隔离，绝不污染专业词库。\n" +
                   "• 支持中英互译，适用于房间名、图签、门窗表、设备材料表与常见工程短标注；明确不支持复杂长句/施工总说明翻译（长句及其他语种请切回 AI 大模型接口）。",
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 10)
        });
        _offlinePolicyCombo.Height = 34;
        _offlinePolicyCombo.Items.Add(new ComboBoxItem { Content = OfflineUnmatchedPolicies.GetDisplayName(OfflineUnmatchedPolicies.SkipSafe), Tag = OfflineUnmatchedPolicies.SkipSafe });
        _offlinePolicyCombo.Items.Add(new ComboBoxItem { Content = OfflineUnmatchedPolicies.GetDisplayName(OfflineUnmatchedPolicies.PreviewDraft), Tag = OfflineUnmatchedPolicies.PreviewDraft });
        var policyRow = new DockPanel();
        policyRow.Children.Add(new TextBlock
        {
            Text = "未完整命中策略：",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.Medium,
            Foreground = UiTheme.TextPrimary,
            Margin = new Thickness(0, 0, 10, 0)
        });
        policyRow.Children.Add(_offlinePolicyCombo);
        offlineStack.Children.Add(policyRow);

        _offlineNoticeCard.Background = UiTheme.AccentSoft;
        _offlineNoticeCard.BorderBrush = UiTheme.Accent;
        _offlineNoticeCard.BorderThickness = new Thickness(1);
        _offlineNoticeCard.CornerRadius = new CornerRadius(8);
        _offlineNoticeCard.Padding = new Thickness(14, 10, 14, 12);
        _offlineNoticeCard.Margin = new Thickness(0, 6, 0, 0);
        _offlineNoticeCard.Child = offlineStack;
        _offlineNoticeCard.Visibility = Visibility.Collapsed;
        formPanel.Children.Add(_offlineNoticeCard);

        stack.Children.Add(UiTheme.Card(formPanel, new Thickness(16)));
        return stack;
    }

    private UIElement BuildEngineeringTab()
    {
        var stack = new StackPanel();

        var domainPanel = new StackPanel();
        domainPanel.Children.Add(SectionHeader("工程专业、图纸标准与对象范围", "支持国标（GB）/ 美标（US / AIA-NCS）/ 欧标（EU / Eurocode-BS-ISO）三标准差异化术语与排版规范，语言与标准均可在功能区一键切换。"));
        var form = CreateForm(7);

        // 当前语言只读徽章 + 快捷入口（语言切换已独立出去）
        var langStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var langBadge = new Border
        {
            Background = UiTheme.AccentSoft,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 5, 11, 5),
            VerticalAlignment = VerticalAlignment.Center
        };
        _currentLanguageBadgeText.FontSize = 12.5;
        _currentLanguageBadgeText.FontWeight = FontWeights.SemiBold;
        _currentLanguageBadgeText.Foreground = UiTheme.AccentText;
        langBadge.Child = _currentLanguageBadgeText;
        langStrip.Children.Add(langBadge);

        var openLangBtn = UiTheme.Button("快速切换语言/标准...", (_, _) =>
        {
            if (LanguageSwitchWindow.ShowDialogWindow(this))
            {
                var latest = AppSettings.Load();
                _currentSourceLanguage = latest.Provider.SourceLanguage;
                _currentTargetLanguage = latest.Provider.TargetLanguage;
                SelectComboTag(_drawingStandard, DrawingStandards.Normalize(latest.Translation.DrawingStandard));
                _usUppercaseStyle.IsChecked = latest.Translation.UsUppercaseStyle;
                SelectComboTag(_outputMode, TranslationOutputModes.Normalize(latest.Translation.OutputMode));
                UpdateLanguageBadge();
                UpdateDrawingStandardUi();
            }
        }, ButtonKind.Secondary, 140);
        openLangBtn.Height = 30;
        langStrip.Children.Add(openLangBtn);

        _discipline.Height = 34;
        foreach (var item in EngineeringDisciplines.All)
        {
            _discipline.Items.Add(new ComboBoxItem { Content = item.DisplayName, Tag = item.Code });
        }

        _drawingStandard.Height = 34;
        foreach (var item in DrawingStandards.All)
        {
            _drawingStandard.Items.Add(new ComboBoxItem { Content = item.DisplayName, Tag = item.Code });
        }
        _drawingStandard.SelectionChanged += (_, _) => UpdateDrawingStandardUi();

        _drawingStandardHint.FontSize = 11.5;
        _drawingStandardHint.Foreground = UiTheme.TextMuted;
        _drawingStandardHint.TextWrapping = TextWrapping.Wrap;
        _drawingStandardHint.Margin = new Thickness(0, 5, 0, 0);

        _usUppercaseStyle.Content = "美标英文译文默认全大写（ALL CAPS，自动保护 mm/kPa/MPa/kN/m² 等 SI 单位大小写）";
        _usUppercaseStyle.Margin = new Thickness(0, 6, 0, 0);

        var stdPanel = new StackPanel();
        stdPanel.Children.Add(_drawingStandard);
        stdPanel.Children.Add(_drawingStandardHint);
        stdPanel.Children.Add(_usUppercaseStyle);

        _outputMode.Height = 34;
        _outputMode.Items.Add(new ComboBoxItem { Content = "直接替换原文（推荐单语出图）", Tag = TranslationOutputModes.Replace });
        _outputMode.Items.Add(new ComboBoxItem { Content = "双语分图层 — 原文归入 *_SRC 层，译文克隆至 *_EN/ZH/RU 层（推荐多语切换出图）", Tag = TranslationOutputModes.BilingualSeparateLayer });
        _outputMode.Items.Add(new ComboBoxItem { Content = "双语对照 — 原文换行接译文（MText/表格换行，单行自动用 / 分隔）", Tag = TranslationOutputModes.BilingualNewLine });
        _outputMode.Items.Add(new ComboBoxItem { Content = "双语对照 — 同行拼接（原文 / 译文）", Tag = TranslationOutputModes.BilingualInline });

        _mergeBrokenLinesInNormalMode.Content = "多行断句/拆碎单行自动合并为整段理解，并转为定宽 MText 自动换行";
        _mergeBrokenLinesInNormalMode.Margin = new Thickness(0, 2, 0, 2);

        var scopePanel = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
        _includeMLeaders.Content = "多重引线 (MLeader)";
        _includeMLeaders.Margin = new Thickness(0, 0, 16, 6);
        _includeBlockAttributes.Content = "块属性 (图签/房间名 Attribute)";
        _includeBlockAttributes.Margin = new Thickness(0, 0, 16, 6);
        _penetrateBlockDefinitions.Content = "免炸块穿透图块定义内部文字（自动跳过外部参照 Xref）";
        _penetrateBlockDefinitions.Margin = new Thickness(0, 0, 16, 6);
        _clonePenetratedBlocksLocally.Content = "穿透图块时仅局部克隆所选实例（安全隔离：不改动全图未选中的同名图块）";
        _clonePenetratedBlocksLocally.Margin = new Thickness(0, 0, 16, 6);
        _includeDimensions.Content = "标注附注 (Dimension 替代文字)";
        _includeDimensions.Margin = new Thickness(0, 0, 16, 6);
        _skipNonTranslatableCodes.Content = "智能跳过纯编号/标高/尺寸/配筋代号（如 DN150、C30、±0.000）";
        _skipNonTranslatableCodes.Margin = new Thickness(0, 2, 0, 0);
        scopePanel.Children.Add(_includeMLeaders);
        scopePanel.Children.Add(_includeBlockAttributes);
        scopePanel.Children.Add(_penetrateBlockDefinitions);
        scopePanel.Children.Add(_clonePenetratedBlocksLocally);
        scopePanel.Children.Add(_includeDimensions);
        scopePanel.Children.Add(_skipNonTranslatableCodes);

        ConfigureTextInput(_protectedKeywords);

        AddRow(form, 0, "当前语言方向", langStrip, "提示：在 AutoCAD 顶部“同圆CAD翻译助手 → 语言与标准”面板可随时一键切换。");
        AddRow(form, 1, "图纸标准", stdPanel);
        AddRow(form, 2, "工程专业", _discipline, "命中的对应专业词条会自动提高优先级，避免跨专业重名词误译。");
        AddRow(form, 3, "输出格式", _outputMode, "选择“双语分图层”可在“排版与图层 → 双语图层”一键切换仅看译文/仅看原文/双语同显，且不误关墙线。");
        AddRow(form, 4, "整段语义理解", _mergeBrokenLinesInNormalMode, "解决同一句话分多行书写被割裂翻译的问题；设计说明模式始终启用定宽整段重排。");
        AddRow(form, 5, "对象范围", scopePanel, "DBText 与 MText 始终包含；支持免炸块穿透设备图例/门窗大样图块内部文字。");
        AddRow(form, 6, "保护词白名单", _protectedKeywords, "可选：用逗号分隔不希望被翻译的企业简称、图号前缀或图块名关键词。");

        domainPanel.Children.Add(form);
        stack.Children.Add(UiTheme.Card(domainPanel, new Thickness(16)));
        stack.Children.Add(new Border { Height = 12 });

        // 内置专业词库卡片
        var glossaryPanel = new StackPanel();
        glossaryPanel.Children.Add(SectionHeader("内置多标准工程专业词库（5,900+ 词条）", "已内嵌 6 大专业中/英/俄标准术语库及美标（AIA/NCS）/欧标（Eurocode/BS/ISO）高频缩写与差异词，支持精确命中 0ms 本地直译。"));
        var gForm = CreateForm(4);

        _glossaryMode.Height = 34;
        _glossaryMode.Items.Add(new ComboBoxItem { Content = "智能词库提示注入（推荐：遵循术语且保持英文语法自然）", Tag = GlossaryConstraintModes.PromptHints });
        _glossaryMode.Items.Add(new ComboBoxItem { Content = "占位符严格锁定（[[T0]] 逐字强制回填）", Tag = GlossaryConstraintModes.PlaceholderLock });
        _glossaryMode.Items.Add(new ComboBoxItem { Content = "关闭词库约束", Tag = GlossaryConstraintModes.Off });

        _useExactGlossaryFastPath.Content = "精确命中内置/自定义词库时 0ms 本地秒译（如“办公室”“卫生间”“楼梯间”跳过网络请求）";
        _useTranslationMemory.Content = "启用跨图纸持久翻译记忆库（人工审校与历史译文自动入库，整套施工图 0ms 复用且译法统一）";

        var manageRow = new StackPanel { Orientation = Orientation.Horizontal };
        var manageBtn = UiTheme.Button("打开词库管理", (_, _) => GlossaryManagementWindow.ShowDialogWindow(this), ButtonKind.Secondary, 120);
        manageBtn.Margin = new Thickness(0);
        manageRow.Children.Add(manageBtn);
        var tmBtn = UiTheme.Button("打开记忆库管理", (_, _) => TranslationMemoryWindow.ShowDialogWindow(this), ButtonKind.Secondary, 128);
        manageRow.Children.Add(tmBtn);
        var manageHint = UiTheme.Caption("支持专业术语维护与团队共享记忆库导入导出。");
        manageHint.Margin = new Thickness(12, 0, 0, 0);
        manageHint.VerticalAlignment = VerticalAlignment.Center;
        manageRow.Children.Add(manageHint);

        AddRow(gForm, 0, "词库模式", _glossaryMode);
        AddRow(gForm, 1, "本地快译加速", _useExactGlossaryFastPath);
        AddRow(gForm, 2, "持久翻译记忆", _useTranslationMemory);
        AddRow(gForm, 3, "词库与记忆维护", manageRow);
        glossaryPanel.Children.Add(gForm);
        stack.Children.Add(UiTheme.Card(glossaryPanel, new Thickness(16)));

        return stack;
    }

    private UIElement BuildLayoutAndPerformanceTab()
    {
        var stack = new StackPanel();

        // 性能与交互
        var perfPanel = new StackPanel();
        perfPanel.Children.Add(SectionHeader("执行速度与交互控制", "散落标签自动合批、词库内存缓存、同图重复标注零开销复用，写回结束后仅单次 Regen。"));
        var perfForm = CreateForm(5);
        ConfigureTextInput(_batchSize, 110);
        ConfigureTextInput(_maxConcurrentRequests, 110);
        ConfigureTextInput(_timeoutSeconds, 110);

        AddRow(perfForm, 0, "每批条数", _batchSize, "允许 1–30（默认 12）；单次请求提交的最大实体数，适当增大可减少网络往返。");
        AddRow(perfForm, 1, "并发请求数", _maxConcurrentRequests, "允许 1–8（默认 4）；仅并发网络请求，CAD 写回始终在主线程安全批量执行。");
        AddRow(perfForm, 2, "请求超时（秒）", _timeoutSeconds, "允许 10–600；长设计说明建议 120 秒。");

        var uxStack = new StackPanel();
        _showProgressWindow.Content = "后台翻译时显示实时进度浮窗（支持一键中止）";
        _showProgressWindow.Margin = new Thickness(0, 2, 0, 6);
        _previewBeforeApply.Content = "写回前弹出译文校对预览窗口（支持单条/整段编辑与单次 UNDO）";
        uxStack.Children.Add(_showProgressWindow);
        uxStack.Children.Add(_previewBeforeApply);
        AddRow(perfForm, 3, "交互模式", uxStack);

        var privacyStack = new StackPanel();
        _allowOnlineTranslation.Content = "允许将选中的图纸文字发送至配置的模型/翻译服务";
        _allowOnlineTranslation.FontWeight = FontWeights.SemiBold;
        privacyStack.Children.Add(_allowOnlineTranslation);
        var notice = new Border
        {
            Background = UiTheme.WarningSoft,
            BorderBrush = UiTheme.WarningBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 8, 0, 0),
            Child = new TextBlock
            {
                Text = "保密提醒：请确认所选图纸内容允许发送至上述地址；涉密项目建议配置设计院内网/本机大模型。",
                Foreground = UiTheme.Warning,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            }
        };
        privacyStack.Children.Add(notice);
        AddRow(perfForm, 4, "在线发送权限", privacyStack);

        perfPanel.Children.Add(perfForm);
        stack.Children.Add(UiTheme.Card(perfPanel, new Thickness(16)));
        stack.Children.Add(new Border { Height = 12 });

        // 排版安全参数
        var layoutPanel = new StackPanel();
        layoutPanel.Children.Add(SectionHeader("图纸防重叠与表格适配", "当「字高调节」选中“防重叠自适应（默认）”时，写回后按 AutoCAD 真实包围盒实测宽度按以下下限自动适配，防止英文过长遮挡图元。"));
        var layoutForm = CreateForm(6);
        var modeBadge = new Border
        {
            Background = UiTheme.AccentSoft,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _currentHeightModeText
        };
        _currentHeightModeText.FontSize = 12.5;
        _currentHeightModeText.FontWeight = FontWeights.SemiBold;
        _currentHeightModeText.Foreground = UiTheme.AccentText;

        _detectPseudoTableCells.Content = "自动识别直线/多段线绘制的“线框假表格”单元格净宽，防止门窗表/图签文字撞穿竖线";
        _detectPseudoTableCells.Margin = new Thickness(0, 2, 0, 6);
        _offsetTranslatedLayerVertically.Content = "双语分图层模式下译文向下偏移 1.15 倍字高（双语同显不叠字；若仅单语切换打印可取消勾选）";
        var smartGeoStack = new StackPanel();
        smartGeoStack.Children.Add(_detectPseudoTableCells);
        smartGeoStack.Children.Add(_offsetTranslatedLayerVertically);

        ConfigureTextInput(_dbTextMinWidthFactor, 110);
        ConfigureTextInput(_dbTextMinScale, 110);
        ConfigureTextInput(_tableMinScale, 110);
        ConfigureTextInput(_tableMaxRowRatio, 110);
        _tableAllowExpansion.Content = "允许原生 TABLE 在文字变长时按行自动增高（每行仅基于原高计算一次）";

        AddRow(layoutForm, 0, "当前字高策略", modeBadge, "提示：在顶部功能区「字高调节」面板可在“防重叠自适应 / 缩放比例 / 文字高度”之间三选一切换。");
        AddRow(layoutForm, 1, "假表格与图层", smartGeoStack);
        AddRow(layoutForm, 2, "单行宽度压缩下限", _dbTextMinWidthFactor, "范围 0.50–1.00（默认 0.68）；防重叠自适应模式下优先压缩单行 WidthFactor 保持字高统一。");
        AddRow(layoutForm, 3, "单行字号缩放下限", _dbTextMinScale, "范围 0.48–1.00（默认 0.65）；防重叠自适应模式下超出宽度因子下限时再微调字高。");
        AddRow(layoutForm, 4, "表格字号缩放下限", _tableMinScale, "范围 0.45–1.00（默认 0.65）；防重叠自适应模式下用于自动缩放超宽表格文字。");

        var tableRowStack = new StackPanel();
        tableRowStack.Children.Add(_tableAllowExpansion);
        var ratioRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        ratioRow.Children.Add(new TextBlock { Text = "最大行高倍率：", VerticalAlignment = VerticalAlignment.Center, Foreground = UiTheme.TextSecondary, Margin = new Thickness(0, 0, 8, 0) });
        ratioRow.Children.Add(_tableMaxRowRatio);
        ratioRow.Children.Add(new TextBlock { Text = "（范围 1.0–4.0，默认 2.0）", VerticalAlignment = VerticalAlignment.Center, Foreground = UiTheme.TextMuted, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) });
        tableRowStack.Children.Add(ratioRow);
        AddRow(layoutForm, 5, "表格行高策略", tableRowStack);

        layoutPanel.Children.Add(layoutForm);
        stack.Children.Add(UiTheme.Card(layoutPanel, new Thickness(16)));

        return stack;
    }

    private UIElement BuildFooter()
    {
        var border = new Border
        {
            Background = UiTheme.Surface,
            BorderBrush = UiTheme.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(22, 12, 22, 12)
        };
        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = UiTheme.Button("取消", (_, _) => Close(), ButtonKind.Secondary, 82);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(UiTheme.Button("保存设置", (_, _) => Save(), ButtonKind.Primary, 102));
        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var hint = new TextBlock
        {
            Text = "保存设置采用瞬时落盘策略，无卡顿延迟；本机 localhost 模型可不填 API Key。",
            Foreground = UiTheme.TextMuted,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        dock.Children.Add(hint);
        border.Child = dock;
        return border;
    }

    private void ApplyNonAiPreset()
    {
        SelectComboTag(_providerType, ProviderTypes.LocalOffline);
        UpdateProviderUi();
        UpdateEndpointBadge();
        SetTestBanner("已切换为「非AI翻译 [灰度]」模式（支持中英互译，不支持长句），点击“验证词库”可即时试译，保存即生效。", StatusKind.Info);
    }

    private void ApplyPreset(string type, string endpoint, string model)
    {
        SelectComboTag(_providerType, type);
        _endpoint.Text = endpoint;
        if (!string.IsNullOrEmpty(model))
        {
            EnsureModelItemAndSelect(model);
        }
        UpdateProviderUi();
        UpdateEndpointBadge();
        TriggerAutoFetchModelsIfReady();
    }

    private void EnsureModelItemAndSelect(string modelName)
    {
        var trimmed = modelName.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            _modelCombo.Text = string.Empty;
            return;
        }

        var exists = _modelCombo.Items.Cast<object>()
            .Any(x => string.Equals(x?.ToString(), trimmed, StringComparison.OrdinalIgnoreCase));
        if (!exists)
        {
            _modelCombo.Items.Insert(0, trimmed);
        }
        _modelCombo.Text = trimmed;
    }

    private void TriggerAutoFetchModelsIfReady()
    {
        var isOpenAi = string.Equals(GetComboTag(_providerType), "openai-compatible", StringComparison.OrdinalIgnoreCase);
        if (!isOpenAi) return;

        var endpoint = _endpoint.Text.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        var key = CurrentApiKeyInput();
        if (string.IsNullOrWhiteSpace(key) && !uri.IsLoopback)
        {
            return;
        }

        var fetchSignature = $"{endpoint}|{AuditLogger.Hash(key)}";
        if (string.Equals(_lastAutoFetchKey, fetchSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastAutoFetchKey = fetchSignature;
        _ = FetchModelsAsync(openDropdownOnSuccess: false, silent: true);
    }

    private async Task FetchModelsAsync(bool openDropdownOnSuccess, bool silent)
    {
        var isOpenAi = string.Equals(GetComboTag(_providerType), "openai-compatible", StringComparison.OrdinalIgnoreCase);
        if (!isOpenAi) return;

        var endpoint = _endpoint.Text.Trim();
        var key = _clearApiKeyRequested ? string.Empty : CurrentApiKeyInput();

        _modelsCts?.Cancel();
        _modelsCts?.Dispose();
        _modelsCts = new CancellationTokenSource();
        var ct = _modelsCts.Token;

        _fetchModelsButton.IsEnabled = false;
        _fetchModelsButton.Content = "获取中...";
        _modelStatusText.Foreground = UiTheme.AccentText;
        _modelStatusText.Text = "正在自动拉取服务端可用模型列表...";

        try
        {
            var result = await OpenAiCompatibleTranslationProvider.FetchModelsAsync(endpoint, key, ct);
            if (ct.IsCancellationRequested) return;

            if (result.Success && result.Models.Count > 0)
            {
                var currentTyped = _modelCombo.Text.Trim();
                _modelCombo.Items.Clear();
                foreach (var modelId in result.Models)
                {
                    _modelCombo.Items.Add(modelId);
                }

                if (!string.IsNullOrWhiteSpace(currentTyped))
                {
                    _modelCombo.Text = currentTyped;
                }
                else
                {
                    _modelCombo.SelectedIndex = 0;
                }

                _modelStatusText.Foreground = UiTheme.Success;
                _modelStatusText.Text = result.Message;
                if (openDropdownOnSuccess)
                {
                    _modelCombo.IsDropDownOpen = true;
                }
            }
            else
            {
                _modelStatusText.Foreground = silent ? UiTheme.TextMuted : UiTheme.Warning;
                _modelStatusText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            // Newer fetch superseded this one.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                _modelStatusText.Foreground = silent ? UiTheme.TextMuted : UiTheme.Warning;
                _modelStatusText.Text = $"获取模型列表异常（{ex.Message}），仍可直接手动输入模型名。";
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _fetchModelsButton.IsEnabled = true;
                _fetchModelsButton.Content = "获取模型";
            }
        }
    }

    private void ToggleKeyVisibility(object? sender, RoutedEventArgs e)
    {
        _keyVisible = !_keyVisible;
        if (_keyVisible)
        {
            _apiKeyVisible.Text = _apiKey.Password;
            _apiKey.Visibility = Visibility.Collapsed;
            _apiKeyVisible.Visibility = Visibility.Visible;
            _toggleKeyButton.Content = "隐藏";
        }
        else
        {
            _apiKey.Password = _apiKeyVisible.Text;
            _apiKeyVisible.Visibility = Visibility.Collapsed;
            _apiKey.Visibility = Visibility.Visible;
            _toggleKeyButton.Content = "显示";
        }
    }

    private void ClearApiKey(object? sender, RoutedEventArgs e)
    {
        _apiKey.Password = string.Empty;
        _apiKeyVisible.Text = string.Empty;
        _clearApiKeyRequested = true;
        _lastAutoFetchKey = string.Empty;
        SetTestBanner("已标记清空 API Key，点击“保存设置”后立即从环境变量移除。", StatusKind.Warning);
    }

    private string CurrentApiKeyInput() => (_keyVisible ? _apiKeyVisible.Text : _apiKey.Password).Trim();

    private async void TestConnectionAsync(object? sender, RoutedEventArgs e)
    {
        if (!TryBuildDraftSettings(out var draft))
        {
            return;
        }

        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = new CancellationTokenSource();
        var ct = _probeCts.Token;

        _testConnectionButton.IsEnabled = false;
        _testConnectionButton.Content = "测试中...";
        SetTestBanner("正在发送测试翻译请求，请稍候...", StatusKind.Info);

        try
        {
            var apiKeyInput = CurrentApiKeyInput();
            var overrideKey = _clearApiKeyRequested
                ? string.Empty
                : (!string.IsNullOrWhiteSpace(apiKeyInput) ? apiKeyInput : null);

            var result = await RestTranslationProvider.TestConnectionAsync(draft!, overrideKey, ct);
            if (ct.IsCancellationRequested || !IsLoaded) return;
            SetTestBanner(result.Message, result.Success ? StatusKind.Success : StatusKind.Error);
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭或新探测已替代当前请求
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && IsLoaded)
            {
                SetTestBanner("测试异常：" + ex.Message, StatusKind.Error);
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested && IsLoaded)
            {
                _testConnectionButton.IsEnabled = true;
                _testConnectionButton.Content = ProviderTypes.IsLocalOffline(GetComboTag(_providerType)) ? "验证词库" : "测试连接";
            }
        }
    }

    private void SetTestBanner(string message, StatusKind kind)
    {
        var (fg, bg) = UiTheme.ResolveStatusColors(kind);
        _testResultBanner.Background = bg;
        _testResultText.Foreground = fg;
        _testResultText.Text = message;
    }

    private void UpdateProviderUi()
    {
        var type = GetComboTag(_providerType);
        var isNonAi = ProviderTypes.IsLocalOffline(type);
        var isOpenAi = !isNonAi && string.Equals(type, ProviderTypes.OpenAiCompatible, StringComparison.OrdinalIgnoreCase);

        _endpoint.IsEnabled = !isNonAi;
        _endpoint.Opacity = isNonAi ? 0.50 : 1.0;
        _apiKey.IsEnabled = !isNonAi;
        _apiKey.Opacity = isNonAi ? 0.50 : 1.0;
        _apiKeyVisible.IsEnabled = !isNonAi;
        _toggleKeyButton.IsEnabled = !isNonAi;

        _modelCombo.IsEnabled = isOpenAi;
        _modelCombo.Opacity = isOpenAi ? 1 : 0.50;
        _fetchModelsButton.IsEnabled = isOpenAi;
        _offlineNoticeCard.Visibility = isNonAi ? Visibility.Visible : Visibility.Collapsed;
        _testConnectionButton.Content = isNonAi ? "验证词库" : "测试连接";
    }

    private void UpdateLanguageBadge()
    {
        _currentLanguageBadgeText.Text = LanguagePairs.FormatFull(_currentSourceLanguage, _currentTargetLanguage);
    }

    private void UpdateEndpointBadge()
    {
        if (ProviderTypes.IsLocalOffline(GetComboTag(_providerType)))
        {
            var (fg, bg) = UiTheme.ResolveStatusColors(StatusKind.Info);
            _endpointSchemeBadge.Background = bg;
            _endpointSchemeText.Foreground = fg;
            _endpointSchemeText.Text = "非AI [灰度]";
            return;
        }

        var raw = _endpoint.Text.Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                var (fg, bg) = UiTheme.ResolveStatusColors(StatusKind.Success);
                _endpointSchemeBadge.Background = bg;
                _endpointSchemeText.Foreground = fg;
                _endpointSchemeText.Text = "HTTPS";
                return;
            }
            if (uri.Scheme == Uri.UriSchemeHttp)
            {
                var (fg, bg) = UiTheme.ResolveStatusColors(StatusKind.Warning);
                _endpointSchemeBadge.Background = bg;
                _endpointSchemeText.Foreground = fg;
                _endpointSchemeText.Text = uri.IsLoopback ? "本机 HTTP" : "内网 HTTP";
                return;
            }
        }

        var (errFg, errBg) = UiTheme.ResolveStatusColors(StatusKind.Error);
        _endpointSchemeBadge.Background = errBg;
        _endpointSchemeText.Foreground = errFg;
        _endpointSchemeText.Text = "地址无效";
    }

    private void Populate(AppSettings settings)
    {
        SelectComboTag(_providerType, ProviderTypes.Normalize(settings.Provider.Type));
        SelectComboTag(_offlinePolicyCombo, OfflineUnmatchedPolicies.Normalize(settings.Translation.OfflineUnmatchedPolicy));
        _endpoint.Text = settings.Provider.Endpoint;
        _apiKey.Password = ApiKeyStore.Read(settings.Provider.ApiKeyEnvironmentVariable) ?? string.Empty;
        EnsureModelItemAndSelect(settings.Provider.Model);

        SelectComboTag(_discipline, EngineeringDisciplines.Normalize(settings.Translation.Discipline));
        SelectComboTag(_drawingStandard, DrawingStandards.Normalize(settings.Translation.DrawingStandard));
        _usUppercaseStyle.IsChecked = settings.Translation.UsUppercaseStyle;
        UpdateDrawingStandardUi();
        SelectComboTag(_outputMode, TranslationOutputModes.Normalize(settings.Translation.OutputMode));
        SelectComboTag(_glossaryMode, GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints));

        _useExactGlossaryFastPath.IsChecked = settings.Translation.UseExactGlossaryFastPath;
        _useTranslationMemory.IsChecked = settings.Translation.UseTranslationMemory;
        _mergeBrokenLinesInNormalMode.IsChecked = settings.Translation.MergeBrokenLinesInNormalMode;
        _skipNonTranslatableCodes.IsChecked = settings.Translation.SkipNonTranslatableCodes;
        _includeMLeaders.IsChecked = settings.Translation.IncludeMLeaders;
        _includeBlockAttributes.IsChecked = settings.Translation.IncludeBlockAttributes;
        _penetrateBlockDefinitions.IsChecked = settings.Translation.PenetrateBlockDefinitions;
        _clonePenetratedBlocksLocally.IsChecked = settings.Translation.ClonePenetratedBlocksLocally;
        _includeDimensions.IsChecked = settings.Translation.IncludeDimensions;
        _protectedKeywords.Text = settings.Translation.ProtectedKeywords ?? string.Empty;

        _timeoutSeconds.Text = settings.Provider.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        _batchSize.Text = Math.Max(1, Math.Min(30, settings.Translation.BatchSize)).ToString(CultureInfo.InvariantCulture);
        _maxConcurrentRequests.Text = Math.Max(1, Math.Min(8, settings.Translation.MaxConcurrentRequests)).ToString(CultureInfo.InvariantCulture);
        var heightSummary = TextStyleAdjustCalculator.FormatSummary(settings.Layout);
        _currentHeightModeText.Text = TextStyleAdjustCalculator.IsAutoFitMode(settings.Layout)
            ? $"{heightSummary} — 下方自适应压缩参数生效中"
            : $"{heightSummary} — 已锁定字高（切回“防重叠自适应”后下方压缩参数生效）";
        _detectPseudoTableCells.IsChecked = settings.Layout.DetectPseudoTableCells;
        _offsetTranslatedLayerVertically.IsChecked = settings.Layout.OffsetTranslatedLayerVertically;
        _dbTextMinWidthFactor.Text = settings.Layout.DbTextMinimumWidthFactorScale.ToString("0.00", CultureInfo.InvariantCulture);
        _dbTextMinScale.Text = settings.Layout.DbTextMinimumScale.ToString("0.00", CultureInfo.InvariantCulture);
        _tableMinScale.Text = settings.Layout.TableMinimumTextScale.ToString("0.00", CultureInfo.InvariantCulture);
        _tableAllowExpansion.IsChecked = settings.Layout.TableAllowExpansion;
        _tableMaxRowRatio.Text = settings.Layout.TableMaxRowExpansionRatio.ToString("0.00", CultureInfo.InvariantCulture);

        _showProgressWindow.IsChecked = settings.Translation.ShowProgressWindow;
        _previewBeforeApply.IsChecked = settings.Translation.PreviewBeforeApply;
        _allowOnlineTranslation.IsChecked = settings.Privacy.AllowOnlineTranslation;
    }

    private bool TryBuildDraftSettings(out AppSettings? result)
    {
        result = null;
        var providerType = ProviderTypes.Normalize(GetComboTag(_providerType));
        var isNonAi = ProviderTypes.IsLocalOffline(providerType);
        var endpoint = _endpoint.Text.Trim();
        var model = _modelCombo.Text.Trim();

        if (!isNonAi)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                ShowValidation("请输入有效的 http:// 或 https:// API 地址。", _endpoint);
                return false;
            }
            if (string.Equals(providerType, ProviderTypes.OpenAiCompatible, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(model))
            {
                ShowValidation("OpenAI Compatible 模式请下拉选择或手动填写模型名称。", _modelCombo);
                return false;
            }
        }
        if (!int.TryParse(_timeoutSeconds.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) || timeout is < 10 or > 600)
        {
            ShowValidation("超时必须是 10 至 600 秒之间的整数。", _timeoutSeconds);
            return false;
        }
        if (!int.TryParse(_batchSize.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var batchSize) || batchSize is < 1 or > 30)
        {
            ShowValidation("每批条数必须是 1 至 30 之间的整数。", _batchSize);
            return false;
        }
        if (!int.TryParse(_maxConcurrentRequests.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxConcurrent) || maxConcurrent is < 1 or > 8)
        {
            ShowValidation("并发请求数必须是 1 至 8 之间的整数。", _maxConcurrentRequests);
            return false;
        }
        if (!TryParseDecimalCompat(_dbTextMinWidthFactor.Text, out var minWidthFactor) || minWidthFactor is < 0.50 or > 1.0)
        {
            ShowValidation("单行宽度压缩下限必须在 0.50 至 1.00 之间。", _dbTextMinWidthFactor);
            return false;
        }
        if (!TryParseDecimalCompat(_dbTextMinScale.Text, out var dbMinScale) || dbMinScale is < 0.48 or > 1.0)
        {
            ShowValidation("单行字号缩放下限必须在 0.48 至 1.00 之间。", _dbTextMinScale);
            return false;
        }
        if (!TryParseDecimalCompat(_tableMinScale.Text, out var tableMinScale) || tableMinScale is < 0.45 or > 1.0)
        {
            ShowValidation("表格字号缩放下限必须在 0.45 至 1.00 之间。", _tableMinScale);
            return false;
        }
        if (!TryParseDecimalCompat(_tableMaxRowRatio.Text, out var tableMaxRowRatio) || tableMaxRowRatio is < 1.0 or > 4.0)
        {
            ShowValidation("表格最大行高倍率必须在 1.00 至 4.00 之间。", _tableMaxRowRatio);
            return false;
        }

        var latestLayout = AppSettings.Load().Layout;
        var glossaryMode = GetComboTag(_glossaryMode);
        var lastAiType = !isNonAi
            ? providerType
            : (!string.IsNullOrWhiteSpace(_settings.Provider.LastAiProviderType) && !ProviderTypes.IsLocalOffline(_settings.Provider.LastAiProviderType)
                ? _settings.Provider.LastAiProviderType
                : ProviderTypes.OpenAiCompatible);
        result = new AppSettings
        {
            Provider = new ProviderSettings
            {
                Type = providerType,
                LastAiProviderType = lastAiType,
                Endpoint = endpoint,
                Model = model,
                ApiKeyEnvironmentVariable = _settings.Provider.ApiKeyEnvironmentVariable,
                SourceLanguage = _currentSourceLanguage,
                TargetLanguage = _currentTargetLanguage,
                TimeoutSeconds = timeout,
                Temperature = _settings.Provider.Temperature
            },
            Translation = new TranslationSettings
            {
                BatchSize = batchSize,
                MaxConcurrentRequests = maxConcurrent,
                MaxRetries = _settings.Translation.MaxRetries,
                RetryBaseDelayMs = _settings.Translation.RetryBaseDelayMs,
                UseGlossaryConstraints = glossaryMode != GlossaryConstraintModes.Off,
                GlossaryMode = glossaryMode,
                UseExactGlossaryFastPath = _useExactGlossaryFastPath.IsChecked == true,
                UseTranslationMemory = _useTranslationMemory.IsChecked == true,
                MergeBrokenLinesInNormalMode = _mergeBrokenLinesInNormalMode.IsChecked == true,
                Discipline = GetComboTag(_discipline),
                DrawingStandard = DrawingStandards.Normalize(GetComboTag(_drawingStandard)),
                UsUppercaseStyle = _usUppercaseStyle.IsChecked == true,
                OutputMode = GetComboTag(_outputMode),
                SkipNonTranslatableCodes = _skipNonTranslatableCodes.IsChecked == true,
                IncludeMLeaders = _includeMLeaders.IsChecked == true,
                IncludeBlockAttributes = _includeBlockAttributes.IsChecked == true,
                PenetrateBlockDefinitions = _penetrateBlockDefinitions.IsChecked == true,
                ClonePenetratedBlocksLocally = _clonePenetratedBlocksLocally.IsChecked == true,
                ProtectedKeywords = (_protectedKeywords.Text ?? string.Empty).Trim(),
                OfflineUnmatchedPolicy = OfflineUnmatchedPolicies.Normalize(GetComboTag(_offlinePolicyCombo)),
                IncludeDimensions = _includeDimensions.IsChecked == true,
                ShowProgressWindow = _showProgressWindow.IsChecked == true,
                PreviewBeforeApply = _previewBeforeApply.IsChecked == true
            },
            Layout = new LayoutSettings
            {
                EnableNormalTextAutoFit = TextStyleAdjustCalculator.IsAutoFitMode(latestLayout),
                DetectPseudoTableCells = _detectPseudoTableCells.IsChecked == true,
                BilingualTranslatedLayerColorIndex = _settings.Layout.BilingualTranslatedLayerColorIndex,
                OffsetTranslatedLayerVertically = _offsetTranslatedLayerVertically.IsChecked == true,
                TranslatedHeightMode = latestLayout.TranslatedHeightMode,
                TranslatedHeightScale = latestLayout.TranslatedHeightScale,
                TranslatedFixedHeight = latestLayout.TranslatedFixedHeight,
                MTextMinimumScale = _settings.Layout.MTextMinimumScale,
                DbTextMinimumScale = dbMinScale,
                DbTextMinimumWidthFactorScale = minWidthFactor,
                EnableCollisionDetection = _settings.Layout.EnableCollisionDetection,
                RequirePreviewForLayoutChanges = _settings.Layout.RequirePreviewForLayoutChanges,
                TableMinimumTextScale = tableMinScale,
                TableAllowExpansion = _tableAllowExpansion.IsChecked == true,
                TableMaxColumnExpansionRatio = _settings.Layout.TableMaxColumnExpansionRatio,
                TableMaxRowExpansionRatio = tableMaxRowRatio
            },
            Privacy = new PrivacySettings
            {
                AllowOnlineTranslation = _allowOnlineTranslation.IsChecked == true,
                StoreTextContentInLog = _settings.Privacy.StoreTextContentInLog
            },
            GlossaryPath = _settings.GlossaryPath
        };
        return true;
    }

    private void Save()
    {
        if (!TryBuildDraftSettings(out var newSettings) || newSettings is null)
        {
            return;
        }

        var apiKeyInput = CurrentApiKeyInput();
        if (_clearApiKeyRequested)
        {
            ApiKeyStore.Clear(newSettings.Provider.ApiKeyEnvironmentVariable);
        }
        else if (!string.IsNullOrWhiteSpace(apiKeyInput))
        {
            ApiKeyStore.Save(newSettings.Provider.ApiKeyEnvironmentVariable, apiKeyInput);
        }

        AppSettings.Save(newSettings);
        RibbonMenu.RefreshLanguageIndicator(newSettings);
        RibbonMenu.RefreshStandardIndicator(newSettings);
        RibbonMenu.RefreshTextStyleIndicators(newSettings);
        TextStyleAdjustWindow.RefreshOpenWindows(newSettings);
        DialogResult = true;
        Close();
    }

    private void UpdateDrawingStandardUi()
    {
        var std = DrawingStandards.Normalize(GetComboTag(_drawingStandard));
        _drawingStandardHint.Text = DrawingStandards.GetDescription(std);
        _usUppercaseStyle.IsEnabled = std == DrawingStandards.Us;
        _usUppercaseStyle.Opacity = std == DrawingStandards.Us ? 1.0 : 0.52;
    }

    private static UIElement SectionHeader(string title, string description)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(UiTheme.Heading(title, 15));
        panel.Children.Add(new TextBlock
        {
            Text = description,
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });
        return panel;
    }

    private static Grid CreateForm(int rows)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        return grid;
    }

    private static void ConfigureTextInput(Control control, double? width = null)
    {
        control.Height = 34;
        if (width.HasValue)
        {
            control.Width = width.Value;
            control.HorizontalAlignment = HorizontalAlignment.Left;
        }
    }

    private static string GetComboTag(ComboBox selector) =>
        (selector.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

    private static void SelectComboTag(ComboBox selector, string tag)
    {
        for (var index = 0; index < selector.Items.Count; index++)
        {
            if (selector.Items[index] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        if (selector.Items.Count > 0) selector.SelectedIndex = 0;
    }

    private static void AddRow(Grid grid, int row, string label, UIElement control, string? tip = null)
    {
        var title = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 12, 8),
            FontWeight = FontWeights.Medium,
            Foreground = UiTheme.TextPrimary
        };
        Grid.SetRow(title, row);
        grid.Children.Add(title);

        var container = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        container.Children.Add(control);
        if (!string.IsNullOrWhiteSpace(tip))
        {
            container.Children.Add(new TextBlock
            {
                Text = tip,
                FontSize = 11.5,
                Foreground = UiTheme.TextMuted,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }

        Grid.SetRow(container, row);
        Grid.SetColumn(container, 1);
        grid.Children.Add(container);
    }

    private void ShowValidation(string message, Control? focusTarget = null)
    {
        MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        focusTarget?.Focus();
    }

    private static bool TryParseDecimalCompat(string? text, out double value)
    {
        var raw = (text ?? string.Empty).Trim().Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, area.Width - 40));
        Height = Math.Min(Height, Math.Max(MinHeight, area.Height - 40));
    }
}
