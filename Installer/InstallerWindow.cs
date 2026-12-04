using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace CadTranslate.Installer;

internal sealed class InstallerWindow : Window
{
    private readonly bool _uninstallMode;
    private readonly StackPanel _checkRowsPanel = new();
    private readonly Border _missingRuntimePanel = new();
    private readonly StackPanel _missingRuntimeStack = new();
    private readonly CheckBox _bypassMissingRuntimeCheck = new();
    private readonly Border _acadWarningBanner = new();
    private readonly TextBlock _acadWarningText = new();
    private readonly CheckBox _removeUserDataCheck = new();
    private readonly ProgressBar _progressBar = new();
    private readonly TextBlock _statusText = new();
    private readonly Border _statusBanner = new();
    private readonly Button _primaryButton;
    private readonly Button _secondaryButton;
    private readonly Button _refreshButton;

    private EnvironmentReport? _lastReport;
    private bool _busy;
    private bool _finished;
    private bool _scheduleSelfCleanup;

    private const string StylesXaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style TargetType="Button">
    <Setter Property="FocusVisualStyle" Value="{x:Null}" />
    <Setter Property="FontFamily" Value="Microsoft YaHei UI" />
    <Setter Property="FontSize" Value="13" />
    <Setter Property="Cursor" Value="Hand" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="Bd"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="6"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.88" />
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.76" />
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Bd" Property="Opacity" Value="0.45" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="ProgressBar">
    <Setter Property="Height" Value="8" />
    <Setter Property="Foreground" Value="#1677FF" />
    <Setter Property="Background" Value="#E2E8F0" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ProgressBar">
          <Grid>
            <Border x:Name="PART_Track" Background="{TemplateBinding Background}" CornerRadius="4" />
            <Border x:Name="PART_Indicator" HorizontalAlignment="Left" Background="{TemplateBinding Foreground}" CornerRadius="4" />
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>
""";

    public InstallerWindow(bool uninstallMode)
    {
        _uninstallMode = uninstallMode;
        var alreadyInstalled = InstallEngine.IsAlreadyInstalled();
        Title = _uninstallMode
            ? $"卸载 {InstallEngine.ProductName}"
            : $"{InstallEngine.ProductName} V{InstallEngine.AppVersion} 安装向导";
        Width = 640;
        MaxHeight = Math.Max(560, SystemParameters.WorkArea.Height - 40);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        Background = Hex("#F3F6FA");
        Foreground = Hex("#0F172A");
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        try
        {
            if (XamlReader.Parse(StylesXaml) is ResourceDictionary dict)
            {
                Resources.MergedDictionaries.Add(dict);
            }
        }
        catch
        {
            // Fallback cleanly.
        }

        _refreshButton = MakeButton("重新检测", (_, _) => RefreshEnvironment(), secondary: true, minWidth: 82);
        _refreshButton.Height = 28;
        _refreshButton.FontSize = 12;

        _secondaryButton = MakeButton("关闭", (_, _) => Close(), secondary: true, minWidth: 86);
        _secondaryButton.IsCancel = true;

        var primaryLabel = _uninstallMode
            ? "确认卸载"
            : alreadyInstalled ? "升级并覆盖安装" : "立即安装";
        _primaryButton = MakeButton(primaryLabel, OnPrimaryActionClick, secondary: false, danger: _uninstallMode, minWidth: 128);
        _primaryButton.IsDefault = true;

        _bypassMissingRuntimeCheck.Content = "我已知晓缺少必需 .NET 组件，仍先部署插件文件（需稍后自行安装 .NET 后再启动 AutoCAD）";
        _bypassMissingRuntimeCheck.FontSize = 12;
        _bypassMissingRuntimeCheck.Foreground = Hex("#7C2D12");
        _bypassMissingRuntimeCheck.Margin = new Thickness(0, 10, 0, 0);
        _bypassMissingRuntimeCheck.Checked += (_, _) => UpdatePrimaryButtonState();
        _bypassMissingRuntimeCheck.Unchecked += (_, _) => UpdatePrimaryButtonState();

        Content = BuildContent(alreadyInstalled);
        RefreshEnvironment();
        Closed += (_, _) =>
        {
            if (_scheduleSelfCleanup)
            {
                InstallEngine.ScheduleBundleDirectoryCleanup();
            }
        };
    }

    private UIElement BuildContent(bool alreadyInstalled)
    {
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var root = new StackPanel { Margin = new Thickness(20) };

        // 顶部品牌头
        var headerInner = new DockPanel();
        var badge = new Border
        {
            Background = Hex("#EAF3FF"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = _uninstallMode ? "卸载程序" : $"V{InstallEngine.AppVersion}",
                Foreground = Hex("#1D4ED8"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 12
            }
        };
        DockPanel.SetDock(badge, Dock.Right);
        headerInner.Children.Add(badge);

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = InstallEngine.ProductName,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = Hex("#0F172A")
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = _uninstallMode
                ? "将从 AutoCAD ApplicationPlugins 目录移除插件，不影响其他 AutoCAD 插件。"
                : "面向建筑工程设计图纸的 AutoCAD 智能翻译插件（全适配 AutoCAD 2018–2026）",
            Foreground = Hex("#475569"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        headerInner.Children.Add(titleStack);
        root.Children.Add(Card(headerInner, 16));
        root.Children.Add(new Border { Height = 12 });

        // 环境与运行组件检测卡片
        var infoStack = new StackPanel();
        var envHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(_refreshButton, Dock.Right);
        envHeader.Children.Add(_refreshButton);
        envHeader.Children.Add(new TextBlock
        {
            Text = "本机环境与 .NET 组件检测",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        infoStack.Children.Add(envHeader);

        infoStack.Children.Add(_checkRowsPanel);

        // 缺失 / 建议安装的 .NET 运行时官方下载引导区
        _missingRuntimePanel.BorderThickness = new Thickness(1);
        _missingRuntimePanel.CornerRadius = new CornerRadius(6);
        _missingRuntimePanel.Padding = new Thickness(12, 10, 12, 10);
        _missingRuntimePanel.Margin = new Thickness(0, 10, 0, 0);
        _missingRuntimePanel.Child = _missingRuntimeStack;
        _missingRuntimePanel.Visibility = Visibility.Collapsed;
        infoStack.Children.Add(_missingRuntimePanel);

        // AutoCAD 运行中提醒
        _acadWarningText.Foreground = Hex("#B45309");
        _acadWarningText.FontSize = 12;
        _acadWarningText.TextWrapping = TextWrapping.Wrap;
        _acadWarningBanner.Background = Hex("#FFFBEB");
        _acadWarningBanner.BorderBrush = Hex("#FDE68A");
        _acadWarningBanner.BorderThickness = new Thickness(1);
        _acadWarningBanner.CornerRadius = new CornerRadius(6);
        _acadWarningBanner.Padding = new Thickness(10, 8, 10, 8);
        _acadWarningBanner.Margin = new Thickness(0, 10, 0, 0);
        _acadWarningBanner.Child = _acadWarningText;
        infoStack.Children.Add(_acadWarningBanner);

        infoStack.Children.Add(new Border { Height = 1, Background = Hex("#E2E8F0"), Margin = new Thickness(0, 12, 0, 10) });

        infoStack.Children.Add(new TextBlock
        {
            Text = "部署目录（Autodesk 标准 Bundle 自动加载，一份安装包同时适配 AutoCAD 2018–2026）：",
            FontSize = 12,
            Foreground = Hex("#64748B")
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = InstallEngine.BundleRoot,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = Hex("#0F172A"),
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });

        if (_uninstallMode)
        {
            _removeUserDataCheck.Content = "同时删除个人设置（settings.json）、自定义词库与本地翻译历史记录";
            _removeUserDataCheck.Margin = new Thickness(0, 12, 0, 0);
            _removeUserDataCheck.FontSize = 12.5;
            infoStack.Children.Add(_removeUserDataCheck);
        }
        else
        {
            var noteText = alreadyInstalled
                ? "检测到本机已安装旧版：升级时将先自动备份旧版，若失败会自动回滚，且保留你的现有配置与自定义词库。"
                : "包含多行 MText 无损保护、设计说明定宽重排、多重引线/块属性/标注附注、原生 TABLE、双语对照及 5,600+ 工程词库。";
            infoStack.Children.Add(new TextBlock
            {
                Text = noteText,
                FontSize = 12,
                Foreground = Hex("#475569"),
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }

        root.Children.Add(Card(infoStack, 16));
        root.Children.Add(new Border { Height = 12 });

        // 进度与状态区
        var progressStack = new StackPanel();
        _progressBar.Minimum = 0;
        _progressBar.Maximum = 100;
        _progressBar.Value = 0;
        progressStack.Children.Add(_progressBar);

        _statusText.Text = _uninstallMode ? "准备就绪，点击“确认卸载”开始。" : "准备就绪，点击“立即安装”开始部署。";
        _statusText.FontSize = 12.5;
        _statusText.Foreground = Hex("#334155");
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusBanner.Background = Hex("#F8FAFC");
        _statusBanner.BorderBrush = Hex("#DCE3EE");
        _statusBanner.BorderThickness = new Thickness(1);
        _statusBanner.CornerRadius = new CornerRadius(6);
        _statusBanner.Padding = new Thickness(10, 8, 10, 8);
        _statusBanner.Margin = new Thickness(0, 10, 0, 0);
        _statusBanner.Child = _statusText;
        progressStack.Children.Add(_statusBanner);
        root.Children.Add(Card(progressStack, 14));

        // 底部按钮
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        rightButtons.Children.Add(_secondaryButton);
        _primaryButton.Margin = new Thickness(8, 0, 0, 0);
        rightButtons.Children.Add(_primaryButton);
        DockPanel.SetDock(rightButtons, Dock.Right);
        footer.Children.Add(rightButtons);

        if (!_uninstallMode && alreadyInstalled)
        {
            var switchToUninstall = MakeButton("卸载现有版本", (_, _) =>
            {
                var uninst = new InstallerWindow(uninstallMode: true);
                uninst.Show();
                Close();
            }, secondary: true, minWidth: 108);
            footer.Children.Add(switchToUninstall);
        }

        root.Children.Add(footer);
        scroll.Content = root;
        return scroll;
    }

    private void RefreshEnvironment(bool preserveStatus = false)
    {
        var report = InstallEngine.InspectEnvironment();
        _lastReport = report;

        _checkRowsPanel.Children.Clear();
        foreach (var item in report.Items)
        {
            _checkRowsPanel.Children.Add(BuildCheckRow(item));
        }

        // 卸载模式不阻止用户卸载，也不提示安装缺失运行组件
        if (!_uninstallMode && report.MissingDownloadItems.Count > 0)
        {
            BuildMissingRuntimePanel(report);
            _missingRuntimePanel.Visibility = Visibility.Visible;
        }
        else
        {
            _missingRuntimePanel.Visibility = Visibility.Collapsed;
            _bypassMissingRuntimeCheck.IsChecked = false;
        }

        if (report.Snapshot.RunningAutoCadCount > 0)
        {
            _acadWarningBanner.Visibility = Visibility.Visible;
            _acadWarningText.Text = $"检测到 {report.Snapshot.RunningAutoCadCount} 个正在运行的 AutoCAD 进程（acad.exe）。请先保存图纸并关闭 AutoCAD，再点击“重新检测”。";
        }
        else if (!report.Snapshot.Is64BitOperatingSystem)
        {
            _acadWarningBanner.Visibility = Visibility.Visible;
            _acadWarningText.Text = "当前为 32 位 Windows，AutoCAD 2018–2026 插件仅支持 64 位 Windows。";
        }
        else
        {
            _acadWarningBanner.Visibility = Visibility.Collapsed;
        }

        UpdatePrimaryButtonState(preserveStatus);
    }

    private UIElement BuildCheckRow(EnvironmentCheckItem item)
    {
        Brush badgeBg;
        Brush badgeFg;
        switch (item.Status)
        {
            case RequirementStatus.Passed:
                badgeBg = Hex("#ECFDF5");
                badgeFg = Hex("#059669");
                break;
            case RequirementStatus.Missing:
                badgeBg = Hex("#FEF2F2");
                badgeFg = Hex("#DC2626");
                break;
            case RequirementStatus.Warning:
                badgeBg = Hex("#FFFBEB");
                badgeFg = Hex("#B45309");
                break;
            default:
                badgeBg = Hex("#F1F5F9");
                badgeFg = Hex("#64748B");
                break;
        }

        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pill = new Border
        {
            Background = badgeBg,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Child = new TextBlock
            {
                Text = item.StatusBadge,
                Foreground = badgeFg,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11
            }
        };
        Grid.SetColumn(pill, 0);
        row.Children.Add(pill);

        var nameText = new TextBlock
        {
            Text = item.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            Foreground = Hex("#0F172A"),
            Margin = new Thickness(4, 1, 8, 0),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(nameText, 1);
        row.Children.Add(nameText);

        var detailText = new TextBlock
        {
            Text = item.Detail,
            FontSize = 12,
            Foreground = item.Status == RequirementStatus.Missing ? Hex("#B91C1C") : Hex("#475569"),
            Margin = new Thickness(0, 1, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(detailText, 2);
        row.Children.Add(detailText);

        return row;
    }

    private void BuildMissingRuntimePanel(EnvironmentReport report)
    {
        var isRequired = report.HasMissingRequiredRuntime;
        _missingRuntimePanel.Background = isRequired ? Hex("#FEF2F2") : Hex("#FFFBEB");
        _missingRuntimePanel.BorderBrush = isRequired ? Hex("#FECACA") : Hex("#FDE68A");

        _missingRuntimeStack.Children.Clear();
        _missingRuntimeStack.Children.Add(new TextBlock
        {
            Text = isRequired
                ? "缺少必需的 .NET 运行组件（请从微软官方下载并安装）"
                : "未检测到以下 .NET 运行组件（请按您实际使用的 AutoCAD 版本自行安装）",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = isRequired ? Hex("#B91C1C") : Hex("#92400E"),
            TextWrapping = TextWrapping.Wrap
        });

        _missingRuntimeStack.Children.Add(new TextBlock
        {
            Text = "本安装包不含 .NET 运行时。请点击下方微软官方链接下载并安装完成后，再点击右上角“重新检测”：",
            FontSize = 12,
            Foreground = isRequired ? Hex("#7F1D1D") : Hex("#78350F"),
            Margin = new Thickness(0, 4, 0, 8),
            TextWrapping = TextWrapping.Wrap
        });

        foreach (var missing in report.MissingDownloadItems)
        {
            if (string.IsNullOrWhiteSpace(missing.DownloadUrl)) continue;
            var url = missing.DownloadUrl!;

            var inner = new StackPanel();
            inner.Children.Add(new TextBlock
            {
                Text = missing.DownloadTitle ?? missing.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                Foreground = Hex("#0F172A"),
                TextWrapping = TextWrapping.Wrap
            });

            if (!string.IsNullOrWhiteSpace(missing.DownloadGuide))
            {
                inner.Children.Add(new TextBlock
                {
                    Text = missing.DownloadGuide,
                    FontSize = 11.5,
                    Foreground = Hex("#475569"),
                    Margin = new Thickness(0, 3, 0, 6),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var linkRow = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var openBtn = MakeButton("打开官方下载页", (_, _) => OpenOfficialUrl(url), secondary: false, minWidth: 112);
            openBtn.Height = 28;
            openBtn.FontSize = 12;
            openBtn.Padding = new Thickness(10, 0, 10, 0);

            Button? copyBtn = null;
            copyBtn = MakeButton("复制链接", (_, _) =>
            {
                try
                {
                    Clipboard.SetText(url);
                    if (copyBtn is not null) copyBtn.Content = "已复制 ✓";
                }
                catch
                {
                    // Ignore clipboard lock errors.
                }
            }, secondary: true, minWidth: 74);
            copyBtn.Height = 28;
            copyBtn.FontSize = 12;
            copyBtn.Padding = new Thickness(10, 0, 10, 0);
            copyBtn.Margin = new Thickness(6, 0, 0, 0);

            actions.Children.Add(openBtn);
            actions.Children.Add(copyBtn);
            DockPanel.SetDock(actions, Dock.Right);
            linkRow.Children.Add(actions);

            var urlBox = new TextBox
            {
                Text = url,
                IsReadOnly = true,
                BorderThickness = new Thickness(1),
                BorderBrush = Hex("#CBD5E1"),
                Background = Hex("#F8FAFC"),
                Foreground = Hex("#1D4ED8"),
                FontSize = 11.5,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            linkRow.Children.Add(urlBox);
            inner.Children.Add(linkRow);

            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = isRequired ? Hex("#FCA5A5") : Hex("#FCD34D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Child = inner
            };
            _missingRuntimeStack.Children.Add(card);
        }

        if (isRequired)
        {
            _missingRuntimeStack.Children.Add(_bypassMissingRuntimeCheck);
        }
    }

    private void UpdatePrimaryButtonState(bool preserveStatus = false)
    {
        if (_busy || _finished) return;

        var report = _lastReport;
        if (report is null)
        {
            _primaryButton.IsEnabled = true;
            return;
        }

        if (_uninstallMode)
        {
            _primaryButton.IsEnabled = report.Snapshot.RunningAutoCadCount == 0;
            return;
        }

        if (report.HasHardBlocker)
        {
            _primaryButton.IsEnabled = false;
            return;
        }

        if (report.HasMissingRequiredRuntime && _bypassMissingRuntimeCheck.IsChecked != true)
        {
            _primaryButton.IsEnabled = false;
            if (!preserveStatus)
            {
                _statusText.Text = "检测到缺少必需的 .NET 运行组件：请先通过上方微软官方链接下载并安装，然后点击“重新检测”。";
            }
            return;
        }

        _primaryButton.IsEnabled = true;
        if (!_finished && !preserveStatus)
        {
            _statusText.Text = report.HasMissingRequiredRuntime
                ? "已勾选跳过组件校验，点击下方按钮可先部署插件文件（请在安装完 .NET 后再启动 AutoCAD）。"
                : "环境检测通过，点击下方按钮开始部署。";
        }
    }

    private void OpenOfficialUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"未能自动打开浏览器（{ex.Message}）。\n\n请手动复制以下微软官方地址到浏览器打开：\n{url}",
                "打开官方下载页",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void OnPrimaryActionClick(object? sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            Close();
            return;
        }

        if (_busy) return;
        _busy = true;
        _primaryButton.IsEnabled = false;
        _secondaryButton.IsEnabled = false;
        _refreshButton.IsEnabled = false;
        _bypassMissingRuntimeCheck.IsEnabled = false;

        var removeUserData = _removeUserDataCheck.IsChecked == true;
        var bypassMissingRuntime = _bypassMissingRuntimeCheck.IsChecked == true;
        try
        {
            await Task.Run(() =>
            {
                if (_uninstallMode)
                {
                    InstallEngine.Uninstall(removeUserData, ReportProgress, out var scheduled);
                    _scheduleSelfCleanup = scheduled;
                }
                else
                {
                    InstallEngine.Install(ReportProgress, ignoreMissingRuntime: bypassMissingRuntime);
                }
            });

            _finished = true;
            _statusBanner.Background = Hex("#ECFDF5");
            _statusBanner.BorderBrush = Hex("#A7F3D0");
            _statusText.Foreground = Hex("#059669");
            if (!_uninstallMode && _lastReport?.HasMissingRequiredRuntime == true)
            {
                _statusText.Text = "插件文件已部署完成！请务必先安装上方提示缺失的 .NET 官方运行时，再重新打开 AutoCAD。";
            }
            _primaryButton.Content = "完成并关闭";
            _primaryButton.Background = Hex("#1677FF");
            _primaryButton.Foreground = Brushes.White;
            _primaryButton.BorderBrush = Hex("#1677FF");
            _primaryButton.IsEnabled = true;
            _secondaryButton.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _statusBanner.Background = Hex("#FEF2F2");
            _statusBanner.BorderBrush = Hex("#FECACA");
            _statusText.Foreground = Hex("#DC2626");
            _statusText.Text = (_uninstallMode ? "卸载失败：" : "安装失败（若存在旧版已尝试自动回滚）：") + ex.Message;
            _secondaryButton.IsEnabled = true;
            _refreshButton.IsEnabled = true;
            _bypassMissingRuntimeCheck.IsEnabled = true;
            RefreshEnvironment(preserveStatus: true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void ReportProgress(int percent, string message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _progressBar.Value = Math.Max(0, Math.Min(100, percent));
            _statusText.Text = message;
        }));
    }

    private static Border Card(UIElement child, double padding) => new()
    {
        Background = Brushes.White,
        BorderBrush = Hex("#DCE3EE"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(padding),
        Child = child
    };

    private static Button MakeButton(string text, RoutedEventHandler handler, bool secondary, bool danger = false, double minWidth = 90)
    {
        var btn = new Button
        {
            Content = text,
            MinWidth = minWidth,
            Height = 35,
            Padding = new Thickness(14, 0, 14, 0),
            FontWeight = FontWeights.Medium,
            BorderThickness = new Thickness(1)
        };
        if (danger)
        {
            btn.Background = Hex("#DC2626");
            btn.Foreground = Brushes.White;
            btn.BorderBrush = Hex("#DC2626");
        }
        else if (secondary)
        {
            btn.Background = Brushes.White;
            btn.Foreground = Hex("#0F172A");
            btn.BorderBrush = Hex("#CBD5E1");
        }
        else
        {
            btn.Background = Hex("#1677FF");
            btn.Foreground = Brushes.White;
            btn.BorderBrush = Hex("#1677FF");
        }
        btn.Click += handler;
        return btn;
    }

    private static SolidColorBrush Hex(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }
}
