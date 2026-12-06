using System.Windows.Input;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadTranslate;

public static class RibbonMenu
{
    private const string TabId = "CadTranslate.Ribbon.Tab";
    private const string TabTitle = AppVersionInfo.ProductName;

    private static RibbonSplitButton? _languageSplitButton;
    private static RibbonSplitButton? _standardSplitButton;
    private static RibbonButton? _usUppercaseMenuItem;
    private static RibbonButton? _nonAiToggleMenuItem;
    private static RibbonButton? _heightAdjustButton;
    private static readonly List<(string Source, string Target, RibbonButton Item)> LanguageMenuItems = new();
    private static readonly List<(string Mode, RibbonButton Item)> OutputModeMenuItems = new();
    private static readonly List<(string Standard, RibbonButton Item)> StandardMenuItems = new();
    private static bool _initialized;
    private static bool _idleEnsureHooked;

    public static void Initialize()
    {
        if (_initialized)
        {
            TryEnsureTab();
            return;
        }
        _initialized = true;
        ComponentManager.ItemInitialized += OnComponentInitialized;
        AcadApp.SystemVariableChanged += OnSystemVariableChanged;
        if (!TryEnsureTab())
        {
            ArmIdleEnsure();
        }
    }

    public static void Terminate()
    {
        if (_initialized)
        {
            try { ComponentManager.ItemInitialized -= OnComponentInitialized; } catch { }
            try { AcadApp.SystemVariableChanged -= OnSystemVariableChanged; } catch { }
            _initialized = false;
        }
        DisarmIdleEnsure();
        try
        {
            var ribbon = ComponentManager.Ribbon;
            var existing = ribbon?.FindTab(TabId);
            if (existing is not null)
            {
                ribbon!.Tabs.Remove(existing);
            }
        }
        catch { }
        _languageSplitButton = null;
        _standardSplitButton = null;
        _usUppercaseMenuItem = null;
        _nonAiToggleMenuItem = null;
        _heightAdjustButton = null;
        LanguageMenuItems.Clear();
        OutputModeMenuItems.Clear();
        StandardMenuItems.Clear();
    }

