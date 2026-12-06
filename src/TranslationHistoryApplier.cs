using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CadTranslate;

public enum HistoryActionOutcome
{
    Success,
    Conflict,
    NotReady,
    EntityMissing,
    InvalidInput,
    Failed
}

public sealed record HistoryActionResult(
    HistoryActionOutcome Outcome,
    string Message,
    string? CurrentDrawingText = null,
    string? ActualWrittenCadText = null);

/// <summary>
/// 翻译历史 CAD 端写回、单条撤销与图元定位执行器（兼容 AutoCAD 2018–2026）：
/// - 基于 DWG 永久 Handle 跨会话定位图元；
/// - 写回/撤销前检查图纸空闲状态（IsDocumentReadyForWrite）与内容冲突，保护外部手工修改；
/// - 支持普通文字、块属性、多重引线、标注附注、原生 TABLE 单元格，以及合并多行设计说明的跨会话撤销还原。
/// </summary>
public static class TranslationHistoryApplier
{
    public static DrawingIdentity ResolveIdentity(Document document)
    {
        var docName = document.Name ?? string.Empty;
        // 仅当 Document.Name 为绝对路径时视作已保存图纸（未保存新图的 Database.Filename 可能指向样板 .dwt）
        var savedPath = !string.IsNullOrWhiteSpace(docName) && Path.IsPathRooted(docName)
            ? docName
            : string.Empty;

        var fingerprint = string.Empty;
        try
        {
            fingerprint = document.Database.FingerprintGuid ?? string.Empty;
        }
        catch
        {
            // Ignore if FingerprintGuid is unavailable.
        }

        return TranslationHistoryService.ResolveDrawingIdentity(savedPath, fingerprint, docName);
    }

    public static HistoryActionResult ApplyEditedTranslation(
        Document document,
        TranslationHistoryEntry entry,
        string newDisplayText,
        bool forceOverwrite = false,
        string? expectedFingerprintGuid = null)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            return new HistoryActionResult(HistoryActionOutcome.NotReady, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再保存修改。");
        }

