using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Autodesk.AutoCAD.ApplicationServices;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

/// <summary>
/// 非模态“字高调节”面板（无滑块，三选一严格互斥）：
/// 1. 防重叠自适应（默认）：保持原字高为基准，译文超宽时按「翻译设置 → 排版与性能」下限自动缩宽/调字号；
/// 2. 按缩放比例调节（锁定字高）：倍数 0.1–2.5，默认 1（锁定原字高）；
/// 3. 按文字高度调节（固定字高）：数值 0–999，默认 0（锁定原字高），支持“拾取字高”点选图纸文字。
/// </summary>
public sealed class TextStyleAdjustWindow : Window
{
    private static readonly Dictionary<Document, TextStyleAdjustWindow> OpenWindows = new();
    private static bool _docDestroyHooked;

    private readonly Document _document;
    private readonly RadioButton _autoFitModeRadio = new();
    private readonly RadioButton _scaleModeRadio = new();
    private readonly RadioButton _fixedModeRadio = new();

    private readonly Border _autoFitOptionCard = new();
    private readonly Border _scaleOptionCard = new();
    private readonly Border _fixedOptionCard = new();

    private readonly StackPanel _autoFitDetailArea = new();
    private readonly TextBlock _autoFitLimitsText = new();
    private readonly Button _openAutoFitSettingsButton;

    private readonly TextBox _heightScaleInput = new();
    private readonly StackPanel _scaleInputArea = new();

    private readonly TextBox _fixedHeightInput = new();
    private readonly Button _pickHeightButton;
    private readonly StackPanel _fixedInputArea = new();

    private readonly TextBlock _targetBadgeText = new();
    private readonly TextBlock _feedbackText = new();
    private readonly Border _feedbackPanel = new();
    private readonly Button _applyNowButton;
    private readonly Button _restoreBaselineButton;

    private List<StyleBaselineTarget> _boundTargets = new();
    private bool _suppressEvents;

