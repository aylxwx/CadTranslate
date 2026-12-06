using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;

namespace CadTranslate;

public sealed record QaUntranslatedItem(
    string Token,
    string Handle,
    string? ParentBlockRefHandle,
    string SpaceOrBlockLabel,
    string? LayoutName,
    string Layer,
    string ObjectType,
    bool IsTableCell,
    int TableRow,
    int TableColumn,
    bool IsMText,
    bool SupportsMultiLine,
    string RawText,
    string DisplayPreview);

public sealed record QaFontStyleIssue(
    string StyleName,
    string StyleHandle,
    string CurrentFontSummary,
    int ReferencedEntityCount,
    bool HasCjkText,
    bool HasCyrillicText,
    string Severity,
    string RiskCode,
    string Reason,
    string RecommendedTypeFace,
    string SampleText,
    string? SampleEntityHandle = null,
    string? SampleLayoutName = null);

public sealed record QaScanReport(
    IReadOnlyList<QaUntranslatedItem> UntranslatedItems,
    IReadOnlyList<QaFontStyleIssue> FontIssues,
    int TotalScannedTextCount,
    int TotalStylesChecked,
    IReadOnlyList<QaOverlapFinding>? OverlapIssues = null)
{
    public IReadOnlyList<QaOverlapFinding> SafeOverlapIssues => OverlapIssues ?? Array.Empty<QaOverlapFinding>();
}

