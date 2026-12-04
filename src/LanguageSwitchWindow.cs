using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace CadTranslate;

/// <summary>
/// 独立快捷语言与图纸标准切换窗口（由功能区“翻译语言 / 图纸标准”按钮、CADTRANSLATELANG / CADTRANSLATESTD 命令或设置页触发）：
/// 单击语言方向、图纸标准（国标 GB / 美标 US / 欧标 EU）或输出模式均即刻保存并同步更新 AutoCAD 功能区徽章。
/// </summary>
public sealed class LanguageSwitchWindow : Window
{
    private AppSettings _settings;
    private readonly TextBlock _currentBadgeText = new();
    private readonly TextBlock _standardDescText = new();
    private readonly CheckBox _usUppercaseCheck = new();
    private readonly List<(string Source, string Target, Button Button)> _pairButtons = new();
    private readonly List<(string Standard, Button Button)> _standardButtons = new();
    private readonly List<(string Mode, Button Button)> _outputButtons = new();
    private bool _suppressEvents;

    public bool Changed { get; private set; }

    private LanguageSwitchWindow(AppSettings settings)
    {
        _settings = settings;
        Title = $"语言方向与图纸标准 - {AppVersionInfo.ProductName}";
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UiTheme.ApplyWindow(this);

        Content = BuildContent();
        RefreshHighlights();
    }

    public static bool ShowDialogWindow(Window? owner = null)
    {
        var window = new LanguageSwitchWindow(AppSettings.Load());
        if (owner is not null)
        {
            window.Owner = owner;
        }
        else
        {
            _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        }
        window.ShowDialog();
        return window.Changed;
    }