    private TextStyleAdjustWindow(Document document)
    {
        _document = document;
        Title = $"字高调节 - {AppVersionInfo.ProductName}";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UiTheme.ApplyWindow(this);

        _openAutoFitSettingsButton = UiTheme.Button("修改自适应设置...", (_, _) => OpenAutoFitSettings(), ButtonKind.Secondary, 134);
        _openAutoFitSettingsButton.Height = 30;
        _openAutoFitSettingsButton.Margin = new Thickness(0, 6, 0, 0);
        _openAutoFitSettingsButton.ToolTip = "打开「翻译设置 → 排版与性能 → 图纸防重叠与表格适配」修改压缩下限参数";

        _pickHeightButton = UiTheme.Button("拾取字高", (_, _) => PickHeightFromDrawing(), ButtonKind.Secondary, 88);
        _pickHeightButton.Height = 32;
        _pickHeightButton.Margin = new Thickness(8, 0, 0, 0);
        _pickHeightButton.ToolTip = "在图纸上点选任意文字对象，直接读取其字高并填入";

        _applyNowButton = UiTheme.Button("应用到绑定文字", (_, _) => ApplyToBoundTargetsNow(), ButtonKind.Primary, 132);
        _restoreBaselineButton = UiTheme.Button("还原绑定前字高", (_, _) => RestoreBoundTargets(), ButtonKind.Secondary, 124);

        Content = BuildContent();
        Closing += (_, _) => TryAutoPersistCurrentSelection(showFeedback: false);
        Closed += OnWindowClosed;
        Loaded += (_, _) => FitToWorkArea();

        LoadFromSettings(AppSettings.Load());
        TryAutoBindInitialTargets();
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
                existing.LoadFromSettings(AppSettings.Load());
                existing.Activate();
                return;
            }
            catch
            {
                OpenWindows.Remove(document);
            }
        }

        var window = new TextStyleAdjustWindow(document);
        _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        OpenWindows[document] = window;
        window.Show();
    }

    public static void RefreshOpenWindows(AppSettings settings)
    {
        foreach (var win in OpenWindows.Values.ToList())
        {
            try
            {
                win.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { win.LoadFromSettings(settings); } catch { }
                }));
            }
            catch { }
        }
    }

    public static void CloseAll()
    {
        foreach (var win in OpenWindows.Values.ToList())
        {
            try { win.Close(); } catch { }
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
        catch { }
    }

    private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
    {
        if (e.Document is not null && OpenWindows.TryGetValue(e.Document, out var win))
        {
            OpenWindows.Remove(e.Document);
            try { win.Dispatcher.BeginInvoke(new Action(() => { try { win.Close(); } catch { } })); } catch { }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        OpenWindows.Remove(_document);
    }

    private UIElement BuildContent()
    {
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var root = new StackPanel { Margin = new Thickness(18) };

        root.Children.Add(UiTheme.Heading("字高调节", 18));
        root.Children.Add(UiTheme.Caption("以下三种字高策略为严格三选一互斥模式（默认“防重叠自适应”）；切换模式或修改数值后自动保存生效，也可立即应用到图纸已有文字。"));
        root.Children.Add(new Border { Height = 10 });

        // 选项 1：防重叠自适应（默认）
        _autoFitModeRadio.Content = "防重叠自适应（默认）";
        _autoFitModeRadio.FontWeight = FontWeights.SemiBold;
        _autoFitModeRadio.FontSize = 13.5;
        _autoFitModeRadio.GroupName = "CadTranslateHeightMode";
        _autoFitModeRadio.Checked += (_, _) => OnModeRadioChanged();

        var autoFitDesc = new TextBlock
        {
            Text = "以原字高为基准，当英文译文超出原实测宽度时自动优先压缩宽度因子、必要时按比例微调字高（长 MText 自动设宽换行），避免遮挡相邻图元。",
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(22, 6, 0, 0)
        };

        _autoFitLimitsText.Foreground = UiTheme.AccentText;
        _autoFitLimitsText.FontSize = 12;
        _autoFitLimitsText.FontWeight = FontWeights.SemiBold;
        _autoFitLimitsText.TextWrapping = TextWrapping.Wrap;
        _autoFitLimitsText.Margin = new Thickness(22, 6, 0, 0);

        var autoFitGuideRow = new DockPanel { Margin = new Thickness(22, 6, 0, 0) };
        DockPanel.SetDock(_openAutoFitSettingsButton, Dock.Right);
        _openAutoFitSettingsButton.Margin = new Thickness(10, 0, 0, 0);
        autoFitGuideRow.Children.Add(_openAutoFitSettingsButton);
        autoFitGuideRow.Children.Add(new TextBlock
        {
            Text = "自适应压缩下限可在「翻译设置 → 排版与性能 → 图纸防重叠与表格适配」中调整。",
            Foreground = UiTheme.TextMuted,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });

        _autoFitDetailArea.Children.Add(autoFitDesc);
        _autoFitDetailArea.Children.Add(_autoFitLimitsText);
        _autoFitDetailArea.Children.Add(autoFitGuideRow);

        var autoFitStack = new StackPanel();
        autoFitStack.Children.Add(_autoFitModeRadio);
        autoFitStack.Children.Add(_autoFitDetailArea);
        StyleOptionCard(_autoFitOptionCard, autoFitStack);
        root.Children.Add(_autoFitOptionCard);
        root.Children.Add(new Border { Height = 8 });

        // 选项 2：缩放比例（锁定字高）
        _scaleModeRadio.Content = "按缩放比例调节（锁定字高，不自动缩小）";
        _scaleModeRadio.FontWeight = FontWeights.SemiBold;
        _scaleModeRadio.FontSize = 13.5;
        _scaleModeRadio.GroupName = "CadTranslateHeightMode";
        _scaleModeRadio.Checked += (_, _) => OnModeRadioChanged();

        ConfigureNumericBox(_heightScaleInput, 100);
        _heightScaleInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) SaveSettingsOnly(); };
        _heightScaleInput.LostFocus += (_, _) => TryAutoPersistCurrentSelection(showFeedback: false);

        var scaleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 8, 0, 0) };
        scaleRow.Children.Add(new TextBlock
        {
            Text = "缩放倍数：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 6, 0)
        });
        scaleRow.Children.Add(_heightScaleInput);
        scaleRow.Children.Add(new TextBlock
        {
            Text = "倍（范围 0.1–2.5，默认 1 为锁定原字高）",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextMuted,
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0)
        });

        var scaleChips = new WrapPanel { Margin = new Thickness(22, 6, 0, 0) };
        foreach (var preset in new[] { 0.6, 0.75, 0.85, 1.0, 1.2, 1.5 })
        {
            var local = preset;
            scaleChips.Children.Add(UiTheme.ChipButton(
                local == 1.0 ? "1（原字高）" : $"×{local.ToString("0.##", CultureInfo.InvariantCulture)}",
                (_, _) =>
                {
                    _suppressEvents = true;
                    _scaleModeRadio.IsChecked = true;
                    _heightScaleInput.Text = local.ToString("0.##", CultureInfo.InvariantCulture);
                    _suppressEvents = false;
                    UpdateExclusiveVisualState();
                    SaveSettingsOnly();
                }));
        }

        _scaleInputArea.Children.Add(scaleRow);
        _scaleInputArea.Children.Add(scaleChips);

        var scaleStack = new StackPanel();
        scaleStack.Children.Add(_scaleModeRadio);
        scaleStack.Children.Add(_scaleInputArea);
        StyleOptionCard(_scaleOptionCard, scaleStack);
        root.Children.Add(_scaleOptionCard);
        root.Children.Add(new Border { Height = 8 });

        // 选项 3：文字高度（固定字高 + 拾取按钮）
        _fixedModeRadio.Content = "按文字高度调节（固定字高，不自动缩小）";
        _fixedModeRadio.FontWeight = FontWeights.SemiBold;
        _fixedModeRadio.FontSize = 13.5;
        _fixedModeRadio.GroupName = "CadTranslateHeightMode";
        _fixedModeRadio.Checked += (_, _) => OnModeRadioChanged();

        ConfigureNumericBox(_fixedHeightInput, 100);
        _fixedHeightInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) SaveSettingsOnly(); };
        _fixedHeightInput.LostFocus += (_, _) => TryAutoPersistCurrentSelection(showFeedback: false);

        var fixedRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 8, 0, 0) };
        fixedRow.Children.Add(new TextBlock
        {
            Text = "文字高度：",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextSecondary,
            Margin = new Thickness(0, 0, 6, 0)
        });
        fixedRow.Children.Add(_fixedHeightInput);
        fixedRow.Children.Add(_pickHeightButton);
        fixedRow.Children.Add(new TextBlock
        {
            Text = "（0–999，0 为锁定原字高）",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = UiTheme.TextMuted,
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0)
        });

        var fixedChips = new WrapPanel { Margin = new Thickness(22, 6, 0, 0) };
        foreach (var preset in new[] { 0.0, 2.5, 3.5, 5.0, 250.0, 300.0, 350.0, 400.0 })
        {
            var local = preset;
            fixedChips.Children.Add(UiTheme.ChipButton(
                local == 0.0 ? "0（原字高）" : local.ToString("0.#", CultureInfo.InvariantCulture),
                (_, _) =>
                {
                    _suppressEvents = true;
                    _fixedModeRadio.IsChecked = true;
                    _fixedHeightInput.Text = local.ToString("0.###", CultureInfo.InvariantCulture);
                    _suppressEvents = false;
                    UpdateExclusiveVisualState();
                    SaveSettingsOnly();
                }));
        }

        _fixedInputArea.Children.Add(fixedRow);
        _fixedInputArea.Children.Add(fixedChips);

        var fixedStack = new StackPanel();
        fixedStack.Children.Add(_fixedModeRadio);
        fixedStack.Children.Add(_fixedInputArea);
        StyleOptionCard(_fixedOptionCard, fixedStack);
        root.Children.Add(_fixedOptionCard);
        root.Children.Add(new Border { Height = 8 });

        // 卡片 4：应用到当前图纸已有文字（选区 / 最近一次翻译 / 全部已译）
        var liveCard = new StackPanel();
        var liveHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var targetBadge = new Border
        {
            Background = UiTheme.AccentSoft,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 3),
            Child = _targetBadgeText
        };
        _targetBadgeText.Foreground = UiTheme.AccentText;
        _targetBadgeText.FontWeight = FontWeights.SemiBold;
        _targetBadgeText.FontSize = 11.5;
        DockPanel.SetDock(targetBadge, Dock.Right);
        liveHeader.Children.Add(targetBadge);
        liveHeader.Children.Add(new TextBlock
        {
            Text = "立即应用到图纸文字（缩放比例 / 文字高度模式可用）",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        liveCard.Children.Add(liveHeader);

        var sourceBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var pickBtn = UiTheme.Button("框选图纸文字", (_, _) => BindFromInteractiveSelection(), ButtonKind.Secondary, 110);
        pickBtn.Margin = new Thickness(0, 0, 8, 4);
        var latestBtn = UiTheme.Button("加载最近一次翻译", (_, _) => BindFromHistory(latestBatchOnly: true), ButtonKind.Secondary, 130);
        latestBtn.Margin = new Thickness(0, 0, 8, 4);
        var allHistBtn = UiTheme.Button("加载本图全部已译", (_, _) => BindFromHistory(latestBatchOnly: false), ButtonKind.Secondary, 130);
        allHistBtn.Margin = new Thickness(0, 0, 0, 4);
        sourceBtns.Children.Add(pickBtn);
        sourceBtns.Children.Add(latestBtn);
        sourceBtns.Children.Add(allHistBtn);
        liveCard.Children.Add(sourceBtns);

        var liveActions = new StackPanel { Orientation = Orientation.Horizontal };
        _applyNowButton.Margin = new Thickness(0, 0, 8, 0);
        _restoreBaselineButton.Margin = new Thickness(0);
        liveActions.Children.Add(_applyNowButton);
        liveActions.Children.Add(_restoreBaselineButton);
        liveCard.Children.Add(liveActions);

        root.Children.Add(UiTheme.Card(liveCard, new Thickness(12)));
        root.Children.Add(new Border { Height = 8 });

        // 状态反馈条
        _feedbackText.FontSize = 12;
        _feedbackText.Foreground = UiTheme.TextSecondary;
        _feedbackText.TextWrapping = TextWrapping.Wrap;
        _feedbackPanel.Background = UiTheme.SurfaceMuted;
        _feedbackPanel.BorderBrush = UiTheme.Border;
        _feedbackPanel.BorderThickness = new Thickness(1);
        _feedbackPanel.CornerRadius = new CornerRadius(6);
        _feedbackPanel.Padding = new Thickness(10, 7, 10, 7);
        _feedbackPanel.Child = _feedbackText;
        root.Children.Add(_feedbackPanel);

        // 底部栏
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var saveDefaultBtn = UiTheme.Button("保存默认设置", (_, _) => SaveSettingsOnly(), ButtonKind.Primary, 114);
        saveDefaultBtn.Margin = new Thickness(0, 0, 8, 0);
        var closeBtn = UiTheme.Button("关闭", (_, _) => Close(), ButtonKind.Secondary, 78);
        closeBtn.Margin = new Thickness(0);
        closeBtn.IsCancel = true;
        rightBtns.Children.Add(saveDefaultBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footer.Children.Add(rightBtns);

        var resetBtn = UiTheme.Button("恢复默认", (_, _) => ResetDefaults(), ButtonKind.Ghost, 84);
        resetBtn.Margin = new Thickness(0);
        footer.Children.Add(resetBtn);
        root.Children.Add(footer);

        scroll.Content = root;
        return scroll;
    }

    private static void StyleOptionCard(Border border, UIElement content)
    {
        border.Background = UiTheme.Surface;
        border.BorderBrush = UiTheme.Border;
        border.BorderThickness = new Thickness(1.2);
        border.CornerRadius = new CornerRadius(8);
        border.Padding = new Thickness(12);
        border.Child = content;
    }

    private static void ConfigureNumericBox(TextBox box, double width)
    {
        box.Width = width;
        box.Height = 32;
        box.HorizontalContentAlignment = HorizontalAlignment.Right;
    }

    private void LoadFromSettings(AppSettings settings)
    {
        _suppressEvents = true;
        try
        {
            var layout = settings.Layout;
            var mode = TextHeightModes.Normalize(layout.TranslatedHeightMode);
            _autoFitModeRadio.IsChecked = mode == TextHeightModes.AutoFit;
            _scaleModeRadio.IsChecked = mode == TextHeightModes.Scale;
            _fixedModeRadio.IsChecked = mode == TextHeightModes.Fixed;

            var scale = TextStyleAdjustCalculator.ClampHeightScale(layout.TranslatedHeightScale);
            _heightScaleInput.Text = scale.ToString("0.###", CultureInfo.InvariantCulture);

            var fixedH = TextStyleAdjustCalculator.ClampFixedHeight(layout.TranslatedFixedHeight);
            _fixedHeightInput.Text = fixedH.ToString("0.###", CultureInfo.InvariantCulture);

            _autoFitLimitsText.Text = TextStyleAdjustCalculator.FormatAutoFitLimits(layout);
            UpdateExclusiveVisualState();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void OnModeRadioChanged()
    {
        if (_suppressEvents) return;
        UpdateExclusiveVisualState();
        TryAutoPersistCurrentSelection(showFeedback: true);
    }

    private void TryAutoPersistCurrentSelection(bool showFeedback)
    {
        if (_suppressEvents) return;
        if (!TryBuildValidatedLayout(out var draft, out _, focusInvalidInput: false) || draft is null)
        {
            return;
        }

        if (PersistSettings(draft) && showFeedback)
        {
            SetFeedback($"已切换并生效：{TextStyleAdjustCalculator.FormatSummary(draft)}（后续翻译自动生效）。", StatusKind.Success);
        }
    }

    private void UpdateExclusiveVisualState()
    {
        var isAutoFit = _autoFitModeRadio.IsChecked == true;
        var isScale = _scaleModeRadio.IsChecked == true;
        var isFixed = _fixedModeRadio.IsChecked == true;

        // 严格三选一互斥：仅当前选中的选项卡片保持高亮与可编辑，其余两项置灰禁用
        _autoFitDetailArea.IsEnabled = isAutoFit;
        _autoFitDetailArea.Opacity = isAutoFit ? 1.0 : 0.48;
        _autoFitOptionCard.BorderBrush = isAutoFit ? UiTheme.Accent : UiTheme.Border;

        _scaleInputArea.IsEnabled = isScale;
        _scaleInputArea.Opacity = isScale ? 1.0 : 0.45;
        _scaleOptionCard.BorderBrush = isScale ? UiTheme.Accent : UiTheme.Border;

        _fixedInputArea.IsEnabled = isFixed;
        _fixedInputArea.Opacity = isFixed ? 1.0 : 0.45;
        _fixedOptionCard.BorderBrush = isFixed ? UiTheme.Accent : UiTheme.Border;
    }

    private void OpenAutoFitSettings()
    {
        // 打开“翻译设置”前确保当前选中的防重叠自适应模式已落盘，避免设置窗口读到旧配置
        TryAutoPersistCurrentSelection(showFeedback: false);
        if (TranslationSettingsWindow.ShowDialogWindow(this, initialTabIndex: 2))
        {
            var latest = AppSettings.Load();
            _autoFitLimitsText.Text = TextStyleAdjustCalculator.FormatAutoFitLimits(latest.Layout);
            SetFeedback("已更新自适应压缩下限设置（在“防重叠自适应”模式下生效）。", StatusKind.Success);
        }
    }

    private bool TryBuildValidatedLayout(out LayoutSettings? layout, out string error, bool focusInvalidInput = true)
    {
        layout = null;
        error = string.Empty;
        var current = AppSettings.Load().Layout;

        if (_autoFitModeRadio.IsChecked == true)
        {
            layout = new LayoutSettings
            {
                EnableNormalTextAutoFit = true,
                TranslatedHeightMode = TextHeightModes.AutoFit,
                TranslatedHeightScale = TextStyleAdjustCalculator.ClampHeightScale(current.TranslatedHeightScale),
                TranslatedFixedHeight = TextStyleAdjustCalculator.ClampFixedHeight(current.TranslatedFixedHeight)
            };
            return true;
        }

        if (_fixedModeRadio.IsChecked == true)
        {
            if (!TextStyleAdjustCalculator.TryParseFixedHeight(_fixedHeightInput.Text, out var fixedHeight))
            {
                error = "文字高度必须是 0 至 999 之间的数字（0 表示锁定原字高）。";
                if (focusInvalidInput)
                {
                    _fixedHeightInput.Focus();
                    _fixedHeightInput.SelectAll();
                }
                return false;
            }

            _fixedHeightInput.Text = fixedHeight.ToString("0.###", CultureInfo.InvariantCulture);
            layout = new LayoutSettings
            {
                TranslatedHeightMode = TextHeightModes.Fixed,
                TranslatedHeightScale = TextStyleAdjustCalculator.ClampHeightScale(current.TranslatedHeightScale),
                TranslatedFixedHeight = fixedHeight
            };
            return true;
        }

        if (!TextStyleAdjustCalculator.TryParseHeightScale(_heightScaleInput.Text, out var scale))
        {
            error = "缩放比例必须是 0.1 至 2.5 之间的倍数（默认 1 为锁定原字高）。";
            if (focusInvalidInput)
            {
                _heightScaleInput.Focus();
                _heightScaleInput.SelectAll();
            }
            return false;
        }

        _heightScaleInput.Text = scale.ToString("0.###", CultureInfo.InvariantCulture);
        layout = new LayoutSettings
        {
            TranslatedHeightMode = TextHeightModes.Scale,
            TranslatedHeightScale = scale,
            TranslatedFixedHeight = TextStyleAdjustCalculator.ClampFixedHeight(current.TranslatedFixedHeight)
        };
        return true;
    }

    private bool PersistSettings(LayoutSettings draft)
    {
        try
        {
            var updated = AppSettings.WithTextStyleAdjust(
                AppSettings.Load(),
                draft.TranslatedHeightMode,
                draft.TranslatedHeightScale,
                draft.TranslatedFixedHeight);
            AppSettings.Save(updated);
            RibbonMenu.RefreshTextStyleIndicators(updated);
            return true;
        }
        catch (Exception ex)
        {
            SetFeedback($"保存设置失败：{ex.Message}", StatusKind.Error);
            return false;
        }
    }

    private void SaveSettingsOnly()
    {
        if (!TryBuildValidatedLayout(out var draft, out var error) || draft is null)
        {
            SetFeedback(error, StatusKind.Error);
            return;
        }

        if (PersistSettings(draft))
        {
            SetFeedback($"已保存默认设置：{TextStyleAdjustCalculator.FormatSummary(draft)}（后续翻译自动生效）。", StatusKind.Success);
        }
    }

    private void ResetDefaults()
    {
        _suppressEvents = true;
        _autoFitModeRadio.IsChecked = true;
        _heightScaleInput.Text = "1";
        _fixedHeightInput.Text = "0";
        UpdateExclusiveVisualState();
        _suppressEvents = false;

        var defaultDraft = new LayoutSettings
        {
            EnableNormalTextAutoFit = true,
            TranslatedHeightMode = TextHeightModes.AutoFit,
            TranslatedHeightScale = 1.0,
            TranslatedFixedHeight = 0.0
        };
        if (PersistSettings(defaultDraft))
        {
            _autoFitLimitsText.Text = TextStyleAdjustCalculator.FormatAutoFitLimits(AppSettings.Load().Layout);
            SetFeedback("已恢复默认设置：防重叠自适应（可在「翻译设置 → 排版与性能」修改压缩下限）。", StatusKind.Success);
        }
    }

    private void PickHeightFromDrawing()
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            SetFeedback("目标图纸已关闭。", StatusKind.Error);
            return;
        }

        Hide();
        bool ok;
        double pickedHeight;
        string msg;
        try
        {
            ok = TextStyleAdjustApplier.PickTextHeightFromDrawing(_document, out pickedHeight, out msg);
        }
        finally
        {
            Show();
            Activate();
        }

        if (!ok)
        {
            SetFeedback(msg, StatusKind.Warning);
            return;
        }

        _suppressEvents = true;
        _fixedModeRadio.IsChecked = true;
        _fixedHeightInput.Text = pickedHeight.ToString("0.###", CultureInfo.InvariantCulture);
        UpdateExclusiveVisualState();
        _suppressEvents = false;

        if (TryBuildValidatedLayout(out var draft, out _) && draft is not null)
        {
            PersistSettings(draft);
        }
        SetFeedback(msg + " 已保存为锁定文字高度（写回时不再自动缩小）。", StatusKind.Success);
    }

    private void TryAutoBindInitialTargets()
    {
        var implied = TextStyleAdjustApplier.CaptureFromImpliedSelection(_document);
        if (implied.Count > 0)
        {
            _boundTargets = implied;
            UpdateBoundStateUi($"已自动绑定当前选中的 {implied.Count} 个文字对象。", StatusKind.Info);
            return;
        }

        var latest = TextStyleAdjustApplier.CaptureFromHistory(_document, latestBatchOnly: true, out var msg);
        if (latest.Count > 0)
        {
            _boundTargets = latest;
            UpdateBoundStateUi(msg + " 切换为缩放比例/文字高度后可点击“应用到绑定文字”。", StatusKind.Info);
            return;
        }

        _boundTargets = new List<StyleBaselineTarget>();
        UpdateBoundStateUi("请选择字高策略并点击“保存默认设置”；如需立即调整已有文字，请切换缩放比例或文字高度并框选图纸文字。", StatusKind.Neutral);
    }

    private void UpdateBoundStateUi(string feedback, StatusKind kind)
    {
        _targetBadgeText.Text = _boundTargets.Count > 0 ? $"已绑定 {_boundTargets.Count} 个对象" : "未绑定图纸对象";
        _applyNowButton.IsEnabled = _boundTargets.Count > 0;
        _restoreBaselineButton.IsEnabled = _boundTargets.Count > 0;
        SetFeedback(feedback, kind);
    }

    private void BindFromInteractiveSelection()
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            SetFeedback("目标图纸已关闭。", StatusKind.Error);
            return;
        }

        Hide();
        List<StyleBaselineTarget> picked;
        string msg;
        try
        {
            picked = TextStyleAdjustApplier.PickFromDrawing(_document, out msg);
        }
        finally
        {
            Show();
            Activate();
        }

        if (picked.Count > 0)
        {
            _boundTargets = picked;
            UpdateBoundStateUi(msg + " 选择缩放比例或文字高度后点击“应用到绑定文字”即可生效。", StatusKind.Success);
        }
        else
        {
            SetFeedback(msg, StatusKind.Warning);
        }
    }

    private void BindFromHistory(bool latestBatchOnly)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            SetFeedback("目标图纸已关闭。", StatusKind.Error);
            return;
        }

        var loaded = TextStyleAdjustApplier.CaptureFromHistory(_document, latestBatchOnly, out var msg);
        if (loaded.Count > 0)
        {
            _boundTargets = loaded;
            UpdateBoundStateUi(msg + " 选择缩放比例或文字高度后点击“应用到绑定文字”即可生效。", StatusKind.Success);
        }
        else
        {
            SetFeedback(msg, StatusKind.Warning);
        }
    }

    private void ApplyToBoundTargetsNow()
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            SetFeedback("目标图纸已关闭。", StatusKind.Error);
            return;
        }

        if (!TryBuildValidatedLayout(out var draft, out var error) || draft is null)
        {
            SetFeedback(error, StatusKind.Error);
            return;
        }

        PersistSettings(draft);

        if (TextStyleAdjustCalculator.IsAutoFitMode(draft))
        {
            SetFeedback("已保存“防重叠自适应”为默认设置（翻译写回时自动计算生效）；如需直接批量修改已有文字字高，请切换为“缩放比例”或“文字高度”。", StatusKind.Info);
            return;
        }

        var outcome = TextStyleAdjustApplier.ApplyStyle(_document, _boundTargets, draft);
        SetFeedback(outcome.Message, outcome.Success ? StatusKind.Success : StatusKind.Warning);
    }

    private void RestoreBoundTargets()
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            SetFeedback("目标图纸已关闭。", StatusKind.Error);
            return;
        }

        var outcome = TextStyleAdjustApplier.RestoreBaseline(_document, _boundTargets);
        SetFeedback(outcome.Message, outcome.Success ? StatusKind.Info : StatusKind.Warning);
    }

    private void SetFeedback(string message, StatusKind kind)
    {
        _feedbackText.Text = message;
        var (fg, bg) = UiTheme.ResolveStatusColors(kind);
        _feedbackText.Foreground = fg;
        _feedbackPanel.Background = bg;
    }

    private void FitToWorkArea()
    {
        var maxH = SystemParameters.WorkArea.Height - 40;
        if (ActualHeight > maxH)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Max(480, maxH);
        }
    }
}