/// <summary>
/// 出图前质检雷达服务（兼容 AutoCAD 2018–2026）：
/// 1. 扫描模型空间、全部图纸空间布局（PaperSpace Layouts）、图块定义及原生表格中的漏译残留，支持跨空间自动切换布局并缩放定位、直接内联手改或一键批量补译；
/// 2. 扫描 TextStyleTable 实际引用的字符集与字体文件，一键将存在 ??? 乱码风险的样式修复为跨平台安全 TrueType 字体。
/// </summary>
public static class DrawingQaService
{
    public static QaScanReport ScanDatabase(Database database, AppSettings settings)
    {
        var untranslated = new List<QaUntranslatedItem>();
        var fontIssues = new List<QaFontStyleIssue>();
        var overlapCandidates = new List<QaTextBox2D>();
        var styleStats = new Dictionary<ObjectId, StyleUsageTracker>();
        var totalScanned = 0;

        using var tx = database.TransactionManager.StartTransaction();
        var hiddenLayers = CollectHiddenOrFrozenLayers(tx, database);
        var blockTable = (BlockTable)tx.GetObject(database.BlockTableId, OpenMode.ForRead);

        // 先建立块定义 -> 示例父级引用与所属空间映射，便于穿透块内文字定位时跳转到某个图块实例
        var blockSampleRefMap = BuildBlockSampleRefMap(tx, database, blockTable);

        // 1. 扫描模型空间与全部图纸空间布局
        var spacesToScan = CollectModelAndPaperSpaces(tx, database, blockTable);
        var visitedBlockDefs = new HashSet<ObjectId>();

        foreach (var (spaceId, spaceLabel, layoutName) in spacesToScan)
        {
            if (tx.GetObject(spaceId, OpenMode.ForRead, false) is not BlockTableRecord spaceBtr)
            {
                continue;
            }

            var spaceKey = spaceId.Handle.ToString();
            foreach (ObjectId entId in spaceBtr)
            {
                if (!entId.IsValid || entId.IsErased) continue;
                var ent = tx.GetObject(entId, OpenMode.ForRead, false) as Entity;
                if (ent is null) continue;

                // 跳过 *_SRC 原文备份层（避免双语分图层模式下把故意保留的原文层报成漏译）
                if (BilingualLayerNaming.IsSourceTextLayer(ent.Layer))
                {
                    continue;
                }

                if (ent is Table table)
                {
                    ScanTableEntity(tx, table, spaceLabel, layoutName, settings, untranslated, styleStats, ref totalScanned);
                    continue;
                }

                if (ent is BlockReference blockRef)
                {
                    // 扫描块属性
                    foreach (ObjectId attId in blockRef.AttributeCollection)
                    {
                        if (!attId.IsValid || attId.IsErased) continue;
                        ScanSingleTextObject(tx, attId, spaceLabel, layoutName, parentBlockRefHandle: blockRef.Handle.ToString(), ownerBlockName: null, settings, untranslated, styleStats, ref totalScanned);
                    }

                    // 扫描可穿透图块定义（每个块定义全局只扫一次）
                    if (settings.Translation.PenetrateBlockDefinitions)
                    {
                        ScanBlockDefinitionRecursive(
                            tx,
                            blockRef.DynamicBlockTableRecord.IsValid ? blockRef.DynamicBlockTableRecord : blockRef.BlockTableRecord,
                            depth: 1,
                            visitedBlockDefs,
                            blockSampleRefMap,
                            settings,
                            untranslated,
                            styleStats,
                            ref totalScanned);
                    }

                    continue;
                }

                ScanSingleTextObject(tx, entId, spaceLabel, layoutName, parentBlockRefHandle: null, ownerBlockName: null, settings, untranslated, styleStats, ref totalScanned);

                // 收集可见图面文字实体包围盒用于视觉压盖碰撞检测
                if (!hiddenLayers.Contains(ent.Layer ?? "0") && ent is DBText or MText or MLeader)
                {
                    TryCollectOverlapBox(tx, ent, spaceKey, spaceLabel, layoutName, overlapCandidates);
                }
            }
        }

        // 2. 扫描文字样式表并结合实际字符集检测 ??? 乱码风险
        var styleTable = (TextStyleTable)tx.GetObject(database.TextStyleTableId, OpenMode.ForRead);
        var totalStyles = 0;

        foreach (ObjectId styleId in styleTable)
        {
            if (!styleId.IsValid || styleId.IsErased) continue;
            if (tx.GetObject(styleId, OpenMode.ForRead, false) is not TextStyleTableRecord styleRec) continue;
            if (styleRec.IsShapeFile) continue; // 形文件（线型符号）不是文字样式

            totalStyles++;
            styleStats.TryGetValue(styleId, out var usage);
            if (usage is null || usage.Count == 0)
            {
                // 未被任何可见文字引用的空闲样式不产生误报干扰
                continue;
            }

            var fileName = styleRec.FileName ?? string.Empty;
            var bigFont = styleRec.BigFontFileName ?? string.Empty;
            var typeFace = string.Empty;
            try
            {
                typeFace = styleRec.Font.TypeFace ?? string.Empty;
            }
            catch { }

            var primaryMissing = IsShxMissingOnHost(database, fileName);
            var bigMissing = IsShxMissingOnHost(database, bigFont);

            var risk = DrawingQaAnalyzer.AnalyzeFontStyleRisk(
                fileName,
                bigFont,
                typeFace,
                usage.HasCjk,
                usage.HasCyrillic,
                primaryMissing,
                bigMissing);

            if (risk is not null)
            {
                var summary = !string.IsNullOrWhiteSpace(typeFace)
                    ? $"TTF: {typeFace}"
                    : !string.IsNullOrWhiteSpace(bigFont)
                        ? $"SHX: { EmptyFallback(fileName, "txt.shx") } + 大字体: {bigFont}"
                        : $"SHX: { EmptyFallback(fileName, "txt.shx") }（无大字体）";

                fontIssues.Add(new QaFontStyleIssue(
                    styleRec.Name ?? "Unnamed",
                    styleRec.Handle.ToString(),
                    summary,
                    usage.Count,
                    usage.HasCjk,
                    usage.HasCyrillic,
                    risk.Severity,
                    risk.RiskCode,
                    risk.Reason,
                    risk.RecommendedTypeFace,
                    usage.SamplePreview,
                    usage.SampleEntityHandle,
                    usage.SampleLayoutName));
            }
        }

        var overlapIssues = DrawingQaAnalyzer.DetectTextOverlaps(overlapCandidates);

        tx.Commit();
        return new QaScanReport(untranslated, fontIssues, totalScanned, totalStyles, overlapIssues);
    }

    public static bool LocateOverlapFinding(Document document, QaOverlapFinding finding, out string message)
    {
        return CadEntityLocator.LocateByHandles(
            document,
            new[] { finding.PrimaryHandle, finding.CollidingHandle },
            $"压盖碰撞 [{finding.PrimaryHandle} ↔ {finding.CollidingHandle}]",
            out message,
            preferredLayoutName: finding.LayoutName);
    }