    public static void RefreshLanguageIndicator(AppSettings? settings = null)
    {
        try
        {
            if (_languageSplitButton is null) return;
            var current = settings ?? AppSettings.Load();
            var src = current.Provider.SourceLanguage;
            var dst = current.Provider.TargetLanguage;
            var outputMode = TranslationOutputModes.Normalize(current.Translation.OutputMode);
            var shortLabel = LanguagePairs.FormatShort(src, dst);
            var fullLabel = LanguagePairs.FormatFull(src, dst);
            var outputLabel = TranslationOutputModes.GetDisplayName(outputMode);

            var isNonAi = ProviderTypes.IsLocalOffline(current.Provider.Type);
            var icon = RibbonIconFactory.CreateLanguageBadge(src, dst);
            _languageSplitButton.Text = isNonAi ? $"{shortLabel}(非AI)" : shortLabel;
            _languageSplitButton.LargeImage = icon;
            _languageSplitButton.Image = icon;
            var engineNote = isNonAi
                ? "当前引擎：非AI翻译 [灰度]（纯词库与独立英文词库，支持中英互译，不支持长句）。"
                : $"当前引擎：AI 大模型（{current.Provider.Model}）。";
            _languageSplitButton.ToolTip = new RibbonToolTip
            {
                Title = $"翻译语言：{fullLabel}",
                Content = $"当前输出模式：{outputLabel}。{engineNote}点击展开菜单一键切换翻译方向与输出模式（命令 CADTRANSLATELANG）。"
            };

            if (_nonAiToggleMenuItem is not null)
            {
                _nonAiToggleMenuItem.Text = isNonAi
                    ? "✓ 启用非AI翻译 [灰度]（支持中英互译，不支持长句）"
                    : "    启用非AI翻译 [灰度]（支持中英互译，不支持长句）";
            }

            foreach (var (s, t, item) in LanguageMenuItems)
            {
                var isActive = string.Equals(s, src, StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(t, dst, StringComparison.OrdinalIgnoreCase);
                var label = LanguagePairs.Presets.First(p => p.Source == s && p.Target == t).FullLabel;
                item.Text = isActive ? $"✓ {label}" : $"    {label}";
            }

            foreach (var (mode, item) in OutputModeMenuItems)
            {
                var isActive = string.Equals(mode, outputMode, StringComparison.OrdinalIgnoreCase);
                var label = $"输出：{TranslationOutputModes.GetDisplayName(mode)}";
                item.Text = isActive ? $"✓ {label}" : $"    {label}";
            }
        }
        catch
        {
            // Ignore UI refresh failures if Ribbon is rebuilding.
        }
    }

    public static void RefreshStandardIndicator(AppSettings? settings = null)
    {
        try
        {
            if (_standardSplitButton is null) return;
            var current = settings ?? AppSettings.Load();
            var std = DrawingStandards.Normalize(current.Translation.DrawingStandard);
            var icon = RibbonIconFactory.CreateStandardBadge(std);
            _standardSplitButton.Text = DrawingStandards.GetShortName(std);
            _standardSplitButton.LargeImage = icon;
            _standardSplitButton.Image = icon;
            var usCapNote = std == DrawingStandards.Us
                ? $"（美标全大写 ALL CAPS：{(current.Translation.UsUppercaseStyle ? "已开启" : "已关闭")}）"
                : string.Empty;
            _standardSplitButton.ToolTip = new RibbonToolTip
            {
                Title = $"图纸标准：{DrawingStandards.GetDisplayName(std)}{usCapNote}",
                Content = DrawingStandards.GetDescription(std) + " 点击展开菜单可一键切换国标 / 美标 / 欧标（命令 CADTRANSLATESTD）。"
            };

            foreach (var (code, item) in StandardMenuItems)
            {
                var active = string.Equals(code, std, StringComparison.OrdinalIgnoreCase);
                var label = DrawingStandards.GetDisplayName(code);
                item.Text = active ? $"✓ {label}" : $"    {label}";
            }

            if (_usUppercaseMenuItem is not null)
            {
                _usUppercaseMenuItem.Text = current.Translation.UsUppercaseStyle
                    ? "✓ 美标英文全大写（ALL CAPS）"
                    : "    美标英文全大写（ALL CAPS）";
            }
        }
        catch
        {
            // Ignore UI refresh failures if Ribbon is rebuilding.
        }
    }

    public static void RefreshTextStyleIndicators(AppSettings? settings = null)
    {
        try
        {
            if (_heightAdjustButton is null) return;
            var current = settings ?? AppSettings.Load();
            var summary = TextStyleAdjustCalculator.FormatSummary(current.Layout);
            _heightAdjustButton.ToolTip = new RibbonToolTip
            {
                Title = $"字高调节（当前：{summary}）",
                Content = "打开“字高调节”面板：在防重叠自适应（默认）、缩放比例（0.1–2.5，锁定字高）与文字高度（0–999，支持拾取图纸字高，锁定字高）三选一设置，并可立即应用到已译或框选文字。"
            };
        }
        catch
        {
            // Ignore UI refresh failures if Ribbon is rebuilding.
        }
    }

    private static void OnComponentInitialized(object? sender, RibbonItemEventArgs e)
    {
        if (TryEnsureTab())
        {
            DisarmIdleEnsure();
        }
    }

    private static void OnSystemVariableChanged(object? sender, SystemVariableChangedEventArgs e)
    {
        if (string.Equals(e.Name, "WSCURRENT", StringComparison.OrdinalIgnoreCase))
        {
            TryEnsureTab();
            // AutoCAD 2018 切换工作空间时，Ribbon 重建可能晚于 WSCURRENT 事件本身，始终通过 Idle 再核验一次。
            ArmIdleEnsure();
        }
    }

    private static void OnApplicationIdle(object? sender, EventArgs e)
    {
        if (TryEnsureTab())
        {
            DisarmIdleEnsure();
        }
    }

    private static void ArmIdleEnsure()
    {
        if (_idleEnsureHooked) return;
        try
        {
            AcadApp.Idle += OnApplicationIdle;
            _idleEnsureHooked = true;
        }
        catch
        {
            // Ignore if Idle event cannot be subscribed.
        }
    }

    private static void DisarmIdleEnsure()
    {
        if (!_idleEnsureHooked) return;
        try
        {
            AcadApp.Idle -= OnApplicationIdle;
        }
        catch
        {
            // Ignore during shutdown.
        }
        _idleEnsureHooked = false;
    }

    private static bool TryEnsureTab()
    {
        try
        {
            var ribbon = ComponentManager.Ribbon;
            if (ribbon is null)
            {
                return false;
            }

            if (ribbon.FindTab(TabId) is not null)
            {
                return true;
            }

            LanguageMenuItems.Clear();
            OutputModeMenuItems.Clear();
            StandardMenuItems.Clear();

            var tab = new RibbonTab
            {
                Id = TabId,
                Title = TabTitle
            };

            tab.Panels.Add(CreateLanguagePanel());
            tab.Panels.Add(CreateTranslationPanel());
            tab.Panels.Add(CreateLayoutAndLayerPanel());
            tab.Panels.Add(CreateQaAndHistoryPanel());
            tab.Panels.Add(CreateConfigurationPanel());
            tab.Panels.Add(CreateHelpPanel());
            ribbon.Tabs.Add(tab);

            var current = AppSettings.Load();
            RefreshLanguageIndicator(current);
            RefreshStandardIndicator(current);
            RefreshTextStyleIndicators(current);
            return true;
        }
        catch
        {
            // AutoCAD 2018 启动早期或切换工作空间瞬间 Ribbon 可能尚未就绪，留待后续事件/Idle 重试。
            return false;
        }
    }

    private static RibbonPanel CreateLanguagePanel()
    {
        var source = new RibbonPanelSource { Title = "语言与标准" };
        var settings = AppSettings.Load();
        var initIcon = RibbonIconFactory.CreateLanguageBadge(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage);

        // IsSplit = false：点击按钮任意位置都展开下拉菜单（菜单内含“打开语言与标准面板...”），
        // 避免不同 AutoCAD 版本对拆分按钮主体点击行为的差异。
        var split = new RibbonSplitButton
        {
            Text = LanguagePairs.FormatShort(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage),
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            IsSplit = false,
            IsSynchronizedWithCurrentItem = false,
            LargeImage = initIcon,
            Image = initIcon
        };

        foreach (var preset in LanguagePairs.Presets)
        {
            var itemIcon = RibbonIconFactory.CreateLanguageBadge(preset.Source, preset.Target);
            var item = new RibbonButton
            {
                Text = preset.FullLabel,
                ShowText = true,
                ShowImage = true,
                Image = itemIcon,
                LargeImage = itemIcon,
                Size = RibbonItemSize.Standard,
                CommandHandler = new DirectLanguageHandler(preset.Source, preset.Target)
            };
            split.Items.Add(item);
            LanguageMenuItems.Add((preset.Source, preset.Target, item));
        }

        split.Items.Add(new RibbonSeparator());

        foreach (var mode in new[]
        {
            TranslationOutputModes.Replace,
            TranslationOutputModes.BilingualSeparateLayer,
            TranslationOutputModes.BilingualNewLine,
            TranslationOutputModes.BilingualInline
        })
        {
            var modeItem = new RibbonButton
            {
                Text = $"输出：{TranslationOutputModes.GetDisplayName(mode)}",
                ShowText = true,
                ShowImage = false,
                Size = RibbonItemSize.Standard,
                CommandHandler = new DirectOutputModeHandler(mode)
            };
            split.Items.Add(modeItem);
            OutputModeMenuItems.Add((mode, modeItem));
        }

        split.Items.Add(new RibbonSeparator());
        split.Items.Add(new RibbonButton
        {
            Text = "打开语言与标准面板...",
            ShowText = true,
            ShowImage = false,
            Size = RibbonItemSize.Standard,
            CommandHandler = new CadCommandHandler("CADTRANSLATELANG")
        });

        _languageSplitButton = split;
        source.Items.Add(split);

        // 紧邻翻译语言的独立“图纸标准”快捷切换下拉按钮（国标 GB / 美标 US / 欧标 EU）
        var currentStd = DrawingStandards.Normalize(settings.Translation.DrawingStandard);
        var stdIcon = RibbonIconFactory.CreateStandardBadge(currentStd);
        var stdSplit = new RibbonSplitButton
        {
            Text = DrawingStandards.GetShortName(currentStd),
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            IsSplit = false,
            IsSynchronizedWithCurrentItem = false,
            LargeImage = stdIcon,
            Image = stdIcon
        };

        foreach (var item in DrawingStandards.All)
        {
            var badge = RibbonIconFactory.CreateStandardBadge(item.Code);
            var stdBtn = new RibbonButton
            {
                Text = item.DisplayName,
                ShowText = true,
                ShowImage = true,
                Image = badge,
                LargeImage = badge,
                Size = RibbonItemSize.Standard,
                ToolTip = new RibbonToolTip { Title = item.DisplayName, Content = item.Description },
                CommandHandler = new DirectDrawingStandardHandler(item.Code)
            };
            stdSplit.Items.Add(stdBtn);
            StandardMenuItems.Add((item.Code, stdBtn));
        }

        stdSplit.Items.Add(new RibbonSeparator());
        _usUppercaseMenuItem = new RibbonButton
        {
            Text = "✓ 美标英文全大写（ALL CAPS）",
            ShowText = true,
            ShowImage = false,
            Size = RibbonItemSize.Standard,
            ToolTip = new RibbonToolTip
            {
                Title = "美标英文全大写（AIA / NCS）",
                Content = "开启后，美标（US）英文译文自动采用 NCS 传统全大写，并严格保护 mm/kPa/MPa/kN/m² 等 SI 单位大小写。"
            },
            CommandHandler = new ToggleUsUppercaseHandler()
        };
        stdSplit.Items.Add(_usUppercaseMenuItem);

        stdSplit.Items.Add(new RibbonSeparator());
        stdSplit.Items.Add(new RibbonButton
        {
            Text = "打开语言与标准面板...",
            ShowText = true,
            ShowImage = false,
            Size = RibbonItemSize.Standard,
            CommandHandler = new CadCommandHandler("CADTRANSLATESTD")
        });

        _standardSplitButton = stdSplit;
        source.Items.Add(stdSplit);
        return new RibbonPanel { Source = source };
    }

    private static RibbonPanel CreateTranslationPanel()
    {
        var source = new RibbonPanelSource { Title = "工程图纸翻译" };
        source.Items.Add(CreateButton(
            "普通文字翻译",
            "CADTRANSLATE",
            "框选 DBText、MText、多重引线、块属性及图块定义内部文字；自动感知线框表格净宽防穿线并整段理解拆碎多行。",
            "translate"));
        source.Items.Add(CreateButton(
            "设计说明翻译",
            "CADTRANSLATENOTE",
            "将框选的多行设计说明合并整段理解并重建为定宽 MText，严格锁定原段落总宽度自动换行。",
            "note"));
        source.Items.Add(CreateButton(
            "翻译表格",
            "CADTRANSLATETABLE",
            "翻译 AutoCAD 原生 TABLE，自动处理合并单元格与公式保护，安全调整字号与行高。",
            "table"));

        var batchIcon = RibbonIconFactory.Create("batch");
        var batchSplit = new RibbonSplitButton
        {
            Text = "全图与批量",
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            IsSplit = false,
            IsSynchronizedWithCurrentItem = false,
            LargeImage = batchIcon,
            Image = batchIcon,
            ToolTip = new RibbonToolTip
            {
                Title = "全图过滤 / 多 DWG 批处理 / Excel 双向审校",
                Content = "支持当前图纸全空间（模型+各布局）图层过滤翻译、多 DWG 文件夹后台免开图批量翻译，以及导出/回填离线审校 Excel。"
            }
        };
        batchSplit.Items.Add(CreateStandardMenuItem("全图智能过滤翻译... (CADTRANSLATEALL)", "CADTRANSLATEALL", "batch"));
        batchSplit.Items.Add(CreateStandardMenuItem("多 DWG 文件夹后台批量翻译... (CADTRANSLATEBATCH)", "CADTRANSLATEBATCH", "batch"));
        batchSplit.Items.Add(new RibbonSeparator());
        batchSplit.Items.Add(CreateStandardMenuItem("导出离线审校 Excel... (CADTRANSLATEEXPORT)", "CADTRANSLATEEXPORT", "table"));
        batchSplit.Items.Add(CreateStandardMenuItem("导入审校 Excel 一键回填图纸... (CADTRANSLATEIMPORT)", "CADTRANSLATEIMPORT", "table"));
        source.Items.Add(batchSplit);

        return new RibbonPanel { Source = source };
    }

    private static RibbonPanel CreateLayoutAndLayerPanel()
    {
        var source = new RibbonPanelSource { Title = "排版与图层" };
        _heightAdjustButton = CreateButton(
            "字高调节",
            "CADTRANSLATESTYLE",
            "打开“字高调节”面板：防重叠自适应（默认）、缩放比例（0.1–2.5，锁定字高）与文字高度（0–999，支持拾取，锁定字高）三选一。",
            "scale");
        source.Items.Add(_heightAdjustButton);

        var layerIcon = RibbonIconFactory.Create("layer");
        var layerSplit = new RibbonSplitButton
        {
            Text = "双语图层",
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            IsSplit = false,
            IsSynchronizedWithCurrentItem = false,
            LargeImage = layerIcon,
            Image = layerIcon,
            ToolTip = new RibbonToolTip
            {
                Title = "双语独立图层一键显隐切换",
                Content = "针对“双语分图层”输出模式生成的 *_SRC（原文层）与 *_EN/_ZH/_RU（译文层），一键切换双语同显、仅看译文或仅看原文，绝不误关墙线轴网。"
            }
        };
        layerSplit.Items.Add(new RibbonButton
        {
            Text = "仅显译文（出外文图）",
            ShowText = true,
            ShowImage = true,
            Image = layerIcon,
            Size = RibbonItemSize.Standard,
            CommandHandler = new DirectLayerVisibilityHandler(BilingualLayerViewModes.TranslatedOnly)
        });
        layerSplit.Items.Add(new RibbonButton
        {
            Text = "仅显原文（出原语图）",
            ShowText = true,
            ShowImage = true,
            Image = layerIcon,
            Size = RibbonItemSize.Standard,
            CommandHandler = new DirectLayerVisibilityHandler(BilingualLayerViewModes.SourceOnly)
        });
        layerSplit.Items.Add(new RibbonButton
        {
            Text = "双语同显（对照审图）",
            ShowText = true,
            ShowImage = true,
            Image = layerIcon,
            Size = RibbonItemSize.Standard,
            CommandHandler = new DirectLayerVisibilityHandler(BilingualLayerViewModes.Both)
        });
        source.Items.Add(layerSplit);
        return new RibbonPanel { Source = source };
    }

    private static RibbonPanel CreateQaAndHistoryPanel()
    {
        var source = new RibbonPanelSource { Title = "质检与历史" };
        source.Items.Add(CreateButton(
            "图纸质检",
            "CADTRANSLATEQA",
            "出图前质检雷达：全空间（模型+各布局+图块+表格）漏译残留扫描定位与一键补译，以及 SHX 字体 ??? 问号乱码检测修复。",
            "qa"));
        source.Items.Add(CreateButton(
            "翻译历史",
            "CADTRANSLATEHISTORY",
            "查看本张图纸本地保存的历史翻译记录，支持直接修改译文写回、单条撤销还原、图元定位及一键导出 Excel。",
            "history"));
        return new RibbonPanel { Source = source };
    }

    private static RibbonPanel CreateConfigurationPanel()
    {
        var source = new RibbonPanelSource { Title = "词库与配置" };
        source.Items.Add(CreateButton(
            "翻译设置",
            "CADTRANSLATECONFIG",
            "配置 API 地址、API Key、自动获取模型列表、专业领域、双语分图层、图块穿透与排版策略。",
            "settings"));

        var glossaryIcon = RibbonIconFactory.Create("glossary");
        var dictSplit = new RibbonSplitButton
        {
            Text = "词库与记忆",
            ShowText = true,
            ShowImage = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            IsSplit = false,
            IsSynchronizedWithCurrentItem = false,
            LargeImage = glossaryIcon,
            Image = glossaryIcon,
            ToolTip = new RibbonToolTip
            {
                Title = "专业词库 & 跨图纸持久翻译记忆库",
                Content = "管理内置 5,970+ 条多标准（国标/美标/欧标）术语库，以及跨图纸 0ms 复用的项目级持久翻译记忆库（TM）。"
            }
        };
        dictSplit.Items.Add(CreateStandardMenuItem("专业词库管理... (CADTRANSLATEGLOSSARY)", "CADTRANSLATEGLOSSARY", "glossary"));
        dictSplit.Items.Add(CreateStandardMenuItem("项目翻译记忆库管理... (CADTRANSLATETM)", "CADTRANSLATETM", "tm"));
        dictSplit.Items.Add(new RibbonSeparator());
        _nonAiToggleMenuItem = new RibbonButton
        {
            Text = "    启用非AI翻译 [灰度]（支持中英互译，不支持长句）",
            ShowText = true,
            ShowImage = false,
            Size = RibbonItemSize.Standard,
            ToolTip = new RibbonToolTip
            {
                Title = "非AI翻译 [灰度]（支持中英互译，原专业词库优先）",
                Content = "无需 API Key，叠加原专业词库与独立综合英文词库（零污染原专业词库）；支持中英互译短语/标注/表格，不支持复杂长句翻译。"
            },
            CommandHandler = new ToggleNonAiModeHandler()
        };
        dictSplit.Items.Add(_nonAiToggleMenuItem);
        source.Items.Add(dictSplit);
        return new RibbonPanel { Source = source };
    }

    private static RibbonPanel CreateHelpPanel()
    {
        var source = new RibbonPanelSource { Title = "工具与帮助" };
        source.Items.Add(CreateButton(
            "中止翻译",
            "CADTRANSLATECANCEL",
            "立即停止当前图纸正在后台执行的翻译任务。",
            "cancel"));
        source.Items.Add(CreateButton(
            "打开日志",
            "CADTRANSLATELOG",
            "打开脱敏审计日志目录（JSONL）。",
            "log"));
        source.Items.Add(CreateButton(
            "关于插件",
            "CADTRANSLATEABOUT",
            $"查看 {AppVersionInfo.ProductName} V{AppVersionInfo.Version} 配置摘要与支持范围。",
            "about"));
        return new RibbonPanel { Source = source };
    }

    private static RibbonButton CreateStandardMenuItem(string text, string command, string iconName)
    {
        var icon = RibbonIconFactory.Create(iconName);
        return new RibbonButton
        {
            Text = text,
            ShowText = true,
            ShowImage = true,
            Image = icon,
            LargeImage = icon,
            Size = RibbonItemSize.Standard,
            CommandHandler = new CadCommandHandler(command)
        };
    }

    private static RibbonButton CreateButton(string text, string command, string tooltip, string iconName)
    {
        var icon = RibbonIconFactory.Create(iconName);
        return new RibbonButton
        {
            Text = text,
            ShowText = true,
            Size = RibbonItemSize.Large,
            Orientation = System.Windows.Controls.Orientation.Vertical,
            LargeImage = icon,
            Image = icon,
            ToolTip = new RibbonToolTip { Title = text, Content = tooltip },
            CommandHandler = new CadCommandHandler(command)
        };
    }

    private sealed class DirectLanguageHandler(string source, string target) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            var updated = AppSettings.WithLanguagePair(AppSettings.Load(), source, target);
            AppSettings.Save(updated);
            RefreshLanguageIndicator(updated);
            try
            {
                AcadApp.DocumentManager.MdiActiveDocument?.Editor
                    .WriteMessage($"\n{AppVersionInfo.ProductName}：翻译方向已切换为 {LanguagePairs.FormatFull(source, target)}。\n");
            }
            catch { }
        }
    }

    private sealed class DirectOutputModeHandler(string outputMode) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            var current = AppSettings.Load();
            var updated = AppSettings.WithLanguagePair(current, current.Provider.SourceLanguage, current.Provider.TargetLanguage, outputMode);
            AppSettings.Save(updated);
            RefreshLanguageIndicator(updated);
            try
            {
                AcadApp.DocumentManager.MdiActiveDocument?.Editor
                    .WriteMessage($"\n{AppVersionInfo.ProductName}：输出模式已切换为 {TranslationOutputModes.GetDisplayName(outputMode)}。\n");
            }
            catch { }
        }
    }

    private sealed class DirectDrawingStandardHandler(string standard) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            var updated = AppSettings.WithDrawingStandard(AppSettings.Load(), standard);
            AppSettings.Save(updated);
            RefreshStandardIndicator(updated);
            try
            {
                AcadApp.DocumentManager.MdiActiveDocument?.Editor
                    .WriteMessage($"\n{AppVersionInfo.ProductName}：图纸标准已切换为 {DrawingStandards.GetDisplayName(standard)}。\n");
            }
            catch { }
        }
    }

    private sealed class ToggleUsUppercaseHandler : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            var current = AppSettings.Load();
            var next = !current.Translation.UsUppercaseStyle;
            var updated = AppSettings.WithDrawingStandard(current, current.Translation.DrawingStandard, next);
            AppSettings.Save(updated);
            RefreshStandardIndicator(updated);
            try
            {
                AcadApp.DocumentManager.MdiActiveDocument?.Editor
                    .WriteMessage($"\n{AppVersionInfo.ProductName}：美标英文全大写（ALL CAPS）已{(next ? "开启" : "关闭")}。\n");
            }
            catch { }
        }
    }

    private sealed class ToggleNonAiModeHandler : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            var current = AppSettings.Load();
            var restoreAiType = !string.IsNullOrWhiteSpace(current.Provider.LastAiProviderType) &&
                                !ProviderTypes.IsLocalOffline(current.Provider.LastAiProviderType)
                ? current.Provider.LastAiProviderType
                : ProviderTypes.OpenAiCompatible;
            var nextType = ProviderTypes.IsLocalOffline(current.Provider.Type)
                ? restoreAiType
                : ProviderTypes.LocalOffline;
            var updated = AppSettings.WithProviderType(current, nextType);
            AppSettings.Save(updated);
            RefreshLanguageIndicator(updated);
            try
            {
                var msg = ProviderTypes.IsLocalOffline(nextType)
                    ? "已切换为「非AI翻译 [灰度]」模式（支持中英互译，不支持长句翻译）。"
                    : $"已切回 AI 在线翻译模式（{nextType}）。";
                AcadApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{msg}\n");
            }
            catch { }
        }
    }

    private sealed class DirectLayerVisibilityHandler(string viewMode) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => AcadApp.DocumentManager.MdiActiveDocument is not null;

        public void Execute(object? parameter)
        {
            var document = AcadApp.DocumentManager.MdiActiveDocument;
            if (document is null) return;
            var msg = BilingualLayerService.SwitchLayerVisibility(document, viewMode);
            try
            {
                document.Editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{msg}\n");
            }
            catch { }
        }
    }

    private sealed class CadCommandHandler(string command) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => AcadApp.DocumentManager.MdiActiveDocument is not null;

        public void Execute(object? parameter)
        {
            var document = AcadApp.DocumentManager.MdiActiveDocument;
            if (document is null) return;
            document.SendStringToExecute("\x03\x03" + command + " ", true, false, false);
        }
    }
}
