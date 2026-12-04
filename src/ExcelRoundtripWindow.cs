using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;

namespace CadTranslate;

/// <summary>
/// Excel 离线审校双向往返对话框（CADTRANSLATEEXPORT / CADTRANSLATEIMPORT）：
/// 既可提取导出待译/AI初译 .xlsx 交由专职译员审改，也可将审改后的 .xlsx 一键精准回填至当前图纸并沉淀至翻译记忆库。
/// </summary>
public sealed class ExcelRoundtripWindow : Window
{
    private readonly Document _document;
    private readonly RadioButton _scopeAllRadio = new();
    private readonly RadioButton _scopeSelectionRadio = new();
    private readonly RadioButton _modeOfflineOnlyRadio = new();
    private readonly RadioButton _modeAiPrefillRadio = new();
    private readonly CheckBox _skipConflictCheck = new();
    private readonly TextBlock _statusText = new();
    private readonly Border _statusPanel = new();
    private readonly Button _exportBtn;
    private readonly Button _importBtn;
    private CancellationTokenSource? _cts;

    private ExcelRoundtripWindow(Document document, bool focusImport)
    {
        _document = document;
        Title = $"Excel 离线审校双向往返 - {AppVersionInfo.ProductName}";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UiTheme.ApplyWindow(this);

        _exportBtn = UiTheme.Button("导出审校 Excel...", (_, _) => _ = RunExportAsync(), ButtonKind.Primary, 142);
        _importBtn = UiTheme.Button("导入 Excel 回填图纸...", (_, _) => RunImport(), focusImport ? ButtonKind.Primary : ButtonKind.Secondary, 166);
        if (focusImport)
        {
            _exportBtn = UiTheme.Button("导出审校 Excel...", (_, _) => _ = RunExportAsync(), ButtonKind.Secondary, 142);
        }

        Content = BuildContent();
        Closed += (_, _) => { try { _cts?.Cancel(); _cts?.Dispose(); } catch { } };
    }

    public static void ShowDialogWindow(Document document, bool focusImport = false)
    {
        var win = new ExcelRoundtripWindow(document, focusImport);
        _ = new WindowInteropHelper(win) { Owner = Autodesk.Windows.ComponentManager.ApplicationWindow };
        win.ShowDialog();
    }

    private UIElement BuildContent()
    {
        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(UiTheme.Heading("Excel 离线审校双向往返", 19));
        root.Children.Add(UiTheme.Caption("支持将图纸文字连同定位句柄导出为 Excel 供专职译员/外籍工程师批量润色，审改后一键精准写回原图元并沉淀至记忆库。"));
        root.Children.Add(new Border { Height = 12 });

        // 步骤 1：导出审校表
        var exportCard = new StackPanel();
        exportCard.Children.Add(UiTheme.Heading("第一步：导出待译 / AI 初译审校表", 14.5));
        exportCard.Children.Add(new Border { Height = 8 });

        _scopeAllRadio.Content = "提取全图可译文字（含模型空间、各布局、图块定义与原生表格）";
        _scopeAllRadio.GroupName = "RoundtripScope";
        _scopeAllRadio.IsChecked = true;
        _scopeAllRadio.Margin = new Thickness(0, 2, 0, 5);

        _scopeSelectionRadio.Content = "仅提取框选范围文字（点击导出后在图纸中框选）";
        _scopeSelectionRadio.GroupName = "RoundtripScope";
        _scopeSelectionRadio.Margin = new Thickness(0, 0, 0, 10);

        _modeAiPrefillRadio.Content = "先调用记忆库 + 大模型生成初译稿再导出（推荐：方便译员直接审改润色）";
        _modeAiPrefillRadio.GroupName = "RoundtripMode";
        _modeAiPrefillRadio.IsChecked = true;
        _modeAiPrefillRadio.Margin = new Thickness(0, 2, 0, 5);

        _modeOfflineOnlyRadio.Content = "纯离线快速提取（仅自动填入记忆库与词库命中项，其余留空由人工翻译）";
        _modeOfflineOnlyRadio.GroupName = "RoundtripMode";
        _modeOfflineOnlyRadio.Margin = new Thickness(0, 0, 0, 12);

        exportCard.Children.Add(_scopeAllRadio);
        exportCard.Children.Add(_scopeSelectionRadio);
        exportCard.Children.Add(new Border { Height = 1, Background = UiTheme.Border, Margin = new Thickness(0, 2, 0, 8) });
        exportCard.Children.Add(_modeAiPrefillRadio);
        exportCard.Children.Add(_modeOfflineOnlyRadio);
        _exportBtn.HorizontalAlignment = HorizontalAlignment.Left;
        exportCard.Children.Add(_exportBtn);

        root.Children.Add(UiTheme.Card(exportCard, new Thickness(14)));
        root.Children.Add(new Border { Height = 10 });

        // 步骤 2：导入回填
        var importCard = new StackPanel();
        importCard.Children.Add(UiTheme.Heading("第二步：导入审改后的 Excel 一键回填 DWG", 14.5));
        importCard.Children.Add(new TextBlock
        {
            Text = "在 Excel 中修改“审定译文”列（及可选“字高”列）保存后点击下方导入，单次事务精准写回（支持一次 UNDO 撤回，即使 Excel 未关闭也可直接读取）。",
            Foreground = UiTheme.TextSecondary,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8)
        });

        _skipConflictCheck.Content = "安全保护：若导出后图纸原文已被其他人改动，自动跳过冲突条目";
        _skipConflictCheck.IsChecked = true;
        _skipConflictCheck.Margin = new Thickness(0, 0, 0, 10);
        importCard.Children.Add(_skipConflictCheck);
        _importBtn.HorizontalAlignment = HorizontalAlignment.Left;
        importCard.Children.Add(_importBtn);

