using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace CadTranslate;

/// <summary>
/// 非模态翻译进度浮窗（HUD）：
/// 后台翻译期间实时展示进度条、写回/缓存复用/跳过/失败统计及一键中止按钮，不阻塞 CAD 缩放与平移。
/// 自动按 AutoCAD 所在显示器的 DPI 与工作区尺寸动态贴合右下角，并在文字换行增高时自动防溢出。
/// </summary>
public sealed class TranslationProgressWindow : Window
{
    private const double RightMargin = 28;
    private const double BottomMargin = 52; // 避让 Windows 任务栏与 AutoCAD 底部状态栏
    private const double EdgePadding = 16;

    private readonly ProgressBar _progressBar = new();
    private readonly TextBlock _subtitleText = new();
    private readonly TextBlock _percentText = new();
    private readonly TextBlock _appliedCount;
    private readonly TextBlock _cachedCount;
    private readonly TextBlock _skippedCount;
    private readonly TextBlock _failedCount;
    private readonly TextBlock _statusLine = new();
    private readonly Border _statusBanner = new();
    private readonly Button _actionButton;
    private readonly Action _onCancel;
    private bool _completed;
    private bool _closed;
    private bool _initialPositioned;

    private TranslationProgressWindow(string title, string subtitle, int totalSteps, Action onCancel)
    {
        _onCancel = onCancel;
        Title = $"{AppVersionInfo.ProductName} · 任务进度";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UiTheme.ApplyWindow(this);

        // 先给一个安全的保守初值（避免窗口首帧闪在屏幕外），Loaded 后按真实渲染高度与 CAD 所在屏精准定位
        var initialWork = SystemParameters.WorkArea;
        Left = Math.Max(initialWork.Left + EdgePadding, initialWork.Right - Width - RightMargin);
        Top = Math.Max(initialWork.Top + EdgePadding, initialWork.Bottom - 400);

        _subtitleText.Text = subtitle;
        _subtitleText.FontSize = 12;
        _subtitleText.Foreground = UiTheme.TextSecondary;
        _subtitleText.TextWrapping = TextWrapping.Wrap;

        _progressBar.Minimum = 0;
        _progressBar.Maximum = Math.Max(1, totalSteps);
        _progressBar.Value = 0;

        _percentText.Text = $"0 / {totalSteps} (0%)";
        _percentText.FontSize = 12;
        _percentText.FontWeight = FontWeights.SemiBold;
        _percentText.Foreground = UiTheme.AccentText;

        var appliedTile = UiTheme.MetricTile("已写回", out _appliedCount, StatusKind.Success);
        var cachedTile = UiTheme.MetricTile("缓存复用", out _cachedCount, StatusKind.Info);
        var skippedTile = UiTheme.MetricTile("已跳过", out _skippedCount, StatusKind.Neutral);
        var failedTile = UiTheme.MetricTile("失败", out _failedCount, StatusKind.Error);

        var metricsGrid = new Grid { Margin = new Thickness(0, 12, 0, 10) };
        for (var i = 0; i < 4; i++)
        {
            metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (i < 3) metricsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        }
        Grid.SetColumn(appliedTile, 0);
        Grid.SetColumn(cachedTile, 2);
        Grid.SetColumn(skippedTile, 4);
        Grid.SetColumn(failedTile, 6);
        metricsGrid.Children.Add(appliedTile);
        metricsGrid.Children.Add(cachedTile);
        metricsGrid.Children.Add(skippedTile);
        metricsGrid.Children.Add(failedTile);

        _statusLine.Text = "正在向模型服务发送请求，AutoCAD 可正常缩放和平移...";
        _statusLine.FontSize = 12;
        _statusLine.Foreground = UiTheme.TextSecondary;
        _statusLine.TextWrapping = TextWrapping.Wrap;
        _statusBanner.Background = UiTheme.AccentSoft;
        _statusBanner.CornerRadius = new CornerRadius(6);
        _statusBanner.Padding = new Thickness(10, 7, 10, 7);
        _statusBanner.Child = _statusLine;

        _actionButton = UiTheme.Button("中止翻译", OnActionClick, ButtonKind.Danger, 94);
        _actionButton.Height = 32;

        var header = new StackPanel();
        var titleRow = new DockPanel();
        var badge = UiTheme.Badge("后台执行中", StatusKind.Info);
        DockPanel.SetDock(badge, Dock.Right);
        titleRow.Children.Add(badge);
        titleRow.Children.Add(UiTheme.Heading(title, 15));
        header.Children.Add(titleRow);
        _subtitleText.Margin = new Thickness(0, 4, 0, 10);
        header.Children.Add(_subtitleText);

        var progressHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        DockPanel.SetDock(_percentText, Dock.Right);
        progressHeader.Children.Add(_percentText);
        progressHeader.Children.Add(new TextBlock { Text = "执行进度", FontSize = 12, Foreground = UiTheme.TextMuted });

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(_actionButton, Dock.Right);
        footer.Children.Add(_actionButton);
        footer.Children.Add(new TextBlock
        {
            Text = "写回完成后可直接 UNDO 撤回",
            FontSize = 11.5,
            Foreground = UiTheme.TextMuted,
            VerticalAlignment = VerticalAlignment.Center
        });

        var content = new StackPanel();
        content.Children.Add(header);
        content.Children.Add(progressHeader);
        content.Children.Add(_progressBar);
        content.Children.Add(metricsGrid);
        content.Children.Add(_statusBanner);
        content.Children.Add(footer);

        Content = new Border { Padding = new Thickness(16), Child = UiTheme.Card(content, new Thickness(16)) };
        Loaded += (_, _) => PositionWithinHostWorkArea(initialPlacement: true);
        SizeChanged += (_, _) => PositionWithinHostWorkArea(initialPlacement: !_initialPositioned);
        Closed += (_, _) => _closed = true;
    }

