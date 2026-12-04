using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;

namespace CadTranslate;

public sealed record StyleBaselineTarget(
    ObjectId ObjectId,
    string Handle,
    string Kind, // "entity" | "table-cell"
    int TableRow,
    int TableColumn,
    double BaseHeight,
    double BaseWidthFactor,
    string BaseRawMTextContents,
    double BaseLayoutWidth);

public sealed record StyleApplyOutcome(bool Success, int AppliedCount, int SkippedCount, string Message);

/// <summary>
/// 图纸文字字高与缩放比例（宽度因子）的实时 CAD 执行器：
/// - 绑定目标时记录每个对象的基准字高、基准宽度因子与基准原始 MText 文本；
/// - 反复拖动滑块时始终基于基准值计算，避免多次缩放累积失真，并支持一键还原到绑定前状态。
/// </summary>
public static class TextStyleAdjustApplier
{
    private const string KindEntity = "entity";
    private const string KindTableCell = "table-cell";

    public static List<StyleBaselineTarget> CaptureFromImpliedSelection(Document document)
    {
        var implied = document.Editor.SelectImplied();
        if (implied.Status != PromptStatus.OK || implied.Value is null || implied.Value.Count == 0)
        {
            return new List<StyleBaselineTarget>();
        }
        return CaptureFromObjectIds(document, implied.Value.GetObjectIds());
    }

    public static bool PickTextHeightFromDrawing(Document document, out double pickedHeight, out string message)
    {
        pickedHeight = 0;
        message = string.Empty;
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再拾取字高。";
            return false;
        }

        var prompt = new PromptEntityOptions("\n请选择图纸上的文字对象以拾取字高（支持单行/多行文字、引线、块属性、标注、表格）：")
        {
            AllowNone = false
        };
        var result = document.Editor.GetEntity(prompt);
        if (result.Status != PromptStatus.OK || !result.ObjectId.IsValid)
        {
            message = "已取消拾取字高。";
            return false;
        }

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                var obj = tx.GetObject(result.ObjectId, OpenMode.ForRead, false);
                double rawHeight = 0;
                string kindLabel;

                switch (obj)
                {
                    case AttributeReference attRef:
                        rawHeight = attRef.IsMTextAttribute && attRef.MTextAttribute is not null && attRef.MTextAttribute.TextHeight > 0.001
                            ? attRef.MTextAttribute.TextHeight
                            : attRef.Height;
                        kindLabel = "块属性";
                        break;

                    case DBText text:
                        rawHeight = text.Height;
                        kindLabel = "单行文字";
                        break;

                    case MText mtext:
                        rawHeight = mtext.TextHeight;
                        kindLabel = "多行文字";
                        break;

                    case MLeader mleader:
                        rawHeight = mleader.ContentType == ContentType.MTextContent && mleader.MText is not null && mleader.MText.TextHeight > 0.001
                            ? mleader.MText.TextHeight
                            : mleader.TextHeight;
                        kindLabel = "多重引线";
                        break;

                    case Dimension dim:
                        rawHeight = dim.Dimtxt;
                        kindLabel = "标注";
                        break;

                    case Table table:
                        for (var r = 0; r < table.Rows.Count && rawHeight <= 0.001; r++)
                        {
                            for (var c = 0; c < table.Columns.Count; c++)
                            {
                                var cell = table.Cells[r, c];
                                if (!string.IsNullOrWhiteSpace(cell.TextString) && cell.TextHeight.HasValue && cell.TextHeight.Value > 0.001)
                                {
                                    rawHeight = cell.TextHeight.Value;
                                    break;
                                }
                            }
                        }
                        kindLabel = "表格文字";
                        break;

                    case BlockReference blockRef:
                        foreach (ObjectId attId in blockRef.AttributeCollection)
                        {
                            if (!attId.IsValid || attId.IsErased) continue;
                            if (tx.GetObject(attId, OpenMode.ForRead, false) is AttributeReference att && att.Height > 0.001)
                            {
                                rawHeight = att.Height;
                                break;
                            }
                        }
                        kindLabel = "图块属性";
                        break;

                    default:
                        message = "所选对象不是文字类型，请点选图纸上的文字、引线、块属性、标注或表格。";
                        return false;
                }

                tx.Commit();

                if (rawHeight <= 0.001)
                {
                    message = $"未能从所选{kindLabel}读取到有效字高。";
                    return false;
                }