        root.Children.Add(UiTheme.Card(importCard, new Thickness(14)));
        root.Children.Add(new Border { Height = 10 });

        _statusText.FontSize = 12;
        _statusText.TextWrapping = TextWrapping.Wrap;
        _statusPanel.CornerRadius = new CornerRadius(6);
        _statusPanel.BorderBrush = UiTheme.Border;
        _statusPanel.BorderThickness = new Thickness(1);
        _statusPanel.Padding = new Thickness(10, 7, 10, 7);
        _statusPanel.Child = _statusText;
        SetStatus("就绪：可先导出审校表，或直接导入已审校完成的 .xlsx 文件。", StatusKind.Neutral);
        root.Children.Add(_statusPanel);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = UiTheme.Button("关闭", (_, _) => Close(), ButtonKind.Secondary, 82);
        closeBtn.IsCancel = true;
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        root.Children.Add(footer);

        return root;
    }

    private async Task RunExportAsync()
    {
        var settings = AppSettings.Load();
        if (_modeAiPrefillRadio.IsChecked == true)
        {
            try
            {
                ProviderValidation.ValidateAndGetApiKey(settings);
            }
            catch (Exception ex)
            {
                SetStatus(ex.Message + "（也可切换为“纯离线快速提取”无需配置接口直接导出）", StatusKind.Warning);
                return;
            }
        }

        IReadOnlyCollection<ObjectId>? selectedIds = null;
        if (_scopeSelectionRadio.IsChecked == true)
        {
            Hide();
            try
            {
                var res = _document.Editor.GetSelection();
                if (res.Status != PromptStatus.OK || res.Value is null || res.Value.Count == 0)
                {
                    Show();
                    Activate();
                    SetStatus("已取消框选。", StatusKind.Warning);
                    return;
                }
                selectedIds = res.Value.GetObjectIds();
            }
            finally
            {
                Show();
                Activate();
            }
        }

        List<RoundtripExportRow> rows;
        try
        {
            using (_document.LockDocument())
            {
                rows = ExcelRoundtripService.CollectFromDatabase(_document.Database, selectedIds, settings);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"提取图纸文字失败：{ex.Message}", StatusKind.Error);
            return;
        }

        if (rows.Count == 0)
        {
            SetStatus("所选范围内没有检测到需要翻译的文字。", StatusKind.Warning);
            return;
        }

        var dwgName = Path.GetFileNameWithoutExtension(_document.Name);
        if (string.IsNullOrWhiteSpace(dwgName)) dwgName = "Drawing";
        var saveDlg = new SaveFileDialog
        {
            Title = "导出 CAD 离线审校表",
            FileName = $"{dwgName}-译文审校表-{DateTime.Now:yyyyMMdd-HHmm}.xlsx",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx"
        };
        if (saveDlg.ShowDialog(this) != true) return;

        _exportBtn.IsEnabled = false;
        _importBtn.IsEnabled = false;
        _cts = new CancellationTokenSource();

        try
        {
            if (_modeAiPrefillRadio.IsChecked == true)
            {
                SetStatus($"已提取 {rows.Count} 条待译项，正在调用大模型预填初译稿...", StatusKind.Info);
                rows = await ExcelRoundtripService.PopulateAiDraftTranslationsAsync(
                    rows,
                    settings,
                    (done, total) => Dispatcher.BeginInvoke(new Action(() =>
                        SetStatus($"正在生成初译稿：批次 {done}/{total}（共 {rows.Count} 项）...", StatusKind.Info))),
                    _cts.Token);
            }

            ExcelRoundtripService.WriteExportWorkbook(saveDlg.FileName, rows);
            SetStatus($"导出完成！共写入 {rows.Count} 条记录至：{saveDlg.FileName}", StatusKind.Success);
        }
        catch (OperationCanceledException)
        {
            SetStatus("导出任务已取消。", StatusKind.Warning);
        }
        catch (Exception ex)
        {
            SetStatus($"导出失败：{ex.Message}", StatusKind.Error);
        }
        finally
        {
            _exportBtn.IsEnabled = true;
            _importBtn.IsEnabled = true;
        }
    }

    private void RunImport()
    {
        var openDlg = new OpenFileDialog
        {
            Title = "选择审改后的 Excel 文件回填图纸",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|所有文件 (*.*)|*.*"
        };
        if (openDlg.ShowDialog(this) != true) return;

        try
        {
            var settings = AppSettings.Load();
            var summary = ExcelRoundtripService.ImportWorkbookToDocument(
                _document,
                openDlg.FileName,
                settings,
                skipSourceChangedConflicts: _skipConflictCheck.IsChecked == true);

            var msg = $"回填完成！成功写入图纸 {summary.AppliedCount} 项（已同步标记为“人工审定”存入翻译记忆库），跳过未改动/空白 {summary.SkippedUnchangedOrEmpty} 项" +
                      (summary.SkippedConflictCount > 0 ? $"，跳过原文已变动冲突 {summary.SkippedConflictCount} 项" : string.Empty) +
                      (summary.MissingEntityCount > 0 ? $"，未找到图元 {summary.MissingEntityCount} 项" : string.Empty) + "。支持一次 UNDO 撤回。";
            SetStatus(msg, summary.AppliedCount > 0 ? StatusKind.Success : StatusKind.Info);
        }
        catch (Exception ex)
        {
            SetStatus($"导入回填失败：{ex.Message}", StatusKind.Error);
        }
    }

    private void SetStatus(string text, StatusKind kind)
    {
        _statusText.Text = text;
        var (fg, bg) = UiTheme.ResolveStatusColors(kind);
        _statusText.Foreground = fg;
        _statusPanel.Background = bg;
    }
}