    /// <summary>
    /// 对检测到的压盖文字执行一键安全避让（单行文字优先缩窄 WidthFactor，多行文字收缩字高或定宽折行；支持 Ctrl+Z 撤销）。
    /// </summary>
    public static bool AutoFixOverlapFinding(Document document, QaOverlapFinding finding, AppSettings settings, out string message)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他命令，请先按 ESC 结束命令后再执行避让。";
            return false;
        }

        try
        {
            var minWf = Math.Max(0.45, Math.Min(0.95, settings.Layout.DbTextMinimumWidthFactorScale));
            var minScale = Math.Max(0.50, Math.Min(0.95, settings.Layout.DbTextMinimumScale));
            string actionDesc;

            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                if (!TryResolveHandle(document.Database, finding.PrimaryHandle, out var id) || id.IsErased)
                {
                    message = $"未找到句柄 {finding.PrimaryHandle} 对应的文字对象。";
                    return false;
                }

                var obj = tx.GetObject(id, OpenMode.ForWrite, false);
                switch (obj)
                {
                    case DBText dt:
                        if (dt.WidthFactor > minWf + 0.04)
                        {
                            dt.WidthFactor = Math.Max(minWf, Math.Round(dt.WidthFactor * 0.78, 3));
                            actionDesc = $"已将单行文字 {finding.PrimaryHandle} 宽度因子缩窄至 {dt.WidthFactor:0.00}";
                        }
                        else
                        {
                            dt.Height = Math.Max(0.1, Math.Round(dt.Height * Math.Max(minScale, 0.85), 3));
                            actionDesc = $"已将单行文字 {finding.PrimaryHandle} 字高调整为 {dt.Height:0.##}";
                        }
                        DesignNoteLayoutService.AdjustDbTextAlignmentSafe(dt, document.Database);
                        dt.RecordGraphicsModified(true);
                        break;

                    case MText mt:
                        var newHeight = Math.Max(0.1, Math.Round(mt.TextHeight * 0.85, 3));
                        mt.TextHeight = newHeight;
                        if (mt.Width > 0.01)
                        {
                            mt.Width = Math.Round(mt.Width * 0.88, 3);
                        }
                        mt.RecordGraphicsModified(true);
                        actionDesc = $"已将多行文字 {finding.PrimaryHandle} 字高缩至 {newHeight:0.##}";
                        break;

                    case MLeader ml when ml.ContentType == ContentType.MTextContent:
                        using (var lmt = ml.MText)
                        {
                            if (lmt is null)
                            {
                                message = $"多重引线 {finding.PrimaryHandle} 不包含可调整 MText 内容。";
                                return false;
                            }
                            lmt.TextHeight = Math.Max(0.1, Math.Round(lmt.TextHeight * 0.85, 3));
                            ml.MText = lmt;
                            actionDesc = $"已将多重引线 {finding.PrimaryHandle} 字高缩至 {lmt.TextHeight:0.##}";
                        }
                        ml.RecordGraphicsModified(true);
                        break;

                    default:
                        message = $"对象 {finding.PrimaryHandle} 不支持自动缩宽避让，请点击“定位”后手动微调位置。";
                        return false;
                }

                tx.Commit();
            }

            try { document.Editor.Regen(); } catch { }
            message = actionDesc + "（支持 UNDO 撤回）。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"避让调整失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }
    }

    public static bool LocateUntranslatedItem(Document document, QaUntranslatedItem item, out string message)
    {
        var locateHandle = !string.IsNullOrWhiteSpace(item.ParentBlockRefHandle) && item.SpaceOrBlockLabel.StartsWith("块:", StringComparison.Ordinal)
            ? item.ParentBlockRefHandle!
            : item.Handle;
        return CadEntityLocator.LocateByHandles(
            document,
            new[] { locateHandle },
            $"[{item.SpaceOrBlockLabel}] 句柄 {item.Handle}",
            out message,
            preferredLayoutName: item.LayoutName);
    }

    public static bool LocateFontStyleSample(Document document, QaFontStyleIssue issue, out string message)
    {
        if (string.IsNullOrWhiteSpace(issue.SampleEntityHandle))
        {
            message = $"文字样式 [{issue.StyleName}] 未记录到可定位的样例图元句柄。";
            return false;
        }

        return CadEntityLocator.LocateByHandles(
            document,
            new[] { issue.SampleEntityHandle! },
            $"样式 [{issue.StyleName}] 样例图元 {issue.SampleEntityHandle}",
            out message,
            preferredLayoutName: issue.SampleLayoutName);
    }

    public static bool ApplyManualTextFix(Document document, QaUntranslatedItem item, string newDisplayText, AppSettings settings, out string message)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他命令，请先按 ESC 结束命令后再修改。";
            return false;
        }

        var cadText = TranslationHistoryService.ConvertDisplayToCadText(newDisplayText, item.SupportsMultiLine);
        if (item.IsMText && !MTextFormatProtector.HasBalancedBraces(cadText))
        {
            message = "多行文字花括号 { } 不配对，请检查后再保存。";
            return false;
        }

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                if (!TryResolveHandle(document.Database, item.Handle, out var objId) || objId.IsErased)
                {
                    message = $"对象 {item.Handle} 已不存在。";
                    return false;
                }

                if (item.IsTableCell)
                {
                    if (tx.GetObject(objId, OpenMode.ForWrite, false) is not Table table ||
                        item.TableRow < 0 || item.TableRow >= table.Rows.Count ||
                        item.TableColumn < 0 || item.TableColumn >= table.Columns.Count)
                    {
                        message = "目标表格或单元格已失效。";
                        return false;
                    }

                    table.Cells[item.TableRow, item.TableColumn].TextString = cadText;
                    table.GenerateLayout();
                    table.RecordGraphicsModified(true);
                }
                else
                {
                    var liveSnap = CadTextAccess.Read(tx, objId);
                    if (liveSnap is null)
                    {
                        message = "目标文字对象不可读。";
                        return false;
                    }
                    CadTextAccess.Write(tx, document.Database, liveSnap, cadText, settings.Layout);
                }

                if (!string.IsNullOrWhiteSpace(item.ParentBlockRefHandle) &&
                    TryResolveHandle(document.Database, item.ParentBlockRefHandle!, out var parentRefId) &&
                    !parentRefId.IsErased &&
                    tx.GetObject(parentRefId, OpenMode.ForWrite, false) is BlockReference br)
                {
                    br.RecordGraphicsModified(true);
                }

                tx.Commit();
            }

            try
            {
                if (settings.Translation.UseTranslationMemory)
                {
                    var plainSrc = MTextFormatProtector.StripForAnalysis(item.RawText, item.IsMText);
                    TranslationMemoryService.Default.RecordBatch(
                        new[] { (plainSrc, cadText) },
                        settings.Provider.SourceLanguage,
                        settings.Provider.TargetLanguage,
                        settings.Translation.DrawingStandard,
                        settings.Translation.Discipline,
                        isVerified: true,
                        projectTag: Path.GetFileNameWithoutExtension(document.Name));
                }
            }
            catch { }

            try { document.Editor.Regen(); } catch { }
            message = $"已写回对象 {item.Handle} 并沉淀至人工确认记忆库。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"写回失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }
    }

    /// <summary>
    /// 在指定 Database（当前活动文档或后台批处理 Side Database）中一键将风险文字样式切换为跨平台安全 TrueType 字体。
    /// </summary>
    public static int FixFontStylesInDatabase(
        Database database,
        IReadOnlyCollection<(string StyleName, string TargetTypeFace)> fixes)
    {
        if (fixes.Count == 0) return 0;
        var fixedCount = 0;

        using var tx = database.TransactionManager.StartTransaction();
        var styleTable = (TextStyleTable)tx.GetObject(database.TextStyleTableId, OpenMode.ForRead);

        foreach (var (styleName, targetTypeFace) in fixes)
        {
            if (string.IsNullOrWhiteSpace(styleName) || !styleTable.Has(styleName))
            {
                continue;
            }

            var styleId = styleTable[styleName];
            if (tx.GetObject(styleId, OpenMode.ForWrite, false) is not TextStyleTableRecord rec)
            {
                continue;
            }

            var safeFace = string.IsNullOrWhiteSpace(targetTypeFace) ? "Microsoft YaHei" : targetTypeFace.Trim();
            try { rec.BigFontFileName = string.Empty; } catch { }
            rec.Font = new FontDescriptor(safeFace, false, false, 0, 0);
            fixedCount++;
        }

        tx.Commit();
        return fixedCount;
    }

    public static void ExportQaReportToExcel(string filePath, string drawingName, QaScanReport report)
    {
        var headers = new[]
        {
            "类别",
            "严重度",
            "空间/样式名",
            "图层/当前字体",
            "对象类型/引用数",
            "句柄",
            "内容预览 / 样例",
            "诊断原因与处理建议"
        };
        var widths = new double[] { 14, 10, 20, 24, 16, 14, 42, 54 };
        var rows = new List<string[]>();

        foreach (var item in report.UntranslatedItems)
        {
            rows.Add(new[]
            {
                "漏译残留",
                "待补译",
                item.SpaceOrBlockLabel,
                item.Layer,
                item.ObjectType,
                item.Handle,
                item.DisplayPreview,
                "检测到未翻译源语言字符，可在质检面板定位或勾选一键补译"
            });
        }

        foreach (var font in report.FontIssues)
        {
            rows.Add(new[]
            {
                "字体乱码风险",
                font.Severity,
                font.StyleName,
                font.CurrentFontSummary,
                $"{font.ReferencedEntityCount} 处文字引用",
                font.StyleHandle,
                font.SampleText,
                $"{font.Reason}（建议一键修复为 {font.RecommendedTypeFace}）"
            });
        }

        foreach (var ov in report.SafeOverlapIssues)
        {
            rows.Add(new[]
            {
                "文字压盖碰撞",
                ov.Severity,
                ov.SpaceLabel,
                ov.Layer,
                $"{ov.ObjectType} (重叠 {ov.OverlapPercentText})",
                $"{ov.PrimaryHandle} / {ov.CollidingHandle}",
                $"{ov.PrimaryPreview} ↔ {ov.CollidingPreview}",
                ov.Suggestion
            });
        }

        ExcelXlsxExporter.ExportTable(
            filePath,
            $"质检_{drawingName}",
            headers,
            widths,
            rows,
            centeredColumns: new HashSet<int> { 0, 1, 5 });
    }

    private static void ScanSingleTextObject(
        Transaction tx,
        ObjectId id,
        string spaceLabel,
        string? layoutName,
        string? parentBlockRefHandle,
        string? ownerBlockName,
        AppSettings settings,
        List<QaUntranslatedItem> untranslated,
        Dictionary<ObjectId, StyleUsageTracker> styleStats,
        ref int totalScanned)
    {
        var snap = CadTextAccess.Read(tx, id, ownerBlockName);
        if (snap is null || string.IsNullOrWhiteSpace(snap.SourceContent))
        {
            return;
        }

        if (BilingualLayerNaming.IsSourceTextLayer(snap.Layer))
        {
            return;
        }

        totalScanned++;

        // 记录该实体关联文字样式使用的字符集与样例定位句柄
        var styleId = ResolveObjectTextStyleId(tx, id, tx.GetObject(id, OpenMode.ForRead, false));
        if (styleId.IsValid)
        {
            var sampleHandle = !string.IsNullOrWhiteSpace(parentBlockRefHandle) && spaceLabel.StartsWith("块:", StringComparison.Ordinal)
                ? parentBlockRefHandle!
                : snap.Handle;
            RecordStyleCharacterUsage(styleStats, styleId, snap.SourceContent, snap.IsMText, sampleHandle, layoutName);
        }

        if (DrawingQaAnalyzer.HasResidualSourceLanguage(
                snap.SourceContent,
                snap.IsMText,
                settings.Provider.SourceLanguage,
                settings.Provider.TargetLanguage,
                settings.Translation.OutputMode,
                settings.Translation.SkipNonTranslatableCodes,
                settings.Translation.ProtectedKeywords,
                ownerBlockName))
        {
            var preview = TranslationHistoryService.FormatForDisplay(snap.SourceContent, snap.IsMText);
            untranslated.Add(new QaUntranslatedItem(
                $"E:{snap.Handle}",
                snap.Handle,
                parentBlockRefHandle,
                spaceLabel,
                layoutName,
                snap.Layer,
                snap.DisplayObjectType,
                IsTableCell: false,
                TableRow: -1,
                TableColumn: -1,
                snap.IsMText,
                snap.SupportsMultiLine,
                snap.SourceContent,
                TruncatePreview(preview, 120)));
        }
    }

    private static void ScanBlockDefinitionRecursive(
        Transaction tx,
        ObjectId btrId,
        int depth,
        HashSet<ObjectId> visitedBlockDefs,
        Dictionary<ObjectId, (string SampleRefHandle, string? LayoutName)> blockSampleRefMap,
        AppSettings settings,
        List<QaUntranslatedItem> untranslated,
        Dictionary<ObjectId, StyleUsageTracker> styleStats,
        ref int totalScanned)
    {
        if (depth > 3 || !btrId.IsValid || btrId.IsErased || !visitedBlockDefs.Add(btrId))
        {
            return;
        }

        if (tx.GetObject(btrId, OpenMode.ForRead, false) is not BlockTableRecord btr)
        {
            return;
        }

        if (btr.IsLayout || btr.IsAnonymous || btr.IsFromExternalReference || btr.IsFromOverlayReference)
        {
            return;
        }

        var blockName = btr.Name ?? string.Empty;
        if (blockName.StartsWith("*", StringComparison.Ordinal) ||
            CadTextFilter.MatchesProtectedKeywords(string.Empty, blockName, settings.Translation.ProtectedKeywords))
        {
            return;
        }

        blockSampleRefMap.TryGetValue(btrId, out var sampleRefInfo);
        var spaceLabel = $"块:{blockName}";

        foreach (ObjectId childId in btr)
        {
            if (!childId.IsValid || childId.IsErased) continue;
            var childObj = tx.GetObject(childId, OpenMode.ForRead, false);
            if (childObj is Table childTable)
            {
                ScanTableEntity(tx, childTable, spaceLabel, sampleRefInfo.LayoutName, settings, untranslated, styleStats, ref totalScanned);
            }
            else if (childObj is BlockReference nestedRef)
            {
                ScanBlockDefinitionRecursive(
                    tx,
                    nestedRef.DynamicBlockTableRecord.IsValid ? nestedRef.DynamicBlockTableRecord : nestedRef.BlockTableRecord,
                    depth + 1,
                    visitedBlockDefs,
                    blockSampleRefMap,
                    settings,
                    untranslated,
                    styleStats,
                    ref totalScanned);
            }
            else if (childObj is DBText or MText or MLeader)
            {
                ScanSingleTextObject(
                    tx,
                    childId,
                    spaceLabel,
                    sampleRefInfo.LayoutName,
                    sampleRefInfo.SampleRefHandle,
                    blockName,
                    settings,
                    untranslated,
                    styleStats,
                    ref totalScanned);
            }
        }
    }

    private static void ScanTableEntity(
        Transaction tx,
        Table table,
        string spaceLabel,
        string? layoutName,
        AppSettings settings,
        List<QaUntranslatedItem> untranslated,
        Dictionary<ObjectId, StyleUsageTracker> styleStats,
        ref int totalScanned)
    {
        var visitedMerged = new HashSet<string>(StringComparer.Ordinal);
        var tableHandle = table.Handle.ToString();
        var layer = table.Layer ?? "0";
        TableStyle? tableStyle = null;
        try
        {
            if (table.TableStyle.IsValid)
            {
                tableStyle = tx.GetObject(table.TableStyle, OpenMode.ForRead, false) as TableStyle;
            }
        }
        catch { }

        for (var r = 0; r < table.Rows.Count; r++)
        {
            for (var c = 0; c < table.Columns.Count; c++)
            {
                var cell = table.Cells[r, c];
                if (cell.IsMerged == true)
                {
                    var range = cell.GetMergeRange();
                    if (range is not null && (range.TopRow != r || range.LeftColumn != c || !visitedMerged.Add($"{range.TopRow}:{range.LeftColumn}")))
                    {
                        continue;
                    }
                }

                var raw = cell.TextString ?? string.Empty;
                if (string.IsNullOrWhiteSpace(raw)) continue;

                // 跳过公式、只读、数据链接、动态字段或含不支持格式码的单元格，避免补译误报与死循环
                var hasFormula = cell.Contents is not null && cell.Contents.Any(x => x.HasFormula);
                if (hasFormula ||
                    cell.IsContentEditable == false ||
                    cell.IsLinked == true ||
                    !cell.FieldId.IsNull ||
                    RuntimeCompatibility.Contains(raw, "%<", StringComparison.Ordinal) ||
                    MTextFormatProtector.HasUnsupportedSyntax(raw))
                {
                    continue;
                }

                totalScanned++;

                var styleId = cell.TextStyleId ?? ObjectId.Null;
                if (!styleId.IsValid && tableStyle is not null)
                {
                    try
                    {
                        var styleName = cell.Style;
                        styleId = !string.IsNullOrWhiteSpace(styleName)
                            ? tableStyle.TextStyle(styleName)
                            : tableStyle.TextStyle(r == 0 ? RowType.TitleRow : RowType.DataRow);
                    }
                    catch { }
                }
                if (styleId.IsValid)
                {
                    RecordStyleCharacterUsage(styleStats, styleId, raw, isMText: true, tableHandle, layoutName);
                }

                if (DrawingQaAnalyzer.HasResidualSourceLanguage(
                        raw,
                        isMText: true,
                        settings.Provider.SourceLanguage,
                        settings.Provider.TargetLanguage,
                        settings.Translation.OutputMode,
                        settings.Translation.SkipNonTranslatableCodes,
                        settings.Translation.ProtectedKeywords,
                        ownerBlockName: null))
                {
                    var preview = TranslationHistoryService.FormatForDisplay(raw, true);
                    untranslated.Add(new QaUntranslatedItem(
                        $"T:{tableHandle}:{r}:{c}",
                        tableHandle,
                        ParentBlockRefHandle: null,
                        spaceLabel,
                        layoutName,
                        layer,
                        $"Table [R{r + 1},C{c + 1}]",
                        IsTableCell: true,
                        TableRow: r,
                        TableColumn: c,
                        IsMText: true,
                        SupportsMultiLine: true,
                        raw,
                        TruncatePreview(preview, 120)));
                }
            }
        }
    }

    internal static List<(ObjectId SpaceId, string DisplayLabel, string? LayoutName)> CollectModelAndPaperSpaces(
        Transaction tx,
        Database database,
        BlockTable blockTable)
    {
        var list = new List<(ObjectId, string, string?)>();
        var modelId = blockTable[BlockTableRecord.ModelSpace];
        list.Add((modelId, "模型空间", "Model"));

        foreach (ObjectId btrId in blockTable)
        {
            if (btrId == modelId || !btrId.IsValid || btrId.IsErased) continue;
            if (tx.GetObject(btrId, OpenMode.ForRead, false) is not BlockTableRecord btr || !btr.IsLayout) continue;

            var layoutName = btr.Name ?? "Layout";
            if (btr.LayoutId.IsValid && tx.GetObject(btr.LayoutId, OpenMode.ForRead, false) is Layout layout &&
                !string.IsNullOrWhiteSpace(layout.LayoutName))
            {
                layoutName = layout.LayoutName;
            }

            if (string.Equals(layoutName, "Model", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add((btrId, $"布局:{layoutName}", layoutName));
        }

        return list;
    }

    private static Dictionary<ObjectId, (string SampleRefHandle, string? LayoutName)> BuildBlockSampleRefMap(
        Transaction tx,
        Database database,
        BlockTable blockTable)
    {
        var map = new Dictionary<ObjectId, (string, string?)>();
        foreach (var (spaceId, _, layoutName) in CollectModelAndPaperSpaces(tx, database, blockTable))
        {
            if (tx.GetObject(spaceId, OpenMode.ForRead, false) is not BlockTableRecord space) continue;
            foreach (ObjectId entId in space)
            {
                if (!entId.IsValid || entId.IsErased) continue;
                if (tx.GetObject(entId, OpenMode.ForRead, false) is not BlockReference br) continue;
                var defId = br.DynamicBlockTableRecord.IsValid ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (defId.IsValid && !map.ContainsKey(defId))
                {
                    map[defId] = (br.Handle.ToString(), layoutName);
                }
            }
        }
        return map;
    }

    private static ObjectId ResolveObjectTextStyleId(Transaction tx, ObjectId id, DBObject? obj)
    {
        try
        {
            return obj switch
            {
                AttributeReference att => att.TextStyleId,
                DBText dt => dt.TextStyleId,
                MText mt => mt.TextStyleId,
                MLeader ml => ml.TextStyleId,
                Dimension dim => ResolveDimensionTextStyleId(tx, dim),
                _ => ObjectId.Null
            };
        }
        catch
        {
            return ObjectId.Null;
        }
    }

    private static ObjectId ResolveDimensionTextStyleId(Transaction tx, Dimension dim)
    {
        try
        {
            // GetDimstyleData() 返回融合了实体级 Dimtxsty 覆盖后的有效样式副本
            using var effStyle = dim.GetDimstyleData();
            if (effStyle is not null && effStyle.Dimtxsty.IsValid)
            {
                return effStyle.Dimtxsty;
            }
        }
        catch { }

        try
        {
            if (dim.DimensionStyle.IsValid && tx.GetObject(dim.DimensionStyle, OpenMode.ForRead, false) is DimStyleTableRecord dstr)
            {
                return dstr.Dimtxsty;
            }
        }
        catch { }

        return ObjectId.Null;
    }

    private static HashSet<string> CollectHiddenOrFrozenLayers(Transaction tx, Database database)
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var lt = (LayerTable)tx.GetObject(database.LayerTableId, OpenMode.ForRead);
            foreach (ObjectId lid in lt)
            {
                if (!lid.IsValid || lid.IsErased) continue;
                if (tx.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord ltr && (ltr.IsOff || ltr.IsFrozen))
                {
                    hidden.Add(ltr.Name);
                }
            }
        }
        catch { }
        return hidden;
    }

    private static void TryCollectOverlapBox(
        Transaction tx,
        Entity ent,
        string spaceKey,
        string spaceLabel,
        string? layoutName,
        List<QaTextBox2D> sink)
    {
        try
        {
            var snap = CadTextAccess.Read(tx, ent.ObjectId);
            if (snap is null || string.IsNullOrWhiteSpace(snap.SourceContent)) return;
            var ext = ent.GeometricExtents;
            if (ext.MaxPoint.X <= ext.MinPoint.X + 1e-4 || ext.MaxPoint.Y <= ext.MinPoint.Y + 1e-4) return;

            var preview = TruncatePreview(MTextFormatProtector.StripForAnalysis(snap.SourceContent, snap.IsMText), 42);
            sink.Add(new QaTextBox2D(
                snap.Handle,
                spaceKey,
                spaceLabel,
                layoutName,
                snap.Layer,
                snap.ObjectType,
                preview,
                ext.MinPoint.X,
                ext.MinPoint.Y,
                ext.MaxPoint.X,
                ext.MaxPoint.Y,
                snap.TextHeight,
                snap.IsMText,
                snap.WidthFactor));
        }
        catch { }
    }

    private static void RecordStyleCharacterUsage(
        Dictionary<ObjectId, StyleUsageTracker> map,
        ObjectId styleId,
        string rawText,
        bool isMText,
        string? sampleEntityHandle,
        string? sampleLayoutName)
    {
        if (!map.TryGetValue(styleId, out var tracker))
        {
            tracker = new StyleUsageTracker();
            map[styleId] = tracker;
        }

        tracker.Count++;
        var plain = MTextFormatProtector.StripForAnalysis(rawText, isMText);
        if (string.IsNullOrWhiteSpace(plain)) return;

        if (!tracker.HasCjk && CadTextFilter.ContainsCjk(plain))
        {
            tracker.HasCjk = true;
            tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
            if (!string.IsNullOrWhiteSpace(sampleEntityHandle))
            {
                tracker.SampleEntityHandle = sampleEntityHandle;
                tracker.SampleLayoutName = sampleLayoutName;
            }
        }

        if (!tracker.HasCyrillic && CadTextFilter.ContainsCyrillic(plain))
        {
            tracker.HasCyrillic = true;
            if (string.IsNullOrEmpty(tracker.SamplePreview))
            {
                tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
            }
            if (string.IsNullOrWhiteSpace(tracker.SampleEntityHandle) && !string.IsNullOrWhiteSpace(sampleEntityHandle))
            {
                tracker.SampleEntityHandle = sampleEntityHandle;
                tracker.SampleLayoutName = sampleLayoutName;
            }
        }

        if (string.IsNullOrEmpty(tracker.SamplePreview))
        {
            tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
        }

        if (string.IsNullOrWhiteSpace(tracker.SampleEntityHandle) && !string.IsNullOrWhiteSpace(sampleEntityHandle))
        {
            tracker.SampleEntityHandle = sampleEntityHandle;
            tracker.SampleLayoutName = sampleLayoutName;
        }
    }

    private static bool IsShxMissingOnHost(Database database, string? fontFileName)
    {
        if (string.IsNullOrWhiteSpace(fontFileName))
        {
            return false;
        }

        var trimmed = fontFileName!.Trim();
        if (trimmed.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // AutoCAD 图纸中大量文字样式省略 .shx 后缀（如 "simplex"、"gbcbig"），自动补全后再查找
        var lookupName = Path.HasExtension(trimmed) ? trimmed : trimmed + ".shx";
        if (!lookupName.EndsWith(".shx", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var found = HostApplicationServices.Current.FindFile(lookupName, database, FindFileHint.FontFile);
            return string.IsNullOrWhiteSpace(found) || !File.Exists(found);
        }
        catch
        {
            return true;
        }
    }

    private static bool TryResolveHandle(Database database, string handleHex, out ObjectId id)
    {
        id = ObjectId.Null;
        try
        {
            var h = new Handle(Convert.ToInt64(handleHex.Trim(), 16));
            return database.TryGetObjectId(h, out id) && id.IsValid;
        }
        catch
        {
            return false;
        }
    }

    private static string EmptyFallback(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string TruncatePreview(string text, int maxLen)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ↵ ").Trim();
        return single.Length <= maxLen ? single : single.Substring(0, maxLen) + "…";
    }

    private sealed class StyleUsageTracker
    {
        public int Count { get; set; }
        public bool HasCjk { get; set; }
        public bool HasCyrillic { get; set; }
        public string SamplePreview { get; set; } = string.Empty;
        public string? SampleEntityHandle { get; set; }
        public string? SampleLayoutName { get; set; }
    }
}