        if (string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase))
        {
            return new HistoryActionResult(HistoryActionOutcome.InvalidInput, "双语分图层克隆表格为整表摘要记录，不支持在此处直接编辑整表文本；请使用“撤销翻译”或在图纸中直接编辑。");
        }

        if (!forceOverwrite && IsFingerprintMismatch(document, expectedFingerprintGuid))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "当前图纸的内部指纹（FingerprintGuid）与历史记录文件不一致，可能打开了同名但非同一来源的图纸，已阻止直接写回。");
        }

        var candidateCadText = TranslationHistoryService.ConvertDisplayToCadText(newDisplayText, entry.SupportsMultiLine);
        if ((entry.IsMText || string.Equals(entry.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase)) &&
            !MTextFormatProtector.HasBalancedBraces(candidateCadText))
        {
            return new HistoryActionResult(HistoryActionOutcome.InvalidInput, "多行文字（MText）译文中的花括号 { 与 } 不配对，请修正后再保存。");
        }

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                if (!TryResolveHandle(document.Database, entry.TargetHandle, out var objectId) || objectId.IsErased)
                {
                    return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"图纸中未找到句柄为 {entry.TargetHandle} 的对象（可能已被删除或撤销）。");
                }

                if (string.Equals(entry.Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase))
                {
                    return ApplyTableCellEdit(document, tx, objectId, entry, candidateCadText, forceOverwrite);
                }

                var liveSnapshot = CadTextAccess.Read(tx, objectId);
                if (liveSnapshot is null)
                {
                    return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是可写文字对象。");
                }

                if (!forceOverwrite && !EqualsNormalized(liveSnapshot.SourceContent, entry.CurrentTranslatedContent))
                {
                    return new HistoryActionResult(
                        HistoryActionOutcome.Conflict,
                        "图纸中该对象的当前内容与历史记录不一致。",
                        CurrentDrawingText: liveSnapshot.SourceContent);
                }

                var dbObject = tx.GetObject(objectId, OpenMode.ForWrite, false);
                var actualWritten = WriteRawTextPreservingLayout(document.Database, dbObject, candidateCadText);
                MarkOwnerBlockReferencesModified(tx, liveSnapshot.OwnerId);
                tx.Commit();
                TryRefreshScreen(document);

                // 用户在翻译历史中人工修订确认的译文自动写入项目级翻译记忆库（人工确认高优先级）
                try
                {
                    var std = AppSettings.Load().Translation.DrawingStandard;
                    TranslationMemoryService.Default.RecordBatch(
                        new[] { (entry.SourceContent, actualWritten) },
                        entry.SourceLanguage,
                        entry.TargetLanguage,
                        std,
                        isVerified: true);
                }
                catch { }

                return new HistoryActionResult(HistoryActionOutcome.Success, "已将修改后的译文写回图纸（并同步记录至项目翻译记忆库）。", ActualWrittenCadText: actualWritten);
            }
        }
        catch (Exception ex)
        {
            return new HistoryActionResult(HistoryActionOutcome.Failed, TranslationSessionRegistry.DescribeWriteError(ex));
        }
    }

    /// <summary>
    /// 单次事务批量写回多条人工修订译文（支持一次 UNDO，并避免逐条刷屏与重复 GenerateLayout）。
    /// </summary>
    public static Dictionary<string, HistoryActionResult> ApplyEditedTranslationsBatch(
        Document document,
        IReadOnlyList<(TranslationHistoryEntry Entry, string NewDisplayText)> items,
        bool forceOverwrite = false,
        string? expectedFingerprintGuid = null)
    {
        var outcomes = new Dictionary<string, HistoryActionResult>(StringComparer.Ordinal);
        if (items.Count == 0) return outcomes;

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            foreach (var (entry, _) in items)
            {
                outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.NotReady, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再保存修改。");
            }
            return outcomes;
        }

        if (!forceOverwrite && IsFingerprintMismatch(document, expectedFingerprintGuid))
        {
            foreach (var (entry, _) in items)
            {
                outcomes[entry.Id] = new HistoryActionResult(
                    HistoryActionOutcome.Conflict,
                    "当前图纸指纹（FingerprintGuid）与历史记录文件不一致，已阻止批量写回。");
            }
            return outcomes;
        }

        var tmPairs = new List<(string Source, string Target, string SrcLang, string DstLang)>();
        var touchedTables = new Dictionary<ObjectId, Table>();
        var touchedBlockOwners = new HashSet<ObjectId>();
        var anyCommitted = false;

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var (entry, newDisplayText) in items)
                {
                    if (string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase))
                    {
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.InvalidInput, "双语克隆表摘要记录不支持直接编辑。");
                        continue;
                    }

                    var candidateCad = TranslationHistoryService.ConvertDisplayToCadText(newDisplayText, entry.SupportsMultiLine);
                    if ((entry.IsMText || string.Equals(entry.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase)) &&
                        !MTextFormatProtector.HasBalancedBraces(candidateCad))
                    {
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.InvalidInput, "多行文字译文中的花括号 { 与 } 不配对。");
                        continue;
                    }

                    if (!TryResolveHandle(document.Database, entry.TargetHandle, out var objectId) || objectId.IsErased)
                    {
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"未找到句柄为 {entry.TargetHandle} 的对象。");
                        continue;
                    }

                    if (string.Equals(entry.Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!entry.TableRow.HasValue || !entry.TableColumn.HasValue ||
                            tx.GetObject(objectId, OpenMode.ForRead, false) is not Table readTbl)
                        {
                            outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是有效 TABLE。");
                            continue;
                        }

                        var r = entry.TableRow.Value;
                        var c = entry.TableColumn.Value;
                        if (r < 0 || r >= readTbl.Rows.Count || c < 0 || c >= readTbl.Columns.Count)
                        {
                            outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"表格 {entry.TargetHandle} 维度已改变。");
                            continue;
                        }

                        var liveText = readTbl.Cells[r, c].TextString ?? string.Empty;
                        if (!forceOverwrite && !EqualsNormalized(liveText, entry.CurrentTranslatedContent))
                        {
                            outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.Conflict, "图纸中该单元格内容已变更。", CurrentDrawingText: liveText);
                            continue;
                        }

                        var writeTbl = (Table)tx.GetObject(objectId, OpenMode.ForWrite, false);
                        writeTbl.Cells[r, c].TextString = candidateCad;
                        touchedTables[objectId] = writeTbl;
                        var actualCell = writeTbl.Cells[r, c].TextString ?? candidateCad;
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.Success, "已写回。", ActualWrittenCadText: actualCell);
                        tmPairs.Add((entry.SourceContent, actualCell, entry.SourceLanguage, entry.TargetLanguage));
                        anyCommitted = true;
                        continue;
                    }

                    var liveSnapshot = CadTextAccess.Read(tx, objectId);
                    if (liveSnapshot is null)
                    {
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是可写文字对象。");
                        continue;
                    }

                    if (!forceOverwrite && !EqualsNormalized(liveSnapshot.SourceContent, entry.CurrentTranslatedContent))
                    {
                        outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.Conflict, "图纸中该对象内容已变更。", CurrentDrawingText: liveSnapshot.SourceContent);
                        continue;
                    }

                    var dbObj = tx.GetObject(objectId, OpenMode.ForWrite, false);
                    var actualWritten = WriteRawTextPreservingLayout(document.Database, dbObj, candidateCad);
                    if (liveSnapshot.OwnerId.IsValid) touchedBlockOwners.Add(liveSnapshot.OwnerId);
                    outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.Success, "已写回。", ActualWrittenCadText: actualWritten);
                    tmPairs.Add((entry.SourceContent, actualWritten, entry.SourceLanguage, entry.TargetLanguage));
                    anyCommitted = true;
                }

                foreach (var tbl in touchedTables.Values)
                {
                    try { tbl.GenerateLayout(); } catch { }
                    tbl.RecordGraphicsModified(true);
                }

                foreach (var ownerId in touchedBlockOwners)
                {
                    MarkOwnerBlockReferencesModified(tx, ownerId);
                }

                if (anyCommitted)
                {
                    tx.Commit();
                }
            }

            if (anyCommitted)
            {
                TryRefreshScreen(document);
                try
                {
                    var std = AppSettings.Load().Translation.DrawingStandard;
                    foreach (var grp in tmPairs.GroupBy(x => (x.SrcLang, x.DstLang)))
                    {
                        TranslationMemoryService.Default.RecordBatch(
                            grp.Select(x => (x.Source, x.Target)).ToArray(),
                            grp.Key.SrcLang,
                            grp.Key.DstLang,
                            std,
                            isVerified: true);
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            var errMsg = TranslationSessionRegistry.DescribeWriteError(ex);
            foreach (var (entry, _) in items)
            {
                if (!outcomes.ContainsKey(entry.Id))
                {
                    outcomes[entry.Id] = new HistoryActionResult(HistoryActionOutcome.Failed, errMsg);
                }
            }
        }

        return outcomes;
    }

    public static HistoryActionResult RevertTranslation(
        Document document,
        TranslationHistoryEntry entry,
        bool forceOverwrite = false,
        string? expectedFingerprintGuid = null)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            return new HistoryActionResult(HistoryActionOutcome.NotReady, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再撤销翻译。");
        }

        if (!forceOverwrite && IsFingerprintMismatch(document, expectedFingerprintGuid))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "当前图纸的内部指纹（FingerprintGuid）与历史记录文件不一致，可能打开了同名异图；为防止误删无关图元，已阻止撤销。");
        }

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                if (!TryResolveHandle(document.Database, entry.TargetHandle, out var objectId) || objectId.IsErased)
                {
                    return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"图纸中未找到句柄为 {entry.TargetHandle} 的对象（可能已被删除或此前已撤回）。");
                }

                if (string.Equals(entry.Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase))
                {
                    return RevertTableCell(document, tx, objectId, entry, forceOverwrite);
                }

                if (string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedEntity, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase))
                {
                    var isClonedTable = string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase);
                    var readClone = tx.GetObject(objectId, OpenMode.ForRead, false);

                    // 严格类型与内容校验，绝不盲目 Erase(true) 误删非译文图元
                    if (isClonedTable)
                    {
                        if (readClone is not Table)
                        {
                            return new HistoryActionResult(HistoryActionOutcome.Conflict, $"句柄 {entry.TargetHandle} 指向的对象已不是 AutoCAD TABLE，已阻止删除。");
                        }
                    }
                    else
                    {
                        var liveCloneSnap = CadTextAccess.Read(tx, objectId);
                        if (liveCloneSnap is null)
                        {
                            return new HistoryActionResult(HistoryActionOutcome.Conflict, $"句柄 {entry.TargetHandle} 指向的对象已不是文字实体，已阻止删除。");
                        }
                        if (!forceOverwrite && !EqualsNormalized(liveCloneSnap.SourceContent, entry.CurrentTranslatedContent))
                        {
                            return new HistoryActionResult(
                                HistoryActionOutcome.Conflict,
                                "双语译文层实体的当前内容与历史记录不一致。",
                                CurrentDrawingText: liveCloneSnap.SourceContent);
                        }
                    }

                    var clonedObj = tx.GetObject(objectId, OpenMode.ForWrite, false);
                    clonedObj.Erase(true);

                    if (!string.IsNullOrWhiteSpace(entry.SourceEntityHandle) &&
                        !string.IsNullOrWhiteSpace(entry.OriginalLayer) &&
                        TryResolveHandle(document.Database, entry.SourceEntityHandle, out var srcId) &&
                        srcId.IsValid && !srcId.IsErased &&
                        tx.GetObject(srcId, OpenMode.ForWrite, false) is Entity srcEnt)
                    {
                        var layerTable = (LayerTable)tx.GetObject(document.Database.LayerTableId, OpenMode.ForRead);
                        if (layerTable.Has(entry.OriginalLayer))
                        {
                            srcEnt.Layer = entry.OriginalLayer;
                            srcEnt.RecordGraphicsModified(true);
                        }
                    }

                    tx.Commit();
                    TryRefreshScreen(document);
                    return new HistoryActionResult(HistoryActionOutcome.Success, "已删除双语译文层克隆实体，并将原实体恢复至原图层。");
                }

                if (string.Equals(entry.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase))
                {
                    return RevertMergedMText(document, tx, objectId, entry, forceOverwrite);
                }

                var liveSnapshot = CadTextAccess.Read(tx, objectId);
                if (liveSnapshot is null)
                {
                    return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是可写文字对象。");
                }

                if (!forceOverwrite && !EqualsNormalized(liveSnapshot.SourceContent, entry.CurrentTranslatedContent))
                {
                    return new HistoryActionResult(
                        HistoryActionOutcome.Conflict,
                        "图纸中该对象的当前内容与历史记录不一致。",
                        CurrentDrawingText: liveSnapshot.SourceContent);
                }

                var dbObject = tx.GetObject(objectId, OpenMode.ForWrite, false);
                RestoreSingleEntity(document.Database, dbObject, entry);
                MarkOwnerBlockReferencesModified(tx, liveSnapshot.OwnerId);
                tx.Commit();
                TryRefreshScreen(document);
                return new HistoryActionResult(HistoryActionOutcome.Success, "已将该对象恢复为翻译前原文及原始样式。");
            }
        }
        catch (Exception ex)
        {
            return new HistoryActionResult(HistoryActionOutcome.Failed, TranslationSessionRegistry.DescribeWriteError(ex));
        }
    }

    public static HistoryActionResult ReapplyTranslation(
        Document document,
        TranslationHistoryEntry entry,
        string? expectedFingerprintGuid = null)
    {
        if (string.Equals(entry.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.InvalidInput,
                "已撤销的合并设计说明已还原为多行独立文字；如需重新合并翻译，请重新框选并执行“设计说明翻译”。");
        }

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            return new HistoryActionResult(HistoryActionOutcome.NotReady, "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再操作。");
        }

        if (IsFingerprintMismatch(document, expectedFingerprintGuid))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "当前图纸指纹（FingerprintGuid）与历史记录文件不一致，已阻止恢复译文。");
        }

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                // 双语分图层克隆体：尝试同会话反擦除（openErased: true）并将原实体移回 *_SRC 层
                if (string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedEntity, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry.Kind, HistoryEntryKinds.BilingualClonedTable, StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryResolveHandle(document.Database, entry.TargetHandle, out var cloneId))
                    {
                        return new HistoryActionResult(
                            HistoryActionOutcome.EntityMissing,
                            "已撤销的双语克隆实体已随图纸保存彻底清理，请重新选择原实体执行双语分图层翻译。");
                    }

                    if (cloneId.IsErased)
                    {
                        var erasedObj = tx.GetObject(cloneId, OpenMode.ForWrite, openErased: true);
                        erasedObj.Erase(false);
                        if (erasedObj is Entity restoredEnt)
                        {
                            restoredEnt.RecordGraphicsModified(true);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(entry.SourceEntityHandle) &&
                        !string.IsNullOrWhiteSpace(entry.OriginalLayer) &&
                        TryResolveHandle(document.Database, entry.SourceEntityHandle, out var srcId) &&
                        srcId.IsValid && !srcId.IsErased &&
                        tx.GetObject(srcId, OpenMode.ForWrite, false) is Entity srcEnt)
                    {
                        var (srcLayer, _) = BilingualLayerNaming.BuildLayerPair(entry.OriginalLayer, entry.TargetLanguage);
                        BilingualLayerService.EnsureDerivedLayer(tx, document.Database, entry.OriginalLayer, srcLayer, 0);
                        srcEnt.Layer = srcLayer;
                        srcEnt.RecordGraphicsModified(true);
                    }

                    tx.Commit();
                    TryRefreshScreen(document);
                    return new HistoryActionResult(HistoryActionOutcome.Success, "已恢复双语译文层克隆实体。", ActualWrittenCadText: entry.CurrentTranslatedContent);
                }

                if (!TryResolveHandle(document.Database, entry.TargetHandle, out var objectId) || objectId.IsErased)
                {
                    return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"图纸中未找到句柄为 {entry.TargetHandle} 的对象。");
                }

                if (string.Equals(entry.Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase))
                {
                    return ApplyTableCellEdit(document, tx, objectId, entry, entry.CurrentTranslatedContent, forceOverwrite: true);
                }

                var snap = CadTextAccess.Read(tx, objectId);
                var dbObject = tx.GetObject(objectId, OpenMode.ForWrite, false);
                var actualWritten = WriteRawTextPreservingLayout(document.Database, dbObject, entry.CurrentTranslatedContent);
                if (snap is not null) MarkOwnerBlockReferencesModified(tx, snap.OwnerId);
                tx.Commit();
                TryRefreshScreen(document);
                return new HistoryActionResult(HistoryActionOutcome.Success, "已重新应用译文到图纸。", ActualWrittenCadText: actualWritten);
            }
        }
        catch (Exception ex)
        {
            return new HistoryActionResult(HistoryActionOutcome.Failed, TranslationSessionRegistry.DescribeWriteError(ex));
        }
    }

    public static bool TryZoomToEntity(Document document, TranslationHistoryEntry entry, out string message)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(document))
        {
            message = "目标图纸已关闭或不可用，无法定位。";
            return false;
        }

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再定位图元。";
            return false;
        }

        List<ObjectId> targetIds;
        try
        {
            using (document.LockDocument())
            {
                targetIds = ResolveLiveEntityIdsForLocate(document.Database, entry);
            }
        }
        catch (Exception ex)
        {
            message = $"定位图元失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }

        if (targetIds.Count == 0)
        {
            message = $"图纸中未找到句柄 {entry.TargetHandle} 对应的有效图元（可能已被删除）。";
            return false;
        }

        return CadEntityLocator.LocateByObjectIds(document, targetIds, entry.LocationLabel, out message);
    }

    private static HistoryActionResult ApplyTableCellEdit(
        Document document,
        Transaction tx,
        ObjectId tableId,
        TranslationHistoryEntry entry,
        string candidateCadText,
        bool forceOverwrite)
    {
        if (!entry.TableRow.HasValue || !entry.TableColumn.HasValue)
        {
            return new HistoryActionResult(HistoryActionOutcome.InvalidInput, "表格记录缺少行列坐标信息。");
        }

        var row = entry.TableRow.Value;
        var col = entry.TableColumn.Value;
        if (tx.GetObject(tableId, OpenMode.ForRead, false) is not Table readTable)
        {
            return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是 AutoCAD 原生 TABLE。");
        }

        if (row < 0 || row >= readTable.Rows.Count || col < 0 || col >= readTable.Columns.Count)
        {
            return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"表格 {entry.TargetHandle} 维度已改变，无法定位单元格 [R{row + 1},C{col + 1}]。");
        }

        var liveText = readTable.Cells[row, col].TextString ?? string.Empty;
        if (!forceOverwrite && !EqualsNormalized(liveText, entry.CurrentTranslatedContent))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "图纸中该单元格当前内容与历史记录不一致。",
                CurrentDrawingText: liveText);
        }

        var table = (Table)tx.GetObject(tableId, OpenMode.ForWrite, false);
        table.Cells[row, col].TextString = candidateCadText;
        table.GenerateLayout();
        table.RecordGraphicsModified(true);
        var actual = table.Cells[row, col].TextString ?? candidateCadText;
        tx.Commit();
        TryRefreshScreen(document);
        return new HistoryActionResult(HistoryActionOutcome.Success, $"已更新表格单元格 [R{row + 1},C{col + 1}]。", ActualWrittenCadText: actual);
    }

    private static HistoryActionResult RevertTableCell(
        Document document,
        Transaction tx,
        ObjectId tableId,
        TranslationHistoryEntry entry,
        bool forceOverwrite)
    {
        if (!entry.TableRow.HasValue || !entry.TableColumn.HasValue)
        {
            return new HistoryActionResult(HistoryActionOutcome.InvalidInput, "表格记录缺少行列坐标信息。");
        }

        var row = entry.TableRow.Value;
        var col = entry.TableColumn.Value;
        if (tx.GetObject(tableId, OpenMode.ForRead, false) is not Table readTable)
        {
            return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"对象 {entry.TargetHandle} 已不是 AutoCAD 原生 TABLE。");
        }

        if (row < 0 || row >= readTable.Rows.Count || col < 0 || col >= readTable.Columns.Count)
        {
            return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"表格 {entry.TargetHandle} 维度已改变，无法还原单元格 [R{row + 1},C{col + 1}]。");
        }

        var liveText = readTable.Cells[row, col].TextString ?? string.Empty;
        if (!forceOverwrite && !EqualsNormalized(liveText, entry.CurrentTranslatedContent))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "图纸中该单元格当前内容与历史记录不一致。",
                CurrentDrawingText: liveText);
        }

        var table = (Table)tx.GetObject(tableId, OpenMode.ForWrite, false);
        var cell = table.Cells[row, col];
        cell.TextString = entry.SourceContent;
        if (entry.OriginalHeight > 0.001)
        {
            try { cell.TextHeight = entry.OriginalHeight; } catch { }
        }
        table.GenerateLayout();
        table.RecordGraphicsModified(true);
        tx.Commit();
        TryRefreshScreen(document);
        return new HistoryActionResult(HistoryActionOutcome.Success, $"已将表格单元格 [R{row + 1},C{col + 1}] 恢复为原文。");
    }

    private static HistoryActionResult RevertMergedMText(
        Document document,
        Transaction tx,
        ObjectId mergedMTextId,
        TranslationHistoryEntry entry,
        bool forceOverwrite)
    {
        var liveSnapshot = CadTextAccess.Read(tx, mergedMTextId);
        if (liveSnapshot is null)
        {
            return new HistoryActionResult(HistoryActionOutcome.EntityMissing, $"合并多行对象 {entry.TargetHandle} 不存在或不可读。");
        }

        if (!forceOverwrite && !EqualsNormalized(liveSnapshot.SourceContent, entry.CurrentTranslatedContent))
        {
            return new HistoryActionResult(
                HistoryActionOutcome.Conflict,
                "图纸中该合并多行文字的当前内容与历史记录不一致。",
                CurrentDrawingText: liveSnapshot.SourceContent);
        }

        var sources = entry.MergedSources;
        if (sources is null || sources.Count == 0)
        {
            // 极端兜底：没有原多行快照时，直接将合并 MText 内容还原为合并前的原文
            var fallbackObj = tx.GetObject(mergedMTextId, OpenMode.ForWrite, false);
            WriteRawTextPreservingLayout(document.Database, fallbackObj, entry.SourceContent);
            tx.Commit();
            TryRefreshScreen(document);
            return new HistoryActionResult(HistoryActionOutcome.Success, "已将合并多行文字的内容恢复为翻译前原文。");
        }

        // 先删除合并生成的 MText
        var mergedObj = tx.GetObject(mergedMTextId, OpenMode.ForWrite, false);
        mergedObj.Erase(true);

        // 双语分图层模式下原单行并未被擦除（仅移入了 *_SRC 层），直接移回原图层即可 100% 复原
        if (string.Equals(entry.OutputMode, TranslationOutputModes.BilingualSeparateLayer, StringComparison.OrdinalIgnoreCase))
        {
            var layerTableForBilingual = (LayerTable)tx.GetObject(document.Database.LayerTableId, OpenMode.ForRead);
            var restoredCount = 0;
            foreach (var src in sources)
            {
                if (TryResolveHandle(document.Database, src.Handle, out var liveSrcId) &&
                    liveSrcId.IsValid && !liveSrcId.IsErased &&
                    tx.GetObject(liveSrcId, OpenMode.ForWrite, false) is Entity liveSrcEnt &&
                    !string.IsNullOrWhiteSpace(src.Layer) && layerTableForBilingual.Has(src.Layer))
                {
                    liveSrcEnt.Layer = src.Layer;
                    liveSrcEnt.RecordGraphicsModified(true);
                    restoredCount++;
                }
            }
            tx.Commit();
            TryRefreshScreen(document);
            return new HistoryActionResult(HistoryActionOutcome.Success, $"已删除双语译文层合并 MText，并将 {restoredCount} 个原文字移回原图层。");
        }

        // 策略 1（同会话无损恢复）：若所有原实体仍保留在数据库中处于已擦除状态，直接反擦除（100% 原句柄与属性无损复原）
        var erasedIds = new List<ObjectId>(sources.Count);
        var allCanUnerase = true;
        foreach (var src in sources)
        {
            if (TryResolveHandle(document.Database, src.Handle, out var oldId) && oldId.IsValid && oldId.IsErased)
            {
                erasedIds.Add(oldId);
            }
            else
            {
                allCanUnerase = false;
                break;
            }
        }

        if (allCanUnerase && erasedIds.Count == sources.Count)
        {
            foreach (var oldId in erasedIds)
            {
                var oldObj = tx.GetObject(oldId, OpenMode.ForWrite, openErased: true);
                oldObj.Erase(false);
                if (oldObj is Entity oldEnt)
                {
                    oldEnt.RecordGraphicsModified(true);
                }
            }

            tx.Commit();
            TryRefreshScreen(document);
            return new HistoryActionResult(HistoryActionOutcome.Success, $"已撤销合并多行说明，并无损恢复原有 {erasedIds.Count} 个文字实体。");
        }

        // 策略 2（跨保存重开兜底重建）：原擦除实体已被 DWG 清理时，按快照忠实重建原单行/多行文字
        var recreated = 0;
        var layerTable = (LayerTable)tx.GetObject(document.Database.LayerTableId, OpenMode.ForRead);
        var styleTable = (TextStyleTable)tx.GetObject(document.Database.TextStyleTableId, OpenMode.ForRead);

        foreach (var src in sources)
        {
            var spaceId = document.Database.CurrentSpaceId;
            if (TryResolveHandle(document.Database, src.OwnerHandle, out var candidateOwnerId) &&
                candidateOwnerId.IsValid && !candidateOwnerId.IsErased)
            {
                spaceId = candidateOwnerId;
            }

            if (tx.GetObject(spaceId, OpenMode.ForWrite, false) is not BlockTableRecord ownerSpace)
            {
                continue;
            }

            Entity entity;
            if (string.Equals(src.ObjectType, "MText", StringComparison.OrdinalIgnoreCase))
            {
                var mt = new MText();
                mt.SetDatabaseDefaults(document.Database);
                ApplyLayerStyleColor(document.Database, layerTable, styleTable, mt, src);
                mt.Location = new Point3d(src.PosX, src.PosY, src.PosZ);
                mt.TextHeight = src.Height > 0.001 ? src.Height : 2.5;
                mt.Rotation = src.Rotation;
                mt.Width = Math.Max(0, src.LayoutWidth);
                if (src.LineSpacingFactor >= 0.25 && src.LineSpacingFactor <= 4.0)
                {
                    try { mt.LineSpacingFactor = src.LineSpacingFactor; } catch { }
                }
                if (Enum.IsDefined(typeof(AttachmentPoint), src.Attachment))
                {
                    try { mt.Attachment = (AttachmentPoint)src.Attachment; } catch { }
                }
                mt.Contents = src.SourceContent;
                entity = mt;
            }
            else
            {
                var dt = new DBText();
                dt.SetDatabaseDefaults(document.Database);
                ApplyLayerStyleColor(document.Database, layerTable, styleTable, dt, src);
                dt.Position = new Point3d(src.PosX, src.PosY, src.PosZ);
                dt.Height = src.Height > 0.001 ? src.Height : 2.5;
                dt.Rotation = src.Rotation;
                dt.WidthFactor = src.WidthFactor > 0.05 ? src.WidthFactor : 1.0;
                dt.TextString = src.SourceContent;
                if (Enum.IsDefined(typeof(TextHorizontalMode), src.HorizontalMode))
                {
                    dt.HorizontalMode = (TextHorizontalMode)src.HorizontalMode;
                }
                if (Enum.IsDefined(typeof(TextVerticalMode), src.VerticalMode))
                {
                    dt.VerticalMode = (TextVerticalMode)src.VerticalMode;
                }
                if (dt.HorizontalMode != TextHorizontalMode.TextLeft || dt.VerticalMode != TextVerticalMode.TextBase)
                {
                    dt.AlignmentPoint = new Point3d(src.AlignX, src.AlignY, src.AlignZ);
                }
                entity = dt;
            }

            ownerSpace.AppendEntity(entity);
            tx.AddNewlyCreatedDBObject(entity, true);
            if (entity is DBText createdDbText)
            {
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(createdDbText, document.Database);
            }
            entity.RecordGraphicsModified(true);
            recreated++;
        }

        tx.Commit();
        TryRefreshScreen(document);
        return new HistoryActionResult(HistoryActionOutcome.Success, $"已删除合并 MText，并按历史快照重建还原了 {recreated} 个原文字实体。");
    }

    private static void RestoreSingleEntity(Database database, DBObject dbObject, TranslationHistoryEntry entry)
    {
        switch (dbObject)
        {
            case AttributeReference attRef:
                if (attRef.IsMTextAttribute)
                {
                    using var mt = attRef.MTextAttribute;
                    if (mt is not null)
                    {
                        mt.Contents = entry.SourceContent;
                        if (entry.OriginalHeight > 0.001) mt.TextHeight = entry.OriginalHeight;
                        if (entry.OriginalLayoutWidth >= 0)
                        {
                            mt.Width = entry.OriginalLayoutWidth;
                        }
                        attRef.MTextAttribute = mt;
                        attRef.UpdateMTextAttribute();
                    }
                }
                else
                {
                    attRef.TextString = entry.SourceContent;
                    if (entry.OriginalWidthFactor > 0.05) attRef.WidthFactor = entry.OriginalWidthFactor;
                    if (entry.OriginalHeight > 0.001) attRef.Height = entry.OriginalHeight;
                    DesignNoteLayoutService.AdjustDbTextAlignmentSafe(attRef, database);
                }
                attRef.RecordGraphicsModified(true);
                break;

            case DBText text:
                text.TextString = entry.SourceContent;
                if (entry.OriginalWidthFactor > 0.05) text.WidthFactor = entry.OriginalWidthFactor;
                if (entry.OriginalHeight > 0.001) text.Height = entry.OriginalHeight;
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(text, database);
                text.RecordGraphicsModified(true);
                break;

            case MText mtext:
                mtext.Contents = entry.SourceContent;
                if (entry.OriginalHeight > 0.001) mtext.TextHeight = entry.OriginalHeight;
                if (entry.OriginalLayoutWidth >= 0)
                {
                    mtext.Width = entry.OriginalLayoutWidth;
                }
                mtext.RecordGraphicsModified(true);
                break;

            case MLeader mleader:
                if (mleader.ContentType == ContentType.MTextContent)
                {
                    using var mt = mleader.MText;
                    if (mt is not null)
                    {
                        mt.Contents = entry.SourceContent;
                        if (entry.OriginalHeight > 0.001) mt.TextHeight = entry.OriginalHeight;
                        if (entry.OriginalLayoutWidth >= 0) mt.Width = entry.OriginalLayoutWidth;
                        mleader.MText = mt;
                        mleader.RecordGraphicsModified(true);
                    }
                }
                break;

            case Dimension dim:
                dim.DimensionText = entry.SourceContent;
                if (entry.OriginalHeight > 0.001)
                {
                    try { dim.Dimtxt = entry.OriginalHeight; } catch { }
                }
                dim.RecordGraphicsModified(true);
                break;

            default:
                throw new InvalidOperationException($"对象 {entry.TargetHandle} 不支持文本还原。");
        }
    }

    private static string WriteRawTextPreservingLayout(Database database, DBObject dbObject, string content)
    {
        switch (dbObject)
        {
            case AttributeReference attRef:
                if (attRef.IsMTextAttribute)
                {
                    using var mt = attRef.MTextAttribute;
                    if (mt is not null)
                    {
                        var prevWidth = mt.Width;
                        mt.Contents = content;
                        if (prevWidth > 0.01) mt.Width = prevWidth;
                        attRef.MTextAttribute = mt;
                        attRef.UpdateMTextAttribute();
                        attRef.RecordGraphicsModified(true);
                        using var verifyMt = attRef.MTextAttribute;
                        return verifyMt?.Contents ?? content;
                    }
                }
                attRef.TextString = content;
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(attRef, database);
                attRef.RecordGraphicsModified(true);
                return attRef.TextString ?? content;

            case DBText text:
                text.TextString = content;
                DesignNoteLayoutService.AdjustDbTextAlignmentSafe(text, database);
                text.RecordGraphicsModified(true);
                return text.TextString ?? content;

            case MText mtext:
                var lockedWidth = mtext.Width;
                mtext.Contents = content;
                if (lockedWidth > 0.01)
                {
                    mtext.Width = lockedWidth;
                }
                mtext.RecordGraphicsModified(true);
                return mtext.Contents ?? content;

            case MLeader mleader:
                if (mleader.ContentType != ContentType.MTextContent)
                {
                    throw new InvalidOperationException("该多重引线不包含可写 MText 内容。");
                }
                using (var leaderMt = mleader.MText)
                {
                    if (leaderMt is null)
                    {
                        throw new InvalidOperationException("该多重引线不包含可写 MText 内容。");
                    }
                    var prevLeaderWidth = leaderMt.Width;
                    leaderMt.Contents = content;
                    if (prevLeaderWidth > 0.01) leaderMt.Width = prevLeaderWidth;
                    mleader.MText = leaderMt;
                }
                mleader.RecordGraphicsModified(true);
                using (var verifyLeaderMt = mleader.MText)
                {
                    return verifyLeaderMt?.Contents ?? content;
                }

            case Dimension dim:
                dim.DimensionText = content;
                dim.RecordGraphicsModified(true);
                return dim.DimensionText ?? content;

            default:
                throw new InvalidOperationException("目标对象不是可写文字实体。");
        }
    }

    private static bool IsFingerprintMismatch(Document document, string? expectedFingerprintGuid)
    {
        var expected = (expectedFingerprintGuid ?? string.Empty).Trim().Trim('{', '}');
        if (string.IsNullOrWhiteSpace(expected)) return false;

        try
        {
            var actual = (document.Database.FingerprintGuid ?? string.Empty).Trim().Trim('{', '}');
            if (string.IsNullOrWhiteSpace(actual)) return false;
            return !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void MarkOwnerBlockReferencesModified(Transaction tx, ObjectId ownerId)
    {
        if (!ownerId.IsValid || ownerId.IsErased) return;
        try
        {
            if (tx.GetObject(ownerId, OpenMode.ForRead, false) is not BlockTableRecord btr || btr.IsLayout)
            {
                return;
            }
            foreach (ObjectId refId in btr.GetBlockReferenceIds(true, false))
            {
                if (!refId.IsValid || refId.IsErased) continue;
                if (tx.GetObject(refId, OpenMode.ForWrite, false) is BlockReference br)
                {
                    br.RecordGraphicsModified(true);
                }
            }
        }
        catch { }
    }

    private static void ApplyLayerStyleColor(
        Database database,
        LayerTable layerTable,
        TextStyleTable styleTable,
        Entity target,
        MergedSourceEntitySnapshot src)
    {
        try
        {
            target.Layer = !string.IsNullOrWhiteSpace(src.Layer) && layerTable.Has(src.Layer)
                ? src.Layer
                : "0";
        }
        catch { }

        try
        {
            if (src.ColorIndex >= 0 && src.ColorIndex <= 256)
            {
                target.ColorIndex = src.ColorIndex;
            }
        }
        catch { }

        try
        {
            var styleId = !string.IsNullOrWhiteSpace(src.TextStyle) && styleTable.Has(src.TextStyle)
                ? styleTable[src.TextStyle]
                : database.Textstyle;
            if (target is DBText dt) dt.TextStyleId = styleId;
            else if (target is MText mt) mt.TextStyleId = styleId;
        }
        catch { }
    }

    private static List<ObjectId> ResolveLiveEntityIdsForLocate(Database database, TranslationHistoryEntry entry)
    {
        var ids = new List<ObjectId>();
        if (TryResolveHandle(database, entry.TargetHandle, out var mainId) && mainId.IsValid && !mainId.IsErased)
        {
            ids.Add(mainId);
            return ids;
        }

        // 若合并多行已被撤销，则尝试定位原多行实体
        if (entry.MergedSources is not null)
        {
            foreach (var src in entry.MergedSources)
            {
                if (TryResolveHandle(database, src.Handle, out var srcId) && srcId.IsValid && !srcId.IsErased)
                {
                    ids.Add(srcId);
                }
            }
        }
        return ids;
    }

    private static bool TryResolveHandle(Database database, string? handleHex, out ObjectId objectId)
    {
        objectId = ObjectId.Null;
        if (string.IsNullOrWhiteSpace(handleHex))
        {
            return false;
        }

        try
        {
            var value = Convert.ToInt64(handleHex!.Trim(), 16);
            var handle = new Handle(value);
            return database.TryGetObjectId(handle, out objectId) && objectId.IsValid;
        }
        catch
        {
            return false;
        }
    }

    private static bool EqualsNormalized(string? a, string? b)
    {
        var na = (a ?? string.Empty).Replace("\r\n", "\n").Trim();
        var nb = (b ?? string.Empty).Replace("\r\n", "\n").Trim();
        return string.Equals(na, nb, StringComparison.Ordinal);
    }

    private static void TryRefreshScreen(Document document)
    {
        try
        {
            document.Editor.UpdateScreen();
        }
        catch
        {
            // Ignore screen refresh errors.
        }
    }
}