    private void PositionWithinHostWorkArea(bool initialPlacement)
    {
        if (_closed) return;

        var workArea = ResolveHostWorkAreaDip();
        var winWidth = ActualWidth > 1 ? ActualWidth : Width;
        var winHeight = ActualHeight > 1 ? ActualHeight : 340;

        if (initialPlacement)
        {
            var anchor = ResolveOwnerWindowRectDip(workArea);
            var targetRight = Math.Min(workArea.Right - RightMargin, anchor.Right - RightMargin);
            var targetBottom = Math.Min(workArea.Bottom - BottomMargin, anchor.Bottom - BottomMargin);

            Left = Clamp(targetRight - winWidth, workArea.Left + EdgePadding, Math.Max(workArea.Left + EdgePadding, workArea.Right - winWidth - EdgePadding));
            Top = Clamp(targetBottom - winHeight, workArea.Top + EdgePadding, Math.Max(workArea.Top + EdgePadding, workArea.Bottom - winHeight - EdgePadding));
            _initialPositioned = true;
            return;
        }

        // 状态文字换行导致窗口增高时，仅在即将溢出边界时自动向上/向左回调，不干扰用户手动拖动
        var maxLeft = Math.Max(workArea.Left + EdgePadding, workArea.Right - winWidth - EdgePadding);
        var maxTop = Math.Max(workArea.Top + EdgePadding, workArea.Bottom - winHeight - EdgePadding);
        if (Left > maxLeft) Left = maxLeft;
        if (Left < workArea.Left + EdgePadding) Left = workArea.Left + EdgePadding;
        if (Top > maxTop) Top = maxTop;
        if (Top < workArea.Top + EdgePadding) Top = workArea.Top + EdgePadding;
    }

    private Rect ResolveHostWorkAreaDip()
    {
        try
        {
            var ownerHwnd = Autodesk.Windows.ComponentManager.ApplicationWindow;
            if (ownerHwnd != IntPtr.Zero)
            {
                var hMonitor = MonitorFromWindow(ownerHwnd, MonitorDefaultToNearest);
                if (hMonitor != IntPtr.Zero)
                {
                    var info = new MonitorInfo { cbSize = Marshal.SizeOf(typeof(MonitorInfo)) };
                    if (GetMonitorInfo(hMonitor, ref info))
                    {
                        return DeviceRectToDip(info.rcWork);
                    }
                }
            }
        }
        catch { }

        return SystemParameters.WorkArea;
    }

    private Rect ResolveOwnerWindowRectDip(Rect fallback)
    {
        try
        {
            var ownerHwnd = Autodesk.Windows.ComponentManager.ApplicationWindow;
            if (ownerHwnd != IntPtr.Zero && GetWindowRect(ownerHwnd, out var rect))
            {
                var dip = DeviceRectToDip(rect);
                if (dip.Width >= 320 && dip.Height >= 240)
                {
                    return dip;
                }
            }
        }
        catch { }

        return fallback;
    }

    private Rect DeviceRectToDip(NativeRect rect)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformFromDevice;
            var tl = m.Transform(new Point(rect.Left, rect.Top));
            var br = m.Transform(new Point(rect.Right, rect.Bottom));
            return new Rect(tl, br);
        }

        return new Rect(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    public static TranslationProgressWindow? ShowForSession(string title, string subtitle, int totalSteps, Action onCancel)
    {
        try
        {
            var window = new TranslationProgressWindow(title, subtitle, totalSteps, onCancel);
            _ = new WindowInteropHelper(window) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
            window.Show();
            return window;
        }
        catch
        {
            return null;
        }
    }

    public void UpdateProgress(int currentStep, int totalSteps, int applied, int cached, int skipped, int failed, string status)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed) return;
            var safeTotal = Math.Max(1, totalSteps);
            var safeCurrent = Math.Max(0, Math.Min(safeTotal, currentStep));
            _progressBar.Maximum = safeTotal;
            _progressBar.Value = safeCurrent;
            var pct = (int)Math.Round(safeCurrent * 100.0 / safeTotal);
            _percentText.Text = $"{safeCurrent} / {safeTotal} ({pct}%)";
            _appliedCount.Text = applied.ToString();
            _cachedCount.Text = cached.ToString();
            _skippedCount.Text = skipped.ToString();
            _failedCount.Text = failed.ToString();
            _statusLine.Text = status;
        }));
    }

    public void MarkCompleted(bool allSucceeded, string summary)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed) return;
            _completed = true;
            _progressBar.Value = _progressBar.Maximum;
            _percentText.Text = "已完成";
            var (fg, bg) = UiTheme.ResolveStatusColors(allSucceeded ? StatusKind.Success : StatusKind.Warning);
            _statusBanner.Background = bg;
            _statusLine.Foreground = fg;
            _statusLine.Text = summary;
            _actionButton.Content = "关闭";
            UiTheme.ApplyButtonKind(_actionButton, ButtonKind.Primary);
            _actionButton.IsEnabled = true;
        }));
    }

    public void SafeClose()
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed) return;
            try { Close(); } catch { }
        }));
    }

    private void OnActionClick(object? sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            Close();
            return;
        }

        _actionButton.IsEnabled = false;
        _actionButton.Content = "正在中止...";
        _statusLine.Text = "正在取消剩余后台请求...";
        _onCancel();
    }
}