                pickedHeight = TextStyleAdjustCalculator.ClampFixedHeight(rawHeight);
                message = rawHeight > TextStyleAdjustCalculator.MaxFixedHeight
                    ? $"已从{kindLabel}拾取字高 {rawHeight:0.###}（超过上限 999，已自动限制为 999）。"
                    : $"已从{kindLabel}拾取字高：{pickedHeight:0.###}。";
                return true;
            }
        }
        catch (Exception ex)
        {
            message = $"拾取字高失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }
    }

    public static List<StyleBaselineTarget> PickFromDrawing(Document document, out string message)
    {
        message = string.Empty;
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再框选文字。";
            return new List<StyleBaselineTarget>();
        }

        var filter = new SelectionFilter(new[]
        {
            new TypedValue((int)DxfCode.Start, "TEXT,MTEXT,MULTILEADER,INSERT,DIMENSION,ACAD_TABLE")
        });
        var result = document.Editor.GetSelection(filter);
        if (result.Status != PromptStatus.OK || result.Value is null || result.Value.Count == 0)
        {
            message = "未选择可调节字高/缩放的文字对象。";
            return new List<StyleBaselineTarget>();
        }

        var targets = CaptureFromObjectIds(document, result.Value.GetObjectIds());
        message = targets.Count > 0
            ? $"已框选并绑定 {targets.Count} 个文字对象。"
            : "所选对象中未包含可调节字高的文字、引线、块属性、标注或表格单元格。";
        return targets;
    }

    public static List<StyleBaselineTarget> CaptureFromHistory(Document document, bool latestBatchOnly, out string message)
    {
        message = string.Empty;
        var identity = TranslationHistoryApplier.ResolveIdentity(document);
        var history = TranslationHistoryService.Default.Load(identity);
        var active = history.Entries
            .Where(e => !string.Equals(e.Status, HistoryEntryStatuses.Reverted, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Timestamp)
            .ToList();

        if (active.Count == 0)
        {
            message = "本张图纸暂无已生效的翻译历史记录，请先执行翻译或直接“框选图纸文字”。";
            return new List<StyleBaselineTarget>();
        }

        List<TranslationHistoryEntry> chosen;
        if (latestBatchOnly)
        {
            var latestTime = active[0].Timestamp;
            // 同一次翻译可能分批写入，取与最新记录间隔 60 秒内且同命令的连续记录作为“最近一次翻译”
            var latestCmd = active[0].Command;
            chosen = active
                .Where(e => string.Equals(e.Command, latestCmd, StringComparison.OrdinalIgnoreCase) &&
                            Math.Abs((latestTime - e.Timestamp).TotalSeconds) <= 60.0)
                .ToList();
        }
        else
        {
            chosen = active;
        }

        var targets = new List<StyleBaselineTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var entry in chosen)
                {
                    if (!TryResolveHandle(document.Database, entry.TargetHandle, out var oid) || oid.IsErased)
                    {
                        continue;
                    }

                    if (string.Equals(entry.Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase) &&
                        entry.TableRow.HasValue && entry.TableColumn.HasValue)
                    {
                        var key = $"T:{entry.TargetHandle}:{entry.TableRow.Value}:{entry.TableColumn.Value}";
                        if (!seen.Add(key)) continue;
                        if (tx.GetObject(oid, OpenMode.ForRead, false) is Table table &&
                            entry.TableRow.Value >= 0 && entry.TableRow.Value < table.Rows.Count &&
                            entry.TableColumn.Value >= 0 && entry.TableColumn.Value < table.Columns.Count)
                        {
                            var cell = table.Cells[entry.TableRow.Value, entry.TableColumn.Value];
                            var h = cell.TextHeight ?? (entry.OriginalHeight > 0.001 ? entry.OriginalHeight : 2.5);
                            targets.Add(new StyleBaselineTarget(
                                oid,
                                entry.TargetHandle,
                                KindTableCell,
                                entry.TableRow.Value,
                                entry.TableColumn.Value,
                                h > 0.001 ? h : 2.5,
                                1.0,
                                cell.TextString ?? string.Empty,
                                0));
                        }
                    }
                    else
                    {
                        var key = "E:" + entry.TargetHandle;
                        if (!seen.Add(key)) continue;
                        var captured = CaptureSingleEntity(tx, oid);
                        if (captured is not null)
                        {
                            targets.Add(captured);
                        }
                    }
                }
                tx.Commit();
            }
        }
        catch (Exception ex)
        {
            message = $"读取历史对象失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return new List<StyleBaselineTarget>();
        }

        message = targets.Count > 0
            ? (latestBatchOnly
                ? $"已绑定最近一次翻译的 {targets.Count} 个文字对象。"
                : $"已绑定本图全部已译的 {targets.Count} 个文字对象。")
            : "历史记录对应的图元在当前图纸中已不存在，请使用“框选图纸文字”。";
        return targets;
    }

    public static StyleApplyOutcome ApplyStyle(
        Document document,
        IReadOnlyList<StyleBaselineTarget> targets,
        LayoutSettings layout)
    {
        if (targets.Count == 0)
        {
            return new StyleApplyOutcome(false, 0, 0, "尚未绑定任何图纸文字对象，请先“框选图纸文字”或“加载最近一次翻译”。");
        }

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            return new StyleApplyOutcome(false, 0, targets.Count, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再调节。");
        }

        var applied = 0;
        var skipped = 0;
        string? firstError = null;
        var touchedTables = new Dictionary<ObjectId, Table>();

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var target in targets)
                {
                    if (!target.ObjectId.IsValid || target.ObjectId.IsErased)
                    {
                        skipped++;
                        continue;
                    }

                    try
                    {
                        if (target.Kind == KindTableCell)
                        {
                            if (!touchedTables.TryGetValue(target.ObjectId, out var table))
                            {
                                if (tx.GetObject(target.ObjectId, OpenMode.ForWrite, false) is not Table openTable)
                                {
                                    skipped++;
                                    continue;
                                }
                                table = openTable;
                                touchedTables[target.ObjectId] = table;
                            }

                            if (target.TableRow >= table.Rows.Count || target.TableColumn >= table.Columns.Count)
                            {
                                skipped++;
                                continue;
                            }

                            var cell = table.Cells[target.TableRow, target.TableColumn];
                            cell.TextHeight = TextStyleAdjustCalculator.ComputeTargetHeight(target.BaseHeight, layout);
                            applied++;
                            continue;
                        }

                        var obj = tx.GetObject(target.ObjectId, OpenMode.ForWrite, false);
                        ApplyToSingleEntity(document.Database, obj, target, layout);
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        skipped++;
                        firstError ??= TranslationSessionRegistry.DescribeWriteError(ex);
                    }
                }

                foreach (var table in touchedTables.Values)
                {
                    try
                    {
                        table.GenerateLayout();
                        table.RecordGraphicsModified(true);
                    }
                    catch { }
                }

                tx.Commit();
            }

            try { document.Editor.UpdateScreen(); } catch { }
        }
        catch (Exception ex)
        {
            return new StyleApplyOutcome(false, 0, targets.Count, $"调节失败：{TranslationSessionRegistry.DescribeWriteError(ex)}");
        }

        var summaryLabel = TextStyleAdjustCalculator.FormatSummary(layout);
        var msg = skipped == 0
            ? $"已更新 {applied} 个对象的字高（{summaryLabel}）。"
            : $"已更新 {applied} 个对象，跳过 {skipped} 个（{firstError ?? "可能位于锁定图层"}）。";
        return new StyleApplyOutcome(applied > 0, applied, skipped, msg);
    }

    public static StyleApplyOutcome RestoreBaseline(
        Document document,
        IReadOnlyList<StyleBaselineTarget> targets)
    {
        if (targets.Count == 0)
        {
            return new StyleApplyOutcome(false, 0, 0, "当前没有已绑定的图纸对象可还原。");
        }

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            return new StyleApplyOutcome(false, 0, targets.Count, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再还原。");
        }

        var restored = 0;
        var skipped = 0;
        var touchedTables = new Dictionary<ObjectId, Table>();

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var target in targets)
                {
                    if (!target.ObjectId.IsValid || target.ObjectId.IsErased)
                    {
                        skipped++;
                        continue;
                    }

                    try
                    {
                        if (target.Kind == KindTableCell)
                        {
                            if (!touchedTables.TryGetValue(target.ObjectId, out var table))
                            {
                                if (tx.GetObject(target.ObjectId, OpenMode.ForWrite, false) is not Table openTable)
                                {
                                    skipped++;
                                    continue;
                                }
                                table = openTable;
                                touchedTables[target.ObjectId] = table;
                            }

                            if (target.TableRow < table.Rows.Count && target.TableColumn < table.Columns.Count)
                            {
                                var cell = table.Cells[target.TableRow, target.TableColumn];
                                if (target.BaseHeight > 0.001) cell.TextHeight = target.BaseHeight;
                                restored++;
                            }
                            continue;
                        }

                        var obj = tx.GetObject(target.ObjectId, OpenMode.ForWrite, false);
                        RestoreSingleEntity(document.Database, obj, target);
                        restored++;
                    }
                    catch
                    {
                        skipped++;
                    }
                }

                foreach (var table in touchedTables.Values)
                {
                    try
                    {
                        table.GenerateLayout();
                        table.RecordGraphicsModified(true);
                    }
                    catch { }
                }

                tx.Commit();
            }

            try { document.Editor.UpdateScreen(); } catch { }
        }
        catch (Exception ex)
        {
            return new StyleApplyOutcome(false, 0, targets.Count, $"还原失败：{TranslationSessionRegistry.DescribeWriteError(ex)}");
        }

        return new StyleApplyOutcome(
            restored > 0,
            restored,
            skipped,
            $"已将 {restored} 个对象还原到绑定前的原始字高与宽度缩放。");
    }

    private static List<StyleBaselineTarget> CaptureFromObjectIds(Document document, IEnumerable<ObjectId> ids)
    {
        var targets = new List<StyleBaselineTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var id in ids)
                {
                    if (!id.IsValid || id.IsErased) continue;
                    var obj = tx.GetObject(id, OpenMode.ForRead, false);
                    if (obj is BlockReference blockRef)
                    {
                        foreach (ObjectId attId in blockRef.AttributeCollection)
                        {
                            if (!attId.IsValid || attId.IsErased) continue;
                            var key = "E:" + attId.Handle;
                            if (!seen.Add(key)) continue;
                            var cap = CaptureSingleEntity(tx, attId);
                            if (cap is not null) targets.Add(cap);
                        }
                    }
                    else if (obj is Table table)
                    {
                        var visitedCells = new HashSet<(int, int)>();
                        for (var r = 0; r < table.Rows.Count; r++)
                        {
                            for (var c = 0; c < table.Columns.Count; c++)
                            {
                                var cell = table.Cells[r, c];
                                var anchorR = r;
                                var anchorC = c;
                                if (cell.IsMerged == true)
                                {
                                    var range = cell.GetMergeRange();
                                    anchorR = range.TopRow;
                                    anchorC = range.LeftColumn;
                                }
                                if (!visitedCells.Add((anchorR, anchorC))) continue;
                                var live = table.Cells[anchorR, anchorC];
                                var txt = live.TextString ?? string.Empty;
                                if (string.IsNullOrWhiteSpace(txt)) continue;
                                var key = $"T:{id.Handle}:{anchorR}:{anchorC}";
                                if (!seen.Add(key)) continue;
                                var h = live.TextHeight ?? 2.5;
                                targets.Add(new StyleBaselineTarget(id, id.Handle.ToString(), KindTableCell, anchorR, anchorC, h > 0.001 ? h : 2.5, 1.0, txt, 0));
                            }
                        }
                    }
                    else
                    {
                        var key = "E:" + id.Handle;
                        if (!seen.Add(key)) continue;
                        var cap = CaptureSingleEntity(tx, id);
                        if (cap is not null) targets.Add(cap);
                    }
                }
                tx.Commit();
            }
        }
        catch
        {
            // Ignore read errors on locked or invalid entities.
        }

        return targets;
    }

    private static StyleBaselineTarget? CaptureSingleEntity(Transaction tx, ObjectId id)
    {
        var obj = tx.GetObject(id, OpenMode.ForRead, false);
        switch (obj)
        {
            case AttributeReference attRef when !attRef.IsConstant:
                if (attRef.IsMTextAttribute && attRef.MTextAttribute is not null)
                {
                    var mt = attRef.MTextAttribute;
                    var h = mt.TextHeight > 0.001 ? mt.TextHeight : attRef.Height;
                    return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, h > 0.001 ? h : 2.5, 1.0, mt.Contents ?? string.Empty, mt.Width);
                }
                return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, attRef.Height > 0.001 ? attRef.Height : 2.5, attRef.WidthFactor > 0.05 ? attRef.WidthFactor : 1.0, string.Empty, 0);

            case DBText text:
                return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, text.Height > 0.001 ? text.Height : 2.5, text.WidthFactor > 0.05 ? text.WidthFactor : 1.0, string.Empty, 0);

            case MText mtext:
                return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, mtext.TextHeight > 0.001 ? mtext.TextHeight : 2.5, 1.0, mtext.Contents ?? string.Empty, mtext.Width);

            case MLeader mleader when mleader.ContentType == ContentType.MTextContent && mleader.MText is not null:
                var lmt = mleader.MText;
                var lh = lmt.TextHeight > 0.001 ? lmt.TextHeight : mleader.TextHeight;
                return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, lh > 0.001 ? lh : 2.5, 1.0, lmt.Contents ?? string.Empty, lmt.Width);

            case Dimension dim:
                return new StyleBaselineTarget(id, id.Handle.ToString(), KindEntity, -1, -1, dim.Dimtxt > 0.001 ? dim.Dimtxt : 2.5, 1.0, string.Empty, 0);

            default:
                return null;
        }
    }

    private static void ApplyToSingleEntity(Database database, DBObject obj, StyleBaselineTarget target, LayoutSettings layout)
    {
        var newHeight = TextStyleAdjustCalculator.ComputeTargetHeight(target.BaseHeight, layout);

        switch (obj)
        {
            case AttributeReference attRef:
                if (attRef.IsMTextAttribute && attRef.MTextAttribute is not null)
                {
                    var mt = attRef.MTextAttribute;
                    mt.TextHeight = newHeight;
                    if (target.BaseLayoutWidth > 0.01) mt.Width = target.BaseLayoutWidth;
                    attRef.MTextAttribute = mt;
                    attRef.UpdateMTextAttribute();
                }
                else
                {
                    attRef.Height = newHeight;
                    DesignNoteLayoutService.AdjustDbTextAlignmentSafe(attRef, database);
                }
                attRef.RecordGraphicsModified(true);
                break;

            case DBText text:
                text.Height = newHeight;
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(text, database);
                text.RecordGraphicsModified(true);
                break;

            case MText mtext:
                mtext.TextHeight = newHeight;
                if (target.BaseLayoutWidth > 0.01) mtext.Width = target.BaseLayoutWidth;
                mtext.RecordGraphicsModified(true);
                break;

            case MLeader mleader:
                if (mleader.ContentType == ContentType.MTextContent && mleader.MText is not null)
                {
                    var mt = mleader.MText;
                    mt.TextHeight = newHeight;
                    if (target.BaseLayoutWidth > 0.01) mt.Width = target.BaseLayoutWidth;
                    mleader.MText = mt;
                    mleader.RecordGraphicsModified(true);
                }
                break;

            case Dimension dim:
                dim.Dimtxt = newHeight;
                dim.RecordGraphicsModified(true);
                break;
        }
    }

    private static void RestoreSingleEntity(Database database, DBObject obj, StyleBaselineTarget target)
    {
        switch (obj)
        {
            case AttributeReference attRef:
                if (attRef.IsMTextAttribute && attRef.MTextAttribute is not null)
                {
                    var mt = attRef.MTextAttribute;
                    mt.TextHeight = target.BaseHeight;
                    if (target.BaseLayoutWidth >= 0) mt.Width = target.BaseLayoutWidth;
                    attRef.MTextAttribute = mt;
                    attRef.UpdateMTextAttribute();
                }
                else
                {
                    attRef.Height = target.BaseHeight;
                    DesignNoteLayoutService.AdjustDbTextAlignmentSafe(attRef, database);
                }
                attRef.RecordGraphicsModified(true);
                break;

            case DBText text:
                text.Height = target.BaseHeight;
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(text, database);
                text.RecordGraphicsModified(true);
                break;

            case MText mtext:
                mtext.TextHeight = target.BaseHeight;
                if (target.BaseLayoutWidth >= 0) mtext.Width = target.BaseLayoutWidth;
                mtext.RecordGraphicsModified(true);
                break;

            case MLeader mleader:
                if (mleader.ContentType == ContentType.MTextContent && mleader.MText is not null)
                {
                    var mt = mleader.MText;
                    mt.TextHeight = target.BaseHeight;
                    if (target.BaseLayoutWidth >= 0) mt.Width = target.BaseLayoutWidth;
                    mleader.MText = mt;
                    mleader.RecordGraphicsModified(true);
                }
                break;

            case Dimension dim:
                dim.Dimtxt = target.BaseHeight;
                dim.RecordGraphicsModified(true);
                break;
        }
    }

    private static bool TryResolveHandle(Database database, string? handleHex, out ObjectId objectId)
    {
        objectId = ObjectId.Null;
        if (string.IsNullOrWhiteSpace(handleHex)) return false;
        try
        {
            var value = Convert.ToInt64(handleHex!.Trim(), 16);
            return database.TryGetObjectId(new Handle(value), out objectId) && objectId.IsValid;
        }
        catch
        {
            return false;
        }
    }
}
