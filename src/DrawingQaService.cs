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
    string SampleText);

public sealed record QaScanReport(
    IReadOnlyList<QaUntranslatedItem> UntranslatedItems,
    IReadOnlyList<QaFontStyleIssue> FontIssues,
    int TotalScannedTextCount,
    int TotalStylesChecked);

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
        var styleStats = new Dictionary<ObjectId, StyleUsageTracker>();
        var totalScanned = 0;

        using var tx = database.TransactionManager.StartTransaction();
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
                    ScanTableEntity(table, spaceLabel, layoutName, settings, untranslated, styleStats, ref totalScanned);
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
                    usage.SamplePreview));
            }
        }

        tx.Commit();
        return new QaScanReport(untranslated, fontIssues, totalScanned, totalStyles);
    }

    public static bool LocateUntranslatedItem(Document document, QaUntranslatedItem item, out string message)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他命令，请先按 ESC 结束命令后再定位。";
            return false;
        }

        try
        {
            using (document.LockDocument())
            {
                // 若目标位于特定布局或模型空间，先自动切换当前活动布局标签
                if (!string.IsNullOrWhiteSpace(item.LayoutName))
                {
                    try
                    {
                        if (!string.Equals(LayoutManager.Current.CurrentLayout, item.LayoutName, StringComparison.OrdinalIgnoreCase))
                        {
                            LayoutManager.Current.CurrentLayout = item.LayoutName!;
                        }
                    }
                    catch { }
                }

                using var tx = document.Database.TransactionManager.StartTransaction();
                // 若是图块定义内部静态文字，则优先缩放高亮图中引用该图块的父级 BlockReference 实例
                var locateHandle = !string.IsNullOrWhiteSpace(item.ParentBlockRefHandle) && item.SpaceOrBlockLabel.StartsWith("块:", StringComparison.Ordinal)
                    ? item.ParentBlockRefHandle!
                    : item.Handle;

                if (!TryResolveHandle(document.Database, locateHandle, out var targetId) || targetId.IsErased)
                {
                    message = $"未在当前图纸中找到句柄 {locateHandle} 对应的对象。";
                    return false;
                }

                Extents3d? extents = null;
                if (tx.GetObject(targetId, OpenMode.ForRead, false) is Entity ent)
                {
                    try { extents = ent.GeometricExtents; } catch { }
                }
                tx.Commit();

                try { document.Editor.SetImpliedSelection(new[] { targetId }); } catch { }
                if (extents.HasValue)
                {
                    ZoomEditorToExtents(document.Editor, extents.Value);
                }
                try { document.Editor.UpdateScreen(); } catch { }

                message = $"已定位至 [{item.SpaceOrBlockLabel}] 句柄 {item.Handle}。";
                return true;
            }
        }
        catch (Exception ex)
        {
            message = $"定位失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }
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

        // 记录该实体关联文字样式使用的字符集
        var styleId = ResolveObjectTextStyleId(tx, id, tx.GetObject(id, OpenMode.ForRead, false));
        if (styleId.IsValid)
        {
            RecordStyleCharacterUsage(styleStats, styleId, snap.SourceContent, snap.IsMText);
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
                ScanTableEntity(childTable, spaceLabel, sampleRefInfo.LayoutName, settings, untranslated, styleStats, ref totalScanned);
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
                totalScanned++;

                var styleId = cell.TextStyleId ?? ObjectId.Null;
                if (styleId.IsValid)
                {
                    RecordStyleCharacterUsage(styleStats, styleId, raw, isMText: true);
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
                DBText dt => dt.TextStyleId,
                MText mt => mt.TextStyleId,
                MLeader ml => ml.TextStyleId,
                Dimension dim => dim.DimensionStyle.IsValid && tx.GetObject(dim.DimensionStyle, OpenMode.ForRead, false) is DimStyleTableRecord dstr
                    ? dstr.Dimtxsty
                    : ObjectId.Null,
                _ => ObjectId.Null
            };
        }
        catch
        {
            return ObjectId.Null;
        }
    }

    private static void RecordStyleCharacterUsage(
        Dictionary<ObjectId, StyleUsageTracker> map,
        ObjectId styleId,
        string rawText,
        bool isMText)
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
            if (string.IsNullOrEmpty(tracker.SamplePreview))
            {
                tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
            }
        }

        if (!tracker.HasCyrillic && CadTextFilter.ContainsCyrillic(plain))
        {
            tracker.HasCyrillic = true;
            if (string.IsNullOrEmpty(tracker.SamplePreview))
            {
                tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
            }
        }

        if (string.IsNullOrEmpty(tracker.SamplePreview))
        {
            tracker.SamplePreview = TruncatePreview(plain.Replace("\n", " "), 40);
        }
    }

    private static bool IsShxMissingOnHost(Database database, string? fontFileName)
    {
        if (string.IsNullOrWhiteSpace(fontFileName))
        {
            return false;
        }

        var trimmed = fontFileName!.Trim();
        if (!trimmed.EndsWith(".shx", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var found = HostApplicationServices.Current.FindFile(trimmed, database, FindFileHint.FontFile);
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

    private static void ZoomEditorToExtents(Autodesk.AutoCAD.EditorInput.Editor editor, Extents3d extents)
    {
        using var view = editor.GetCurrentView();
        var wcsToDcs = Matrix3d.PlaneToWorld(view.ViewDirection)
            .PreMultiplyBy(Matrix3d.Displacement(view.Target - Point3d.Origin))
            .PreMultiplyBy(Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target))
            .Inverse();

        var dcsExt = extents;
        dcsExt.TransformBy(wcsToDcs);
        var width = Math.Max(1.0, dcsExt.MaxPoint.X - dcsExt.MinPoint.X);
        var height = Math.Max(1.0, dcsExt.MaxPoint.Y - dcsExt.MinPoint.Y);
        view.CenterPoint = new Point2d(
            (dcsExt.MinPoint.X + dcsExt.MaxPoint.X) * 0.5,
            (dcsExt.MinPoint.Y + dcsExt.MaxPoint.Y) * 0.5);
        view.Width = Math.Max(1.0, Math.Max(width * 3.0, height * 8.0));
        view.Height = Math.Max(1.0, Math.Max(height * 6.0, width * 0.6));
        editor.SetCurrentView(view);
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
    }
}
