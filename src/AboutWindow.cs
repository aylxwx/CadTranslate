using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace CadTranslate;

public sealed class AboutWindow : Window
{
    private AboutWindow()
    {
        Title = $"关于 - {AppVersionInfo.ProductName}";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UiTheme.ApplyWindow(this);

        Content = BuildContent();
    }

    public static void ShowDialogWindow()
    {
        try
        {
            var window = new AboutWindow();
            _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
            window.ShowDialog();
        }
        catch
        {
            // Fallback silently if window cannot open.
        }
    }

    private UIElement BuildContent()
    {
        var settings = AppSettings.Load();
        var glossaryDoc = new GlossaryService().LoadDocument(settings.ResolveGlossaryPath());

        var root = new StackPanel { Margin = new Thickness(20) };

        // 顶部品牌卡片
        var brandInner = new DockPanel();
        var icon = new Image
        {
            Source = RibbonIconFactory.Create("translate"),
            Width = 44,
            Height = 44,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(icon, Dock.Left);
        brandInner.Children.Add(icon);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(UiTheme.Heading(AppVersionInfo.ProductName, 19));
        var versionBadge = UiTheme.Badge($"V{AppVersionInfo.Version}", StatusKind.Info);
        versionBadge.Margin = new Thickness(10, 0, 0, 0);
        titleRow.Children.Add(versionBadge);
        titleStack.Children.Add(titleRow);
        titleStack.Children.Add(new TextBlock
        {
            Text = $"面向建筑工程设计图纸的 AutoCAD 智能翻译插件（{AppVersionInfo.SupportedAutoCadRange}）",
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        brandInner.Children.Add(titleStack);
        root.Children.Add(UiTheme.Card(brandInner, new Thickness(16)));

        root.Children.Add(new Border { Height = 12 });

        // 支持能力标签
        var capStack = new StackPanel();
        capStack.Children.Add(UiTheme.Heading("支持对象与工程特性", 14));
        var tags = new WrapPanel { Margin = new Thickness(0, 10, 0, 4) };
        foreach (var label in new[]
        {
            "国标 / 美标 / 欧标", "双语独立图层", "免炸块穿透图块", "线框假表格感知", "持久翻译记忆库",
            "Excel 双向审校", "出图漏译/SHX质检", "多DWG免开图批处理", "MText 多行定宽", "原生 TABLE 合并格"
        })
        {
            var badge = UiTheme.Badge(label, StatusKind.Neutral);
            badge.Margin = new Thickness(0, 0, 6, 6);
            tags.Children.Add(badge);
        }
        capStack.Children.Add(tags);
        root.Children.Add(UiTheme.Card(capStack, new Thickness(16)));

        root.Children.Add(new Border { Height = 12 });

        // 当前运行状态摘要
        var infoGrid = new Grid();
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var std = DrawingStandards.Normalize(settings.Translation.DrawingStandard);
        var stdSummary = std == DrawingStandards.Us
            ? $"{DrawingStandards.GetDisplayName(std)}（全大写：{(settings.Translation.UsUppercaseStyle ? "开" : "关")}）"
            : DrawingStandards.GetDisplayName(std);
        var modelSummary = ProviderTypes.IsLocalOffline(settings.Provider.Type)
            ? $"非AI翻译 [灰度]（支持中英互译，不支持长句 · 独立英文词库 {NonAiEnglishDictionary.Instance.EntryCount:N0} 条）"
            : $"{settings.Provider.Type} · {(string.IsNullOrWhiteSpace(settings.Provider.Model) ? "未设置模型" : settings.Provider.Model)}";
        var rows = new (string Label, string Value)[]
        {
            ("模型服务", modelSummary),
            ("翻译方向", $"{settings.Provider.SourceLanguage.ToUpperInvariant()} → {settings.Provider.TargetLanguage.ToUpperInvariant()} · {EngineeringDisciplines.GetDisplayName(settings.Translation.Discipline)}"),
            ("图纸标准", stdSummary),
            ("内置/本地词库", $"{glossaryDoc.Categories.Count} 个分类 · {glossaryDoc.Terms.Count:N0} 条术语（启用 {glossaryDoc.Terms.Count(x => x.Enabled):N0} 条）"),
            ("在线发送权限", settings.Privacy.AllowOnlineTranslation ? "已开启" : "未开启（需在翻译设置中启用）")
        };
        for (var i = 0; i < rows.Length; i++)
        {
            infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var k = new TextBlock { Text = rows[i].Label, Foreground = UiTheme.TextMuted, Margin = new Thickness(0, 4, 8, 4), FontSize = 12.5 };
            var v = new TextBlock { Text = rows[i].Value, Foreground = UiTheme.TextPrimary, Margin = new Thickness(0, 4, 0, 4), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(k, i);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            infoGrid.Children.Add(k);
            infoGrid.Children.Add(v);
        }
        root.Children.Add(UiTheme.Card(infoGrid, new Thickness(14)));

        // 底部快捷操作
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var closeBtn = UiTheme.Button("关闭", (_, _) => Close(), ButtonKind.Primary, 82);
        closeBtn.IsCancel = true;
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);

        var leftActions = new StackPanel { Orientation = Orientation.Horizontal };
        var cfgBtn = UiTheme.Button("翻译设置", (_, _) => { Close(); TranslationSettingsWindow.ShowDialogWindow(); }, ButtonKind.Secondary, 88);
        cfgBtn.Margin = new Thickness(0);
        leftActions.Children.Add(cfgBtn);
        leftActions.Children.Add(UiTheme.Button("词库管理", (_, _) => { Close(); GlossaryManagementWindow.ShowDialogWindow(); }, ButtonKind.Secondary, 88));
        leftActions.Children.Add(UiTheme.Button("日志目录", (_, _) =>
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadTranslate", "logs");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }, ButtonKind.Ghost, 78));
        footer.Children.Add(leftActions);

        root.Children.Add(footer);
        return root;
    }
}