    private UIElement BuildContent()
    {
        var root = new StackPanel { Margin = new Thickness(20) };

        // 顶部状态栏
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var badge = new Border
        {
            Background = UiTheme.AccentSoft,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        _currentBadgeText.FontSize = 12;
        _currentBadgeText.FontWeight = FontWeights.SemiBold;
        _currentBadgeText.Foreground = UiTheme.AccentText;
        badge.Child = _currentBadgeText;
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);

        var titleStack = new StackPanel();
        titleStack.Children.Add(UiTheme.Heading("翻译语言与图纸标准", 18));
        titleStack.Children.Add(UiTheme.Caption("单击切换翻译方向、国标/美标/欧标图纸规范与输出模式，即刻生效并联动专业词库。"));
        header.Children.Add(titleStack);
        root.Children.Add(header);

        // 1. 2x3 语言方向卡片网格
        var pairGrid = new Grid();
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rowCount = (LanguagePairs.Presets.Length + 1) / 2;
        for (var r = 0; r < rowCount; r++)
        {
            pairGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (r < rowCount - 1)
            {
                pairGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            }
        }

        for (var i = 0; i < LanguagePairs.Presets.Length; i++)
        {
            var preset = LanguagePairs.Presets[i];
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new TextBlock
            {
                Text = preset.ShortLabel,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = preset.FullLabel,
                FontSize = 11.5,
                Foreground = UiTheme.TextSecondary,
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Content = stack,
                Height = 54,
                Padding = new Thickness(10, 5, 10, 5),
                BorderThickness = new Thickness(1.2)
            };
            var src = preset.Source;
            var dst = preset.Target;
            btn.Click += (_, _) => ApplyLanguage(src, dst);

            Grid.SetRow(btn, (i / 2) * 2);
            Grid.SetColumn(btn, (i % 2) * 2);
            pairGrid.Children.Add(btn);
            _pairButtons.Add((src, dst, btn));
        }

        root.Children.Add(UiTheme.Card(pairGrid, new Thickness(14)));
        root.Children.Add(new Border { Height = 10 });

        // 2. 图纸标准切换卡片（国标 GB / 美标 US / 欧标 EU）
        var stdStack = new StackPanel();
        stdStack.Children.Add(new TextBlock
        {
            Text = "图纸标准规范（即时保存）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiTheme.TextPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var stdRow = new Grid();
        for (var i = 0; i < DrawingStandards.All.Length; i++)
        {
            stdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (i < DrawingStandards.All.Length - 1)
            {
                stdRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            }

            var item = DrawingStandards.All[i];
            var subLabel = item.Code switch
            {
                DrawingStandards.Us => "AIA / NCS",
                DrawingStandards.Eu => "Eurocode / BS",
                _ => "GB/T 50001"
            };
            var btnContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            btnContent.Children.Add(new TextBlock
            {
                Text = item.ShortName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            btnContent.Children.Add(new TextBlock
            {
                Text = subLabel,
                FontSize = 11,
                Foreground = UiTheme.TextSecondary,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Content = btnContent,
                Height = 46,
                BorderThickness = new Thickness(1.2),
                ToolTip = item.Description
            };
            var code = item.Code;
            btn.Click += (_, _) => ApplyDrawingStandard(code);
            Grid.SetColumn(btn, i * 2);
            stdRow.Children.Add(btn);
            _standardButtons.Add((code, btn));
        }
        stdStack.Children.Add(stdRow);

        _standardDescText.FontSize = 11.5;
        _standardDescText.Foreground = UiTheme.TextMuted;
        _standardDescText.TextWrapping = TextWrapping.Wrap;
        _standardDescText.Margin = new Thickness(0, 8, 0, 0);
        stdStack.Children.Add(_standardDescText);

        _usUppercaseCheck.Content = "美标英文采用 AIA/NCS 传统全大写（ALL CAPS，自动保护 mm/kPa/MPa 等单位）";
        _usUppercaseCheck.FontSize = 12;
        _usUppercaseCheck.Margin = new Thickness(0, 8, 0, 0);
        _usUppercaseCheck.Checked += (_, _) => ApplyUsUppercase(true);
        _usUppercaseCheck.Unchecked += (_, _) => ApplyUsUppercase(false);
        stdStack.Children.Add(_usUppercaseCheck);

        root.Children.Add(UiTheme.Card(stdStack, new Thickness(14)));
        root.Children.Add(new Border { Height = 10 });

        // 3. 快捷输出模式切换卡片
        var outputStack = new StackPanel();
        outputStack.Children.Add(new TextBlock
        {
            Text = "快捷输出模式（即时保存）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = UiTheme.TextPrimary,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var outputRow = new Grid();
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outputRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outputRow.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        outputRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var modes = new[]
        {
            (TranslationOutputModes.Replace, "直接替换原文"),
            (TranslationOutputModes.BilingualSeparateLayer, "双语分图层（推荐出图）"),
            (TranslationOutputModes.BilingualNewLine, "双语换行对照"),
            (TranslationOutputModes.BilingualInline, "双语同行 (/)")
        };
        for (var i = 0; i < modes.Length; i++)
        {
            var modeCode = modes[i].Item1;
            var btn = new Button
            {
                Content = modes[i].Item2,
                Height = 34,
                FontSize = 12.5,
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) => ApplyOutputMode(modeCode);
            Grid.SetRow(btn, (i / 2) * 2);
            Grid.SetColumn(btn, (i % 2) * 2);
            outputRow.Children.Add(btn);
            _outputButtons.Add((modeCode, btn));
        }
        outputStack.Children.Add(outputRow);
        root.Children.Add(UiTheme.Card(outputStack, new Thickness(14)));

        // 底部互换与关闭按钮
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = UiTheme.Button("完成", (_, _) => { DialogResult = Changed; Close(); }, ButtonKind.Primary, 78);
        closeBtn.IsCancel = true;
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);

        var swapBtn = UiTheme.Button("⇄ 一键反转当前方向", (_, _) =>
        {
            ApplyLanguage(_settings.Provider.TargetLanguage, _settings.Provider.SourceLanguage);
        }, ButtonKind.Secondary, 148);
        swapBtn.Margin = new Thickness(0);
        footer.Children.Add(swapBtn);

        root.Children.Add(footer);
        return root;
    }

    private void ApplyLanguage(string source, string target)
    {
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;

        _settings = AppSettings.WithLanguagePair(_settings, source, target);
        AppSettings.Save(_settings);
        RibbonMenu.RefreshLanguageIndicator(_settings);
        Changed = true;
        RefreshHighlights();

        try
        {
            Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument?.Editor
                .WriteMessage($"\n{AppVersionInfo.ProductName}：翻译方向已切换为 {LanguagePairs.FormatFull(source, target)}。\n");
        }
        catch { }
    }

    private void ApplyDrawingStandard(string standard)
    {
        _settings = AppSettings.WithDrawingStandard(_settings, standard);
        AppSettings.Save(_settings);
        RibbonMenu.RefreshStandardIndicator(_settings);
        Changed = true;
        RefreshHighlights();

        try
        {
            Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument?.Editor
                .WriteMessage($"\n{AppVersionInfo.ProductName}：图纸标准已切换为 {DrawingStandards.GetDisplayName(standard)}。\n");
        }
        catch { }
    }

    private void ApplyUsUppercase(bool enabled)
    {
        if (_suppressEvents) return;
        _settings = AppSettings.WithDrawingStandard(_settings, _settings.Translation.DrawingStandard, enabled);
        AppSettings.Save(_settings);
        RibbonMenu.RefreshStandardIndicator(_settings);
        Changed = true;
    }

    private void ApplyOutputMode(string mode)
    {
        _settings = AppSettings.WithLanguagePair(_settings, _settings.Provider.SourceLanguage, _settings.Provider.TargetLanguage, mode);
        AppSettings.Save(_settings);
        RibbonMenu.RefreshLanguageIndicator(_settings);
        Changed = true;
        RefreshHighlights();
    }

    private void RefreshHighlights()
    {
        _suppressEvents = true;
        try
        {
            var currentStd = DrawingStandards.Normalize(_settings.Translation.DrawingStandard);
            _currentBadgeText.Text = $"{LanguagePairs.FormatShort(_settings.Provider.SourceLanguage, _settings.Provider.TargetLanguage)} · {DrawingStandards.GetShortName(currentStd)}";
            _standardDescText.Text = DrawingStandards.GetDescription(currentStd);
            _usUppercaseCheck.IsChecked = _settings.Translation.UsUppercaseStyle;
            _usUppercaseCheck.IsEnabled = currentStd == DrawingStandards.Us;
            _usUppercaseCheck.Opacity = currentStd == DrawingStandards.Us ? 1.0 : 0.52;

            foreach (var (src, dst, btn) in _pairButtons)
            {
                var active = string.Equals(src, _settings.Provider.SourceLanguage, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(dst, _settings.Provider.TargetLanguage, StringComparison.OrdinalIgnoreCase);
                btn.Background = active ? UiTheme.AccentSoft : UiTheme.Surface;
                btn.BorderBrush = active ? UiTheme.Accent : UiTheme.BorderStrong;
                btn.Foreground = active ? UiTheme.AccentText : UiTheme.TextPrimary;
            }

            foreach (var (code, btn) in _standardButtons)
            {
                var active = string.Equals(code, currentStd, StringComparison.OrdinalIgnoreCase);
                btn.Background = active ? UiTheme.AccentSoft : UiTheme.Surface;
                btn.BorderBrush = active ? UiTheme.Accent : UiTheme.BorderStrong;
                btn.Foreground = active ? UiTheme.AccentText : UiTheme.TextPrimary;
            }

            var currentMode = TranslationOutputModes.Normalize(_settings.Translation.OutputMode);
            foreach (var (mode, btn) in _outputButtons)
            {
                var active = string.Equals(mode, currentMode, StringComparison.OrdinalIgnoreCase);
                btn.Background = active ? UiTheme.AccentSoft : UiTheme.Surface;
                btn.BorderBrush = active ? UiTheme.Accent : UiTheme.BorderStrong;
                btn.Foreground = active ? UiTheme.AccentText : UiTheme.TextSecondary;
                btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }
}
