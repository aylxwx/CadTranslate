using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadTranslate;

public sealed record RoundtripExportRow(
    string SpaceOrBlock,
    string Layer,
    string ObjectType,
    string Token,
    string SourceHash,
    double TextHeight,
    bool SupportsMultiLine,
    bool IsMText,
    string RawSourceContent,
    string PreFilledTranslation,
    string Note);

public sealed record RoundtripImportSummary(
    int TotalRowsRead,
    int AppliedCount,
    int SkippedUnchangedOrEmpty,
    int SkippedConflictCount,
    int MissingEntityCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Excel 离线审校双向往返服务（导出带定位令牌的 .xlsx → 专职译员修改 → 一键精准回填 DWG）：
/// - 定位令牌支持普通/图块内实体（E:Handle）与原生表格单元格（T:TableHandle:Row:Col）；
/// - 导出支持“纯离线提取（仅填记忆库/词库）”与“先调用 AI 初译预填”两种模式；
/// - 导入回填单次事务完成（支持一次 UNDO），同时自动将审定译文标记为“人工审定”沉淀至项目翻译记忆库。
/// </summary>
public static class ExcelRoundtripService
{
    public static readonly string[] WorkbookHeaders =
    {
        "序号",
        "所属空间/图块",
        "图层",
        "对象类型",
        "定位令牌(勿改)",
        "原文校验码(勿改)",
        "字高(可改)",
        "原文(参考)",
        "审定译文(请在此列填写或修改)",
        "备注/匹配来源"
    };

    private static readonly double[] WorkbookColumnWidths =
    {
        8, 18, 16, 16, 18, 18, 11, 46, 48, 20
    };

    public static List<RoundtripExportRow> CollectFromDatabase(
        Database database,
        IReadOnlyCollection<ObjectId>? explicitIds,
        AppSettings settings)
    {
        var list = new List<RoundtripExportRow>();
        var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        var glossarySvc = new GlossaryService();
        var matcher = glossarySvc.LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            glossaryMode != GlossaryConstraintModes.Off,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);

        using var tx = database.TransactionManager.StartTransaction();
        var targetIds = explicitIds is { Count: > 0 }
            ? explicitIds.ToList()
            : CollectAllDrawingCandidateIds(tx, database);

        // 1. 提取文字与穿透图块文字
        var snapshots = CadTextAccess.ExtractFromIds(tx, targetIds, settings.Translation, settings.Layout, out _);
        var spaceNameCache = new Dictionary<ObjectId, string>();

        foreach (var snap in snapshots)
        {
            if (string.IsNullOrWhiteSpace(snap.SourceContent) ||
                BilingualLayerNaming.IsSourceTextLayer(snap.Layer) ||
                BilingualLayerNaming.IsTranslatedTextLayer(snap.Layer))
            {
                continue;
            }

            if (snap.HasFormatRisk ||
                CadTextFilter.MatchesProtectedKeywords(snap.SourceContent, snap.OwnerBlockName, settings.Translation.ProtectedKeywords) ||
                !CadTextFilter.NeedsTranslation(
                    snap.SourceContent,
                    snap.IsMText,
                    settings.Provider.SourceLanguage,
                    settings.Translation.SkipNonTranslatableCodes,
                    settings.Translation.Discipline))
            {
                continue;
            }

            var token = $"E:{snap.Handle}";
            if (!seenTokens.Add(token)) continue;

            var spaceLabel = !string.IsNullOrWhiteSpace(snap.OwnerBlockName)
                ? $"图块:{snap.OwnerBlockName}"
                : ResolveOwnerSpaceLabel(tx, snap.OwnerId, spaceNameCache);

            var (preFill, note) = TryResolveOfflineMatch(snap.SourceContent, snap.IsMText, settings, matcher);
            list.Add(new RoundtripExportRow(
                spaceLabel,
                snap.Layer,
                snap.ObjectType,
                token,
                snap.SourceHash,
                snap.TextHeight,
                snap.SupportsMultiLine,
                snap.IsMText,
                snap.SourceContent,
                preFill,
                note));
        }

        // 2. 提取原生 ACAD_TABLE 单元格
        foreach (var id in targetIds)
        {
            if (!id.IsValid || id.IsErased) continue;
            if (tx.GetObject(id, OpenMode.ForRead, false) is not Table table) continue;
            if (BilingualLayerNaming.IsSourceTextLayer(table.Layer) || BilingualLayerNaming.IsTranslatedTextLayer(table.Layer))
            {
                continue;
            }

            var spaceLabel = ResolveOwnerSpaceLabel(tx, table.OwnerId, spaceNameCache);
            var visitedMerged = new HashSet<string>(StringComparer.Ordinal);

            for (var r = 0; r < table.Rows.Count; r++)
            {
                for (var c = 0; c < table.Columns.Count; c++)
                {
                    var mergeRange = table.Cells[r, c].GetMergeRange();
                    if (mergeRange is not null)
                    {
                        var mKey = $"{mergeRange.TopRow}:{mergeRange.LeftColumn}";
                        if (!visitedMerged.Add(mKey) || r != mergeRange.TopRow || c != mergeRange.LeftColumn)
                        {
                            continue;
                        }
                    }

                    var cell = table.Cells[r, c];
                    var raw = cell.TextString ?? string.Empty;
                    var hasFormula = cell.Contents is not null && cell.Contents.Any(x => x.HasFormula);
                    if (string.IsNullOrWhiteSpace(raw) || hasFormula ||
                        cell.IsContentEditable == false || cell.IsLinked == true || !cell.FieldId.IsNull ||
                        MTextFormatProtector.HasUnsupportedSyntax(raw) ||
                        CadTextFilter.MatchesProtectedKeywords(raw, null, settings.Translation.ProtectedKeywords) ||
                        !CadTextFilter.NeedsTranslation(raw, isMText: true, settings.Provider.SourceLanguage, settings.Translation.SkipNonTranslatableCodes, settings.Translation.Discipline))
                    {
                        continue;
                    }

                    var token = $"T:{table.Handle}:{r}:{c}";
                    if (!seenTokens.Add(token)) continue;

                    var cellHeight = cell.TextHeight.HasValue && cell.TextHeight.Value > 0.001 ? cell.TextHeight.Value : 2.5;
                    var (preFill, note) = TryResolveOfflineMatch(raw, isMText: true, settings, matcher);
                    list.Add(new RoundtripExportRow(
                        spaceLabel,
                        table.Layer ?? "0",
                        $"TABLE[R{r + 1},C{c + 1}]",
                        token,
                        AuditLogger.Hash(raw),
                        cellHeight,
                        SupportsMultiLine: true,
                        IsMText: true,
                        RawSourceContent: raw,
                        PreFilledTranslation: preFill,
                        Note: note));
                }
            }
        }

        tx.Commit();
        return list;
    }

    public static async Task<List<RoundtripExportRow>> PopulateAiDraftTranslationsAsync(
        IReadOnlyList<RoundtripExportRow> rows,
        AppSettings settings,
        Action<int, int>? onProgress,
        CancellationToken cancellationToken)
    {
        var updated = rows.ToList();
        var pendingIndices = new List<int>();
        for (var i = 0; i < updated.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(updated[i].PreFilledTranslation))
            {
                pendingIndices.Add(i);
            }
        }

        if (pendingIndices.Count == 0)
        {
            onProgress?.Invoke(1, 1);
            return updated;
        }

        var provider = TranslationProviderFactory.Create(settings);
        var glossarySvc = new GlossaryService();
        var glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        var matcher = glossarySvc.LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            glossaryMode != GlossaryConstraintModes.Off,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);

        var pipelineCtx = TextPipelineContext.Create(settings, matcher);

        // 按统一管线构造复合缓存键（含 Dimension 与专业配筋口径），成倍减少请求耗时与 Token
        var groupsByCacheKey = new Dictionary<string, (PreparedTextPayload Prepared, List<int> RowIndices)>(StringComparer.Ordinal);
        foreach (var rowIdx in pendingIndices)
        {
            var row = updated[rowIdx];
            var isDim = string.Equals(row.ObjectType, "Dimension", StringComparison.OrdinalIgnoreCase);
            var prepared = TextTranslationPipeline.Prepare(row.RawSourceContent, row.IsMText, isDim, pipelineCtx);
            if (!groupsByCacheKey.TryGetValue(prepared.CacheKey, out var bucket))
            {
                bucket = (prepared, new List<int>());
                groupsByCacheKey[prepared.CacheKey] = bucket;
            }
            bucket.RowIndices.Add(rowIdx);
        }

        var uniqueItems = groupsByCacheKey.Values.ToList();
        var batchSize = Math.Max(1, Math.Min(25, settings.Translation.BatchSize));
        var totalBatches = (uniqueItems.Count + batchSize - 1) / batchSize;

        for (var b = 0; b < totalBatches; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = uniqueItems.Skip(b * batchSize).Take(batchSize).ToList();
            var hints = glossaryMode == GlossaryConstraintModes.PromptHints && !matcher.IsEmpty
                ? matcher.FindRelevantTerms(slice.Select(x => x.Prepared.FinalProtectedText), 40)
                : null;

            var requests = slice.Select((entry, idx) => new TranslationRequestItem(
                $"R{idx}",
                entry.Prepared.FinalProtectedText,
                null,
                null,
                null,
                idx == 0 && hints is not null && hints.Count > 0 ? hints : null)).ToArray();

            var results = await provider.TranslateAsync(requests, settings, cancellationToken).ConfigureAwait(false);
            foreach (var res in results)
            {
                if (!res.Success || string.IsNullOrWhiteSpace(res.TranslatedText)) continue;
                if (!res.Id.StartsWith("R", StringComparison.Ordinal) ||
                    !int.TryParse(res.Id.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var localIdx) ||
                    localIdx < 0 || localIdx >= slice.Count)
                {
                    continue;
                }

                var (prepared, rowIndices) = slice[localIdx];
                if (!TextTranslationPipeline.TryRestoreAllTokens(
                        res.TranslatedText!,
                        prepared.FormatTokens,
                        prepared.TermTokens,
                        glossarySvc,
                        out var restored,
                        out _))
                {
                    continue;
                }

                foreach (var rowIdx in rowIndices)
                {
                    var row = updated[rowIdx];
                    var formatted = DrawingStandardFormatter.Format(
                        restored,
                        settings.Provider.TargetLanguage,
                        settings.Translation.DrawingStandard,
                        settings.Translation.UsUppercaseStyle,
                        row.IsMText);
                    updated[rowIdx] = row with { PreFilledTranslation = formatted, Note = "AI初译(待审校)" };
                }
            }

            onProgress?.Invoke(b + 1, totalBatches);
        }

        return updated;
    }

    public static void WriteExportWorkbook(string filePath, IReadOnlyList<RoundtripExportRow> rows)
    {
        var tableRows = new List<string[]>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            tableRows.Add(new[]
            {
                (i + 1).ToString(CultureInfo.InvariantCulture),
                r.SpaceOrBlock,
                r.Layer,
                r.ObjectType,
                r.Token,
                r.SourceHash,
                Math.Round(r.TextHeight, 3).ToString("0.###", CultureInfo.InvariantCulture),
                TranslationHistoryService.FormatForDisplay(r.RawSourceContent, r.SupportsMultiLine),
                TranslationHistoryService.FormatForDisplay(r.PreFilledTranslation, r.SupportsMultiLine),
                r.Note
            });
        }

        ExcelXlsxExporter.ExportTable(
            filePath,
            "CAD译文离线审校表",
            WorkbookHeaders,
            WorkbookColumnWidths,
            tableRows,
            centeredColumns: new HashSet<int> { 0, 4, 5, 6 });
    }

    public static RoundtripImportSummary ImportWorkbookToDocument(
        Document document,
        string filePath,
        AppSettings settings,
        bool skipSourceChangedConflicts = true)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            throw new InvalidOperationException("当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再导入回填。");
        }

        var sheet = ExcelXlsxReader.ReadFirstSheet(filePath);
        if (sheet.Rows.Count == 0)
        {
            return new RoundtripImportSummary(0, 0, 0, 0, 0, new[] { "Excel 工作表中没有数据行。" });
        }

        var tokenCol = FindColumn(sheet.Headers, "定位令牌", "token", "句柄") ?? 4;
        var hashCol = FindColumn(sheet.Headers, "校验码", "hash") ?? 5;
        var heightCol = FindColumn(sheet.Headers, "字高", "height") ?? 6;
        var targetCol = FindColumn(sheet.Headers, "审定译文", "译文", "translated", "target") ?? 8;

        var applied = 0;
        var skippedEmpty = 0;
        var conflicts = 0;
        var missing = 0;
        var warnings = new List<string>();
        var committedHistory = new List<TranslationHistoryEntry>();
        var verifiedTmPairs = new List<(string Source, string Target)>();
        var penetratedBlockDefIds = new HashSet<ObjectId>();
        var touchedTables = new Dictionary<ObjectId, Table>();
        var bilingualClonedTables = new Dictionary<string, (Table ClonedTable, string DstLayer, string OrigLayer)>(StringComparer.OrdinalIgnoreCase);

        var layout = settings.Layout;
        var outputMode = TranslationOutputModes.Normalize(settings.Translation.OutputMode);
        var srcLang = settings.Provider.SourceLanguage;
        var dstLang = settings.Provider.TargetLanguage;
        var now = DateTimeOffset.Now;

        using (document.LockDocument())
        using (var outer = document.Database.TransactionManager.StartTransaction())
        {
            foreach (var row in sheet.Rows)
            {
                var token = GetCell(row, tokenCol).Trim();
                var expectedHash = GetCell(row, hashCol).Trim();
                var rawHeightText = GetCell(row, heightCol).Trim();
                var rawTargetDisplay = GetCell(row, targetCol);
                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(rawTargetDisplay))
                {
                    skippedEmpty++;
                    continue;
                }

                if (token.StartsWith("E:", StringComparison.OrdinalIgnoreCase))
                {
                    var handleStr = token.Substring(2).Trim();
                    if (!TryResolveHandle(document.Database, handleStr, out var objId) || objId.IsErased)
                    {
                        missing++;
                        continue;
                    }

                    var snap = CadTextAccess.Read(outer, objId);
                    if (snap is null)
                    {
                        missing++;
                        continue;
                    }

                    if (skipSourceChangedConflicts &&
                        !string.IsNullOrWhiteSpace(expectedHash) &&
                        !string.Equals(snap.SourceHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts++;
                        continue;
                    }

                    var candidateCad = TranslationHistoryService.ConvertDisplayToCadText(rawTargetDisplay, snap.SupportsMultiLine);
                    if (string.Equals(candidateCad.Trim(), snap.SourceContent.Trim(), StringComparison.Ordinal))
                    {
                        skippedEmpty++;
                        continue;
                    }

                    double? heightOverride = null;
                    if (TextStyleAdjustCalculator.TryParsePreviewHeight(rawHeightText, out var parsedH, out var restoreOrig) &&
                        !restoreOrig && Math.Abs(parsedH - snap.TextHeight) > 0.002)
                    {
                        heightOverride = parsedH;
                    }

                    var finalCad = CadTextFilter.FormatOutput(snap.SourceContent, candidateCad, snap.SupportsMultiLine, outputMode);
                    if (snap.IsMText && !MTextFormatProtector.HasBalancedBraces(finalCad))
                    {
                        warnings.Add($"跳过 {token}：多行译文花括号 {{}} 不配对。");
                        continue;
                    }

                    if (outputMode == TranslationOutputModes.BilingualSeparateLayer)
                    {
                        if (BilingualLayerNaming.IsSourceTextLayer(snap.Layer) ||
                            BilingualLayerNaming.IsTranslatedTextLayer(snap.Layer))
                        {
                            warnings.Add($"跳过 {token}：实体已位于双语专层（{snap.Layer}），避免重复嵌套分图层。");
                            continue;
                        }

                        if (BilingualLayerService.TryWriteSingleEntityToSeparateLayer(
                                outer,
                                document.Database,
                                snap,
                                finalCad,
                                dstLang,
                                layout,
                                heightOverride,
                                out var clonedH,
                                out var dstLayer,
                                out var origLayer,
                                out var written,
                                out var sepErr))
                        {
                            committedHistory.Add(new TranslationHistoryEntry
                            {
                                Timestamp = now,
                                Command = "CADTRANSLATEIMPORT",
                                SourceLanguage = srcLang,
                                TargetLanguage = dstLang,
                                OutputMode = outputMode,
                                Kind = HistoryEntryKinds.BilingualClonedEntity,
                                EntityType = snap.ObjectType,
                                Layer = dstLayer,
                                OriginalLayer = origLayer,
                                TargetHandle = clonedH,
                                SourceEntityHandle = snap.Handle,
                                SourceContent = snap.SourceContent,
                                InitialTranslatedContent = written,
                                CurrentTranslatedContent = written,
                                SupportsMultiLine = snap.SupportsMultiLine,
                                IsMText = snap.IsMText,
                                IsDimension = snap.IsDimension,
                                Status = HistoryEntryStatuses.Edited
                            });
                            verifiedTmPairs.Add((snap.SourceContent, candidateCad));
                            applied++;
                        }
                        else if (!string.IsNullOrWhiteSpace(sepErr))
                        {
                            warnings.Add($"跳过 {token}：{sepErr}");
                        }
                    }
                    else
                    {
                        CadTextAccess.Write(outer, document.Database, snap, finalCad, layout, heightOverride);
                        var written = CadTextAccess.Read(outer, objId)?.SourceContent ?? finalCad;
                        if (snap.OwnerId.IsValid) penetratedBlockDefIds.Add(snap.OwnerId);
                        committedHistory.Add(new TranslationHistoryEntry
                        {
                            Timestamp = now,
                            Command = "CADTRANSLATEIMPORT",
                            SourceLanguage = srcLang,
                            TargetLanguage = dstLang,
                            OutputMode = outputMode,
                            Kind = HistoryEntryKinds.SingleEntity,
                            EntityType = snap.ObjectType,
                            Layer = snap.Layer,
                            TargetHandle = snap.Handle,
                            SourceContent = snap.SourceContent,
                            InitialTranslatedContent = written,
                            CurrentTranslatedContent = written,
                            SupportsMultiLine = snap.SupportsMultiLine,
                            IsMText = snap.IsMText,
                            IsDimension = snap.IsDimension,
                            OriginalWidthFactor = snap.WidthFactor,
                            OriginalHeight = snap.TextHeight,
                            OriginalLayoutWidth = snap.LayoutWidth,
                            Status = HistoryEntryStatuses.Edited
                        });
                        verifiedTmPairs.Add((snap.SourceContent, candidateCad));
                        applied++;
                    }
                }
                else if (token.StartsWith("T:", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = token.Split(':');
                    if (parts.Length < 4 ||
                        !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tRow) ||
                        !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tCol))
                    {
                        missing++;
                        continue;
                    }

                    if (!TryResolveHandle(document.Database, parts[1], out var tblId) || tblId.IsErased ||
                        outer.GetObject(tblId, OpenMode.ForWrite, false) is not Table srcTable ||
                        tRow < 0 || tRow >= srcTable.Rows.Count || tCol < 0 || tCol >= srcTable.Columns.Count)
                    {
                        missing++;
                        continue;
                    }

                    var srcCell = srcTable.Cells[tRow, tCol];
                    var origCellText = srcCell.TextString ?? string.Empty;
                    if (skipSourceChangedConflicts &&
                        !string.IsNullOrWhiteSpace(expectedHash) &&
                        !string.Equals(AuditLogger.Hash(origCellText), expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts++;
                        continue;
                    }

                    var candidateCad = TranslationHistoryService.ConvertDisplayToCadText(rawTargetDisplay, supportsMultiLine: true);
                    if (string.Equals(candidateCad.Trim(), origCellText.Trim(), StringComparison.Ordinal))
                    {
                        skippedEmpty++;
                        continue;
                    }

                    var finalVal = CadTextFilter.FormatOutput(origCellText, candidateCad, supportsMultiLine: true, outputMode);
                    if (!MTextFormatProtector.HasBalancedBraces(finalVal))
                    {
                        warnings.Add($"跳过 {token}：表格单元格译文花括号 {{}} 不配对。");
                        continue;
                    }

                    Table writeTable = srcTable;
                    var isTableBilingualClone = outputMode == TranslationOutputModes.BilingualSeparateLayer;
                    if (isTableBilingualClone)
                    {
                        var tableHandleKey = srcTable.Handle.ToString();
                        if (!bilingualClonedTables.TryGetValue(tableHandleKey, out var clonedInfo))
                        {
                            var origLayer = string.IsNullOrWhiteSpace(srcTable.Layer) ? "0" : srcTable.Layer;
                            if (BilingualLayerNaming.IsSourceTextLayer(origLayer) || BilingualLayerNaming.IsTranslatedTextLayer(origLayer))
                            {
                                warnings.Add($"跳过 {token}：表格已位于双语专层（{origLayer}）。");
                                continue;
                            }
                            if (!srcTable.OwnerId.IsValid || outer.GetObject(srcTable.OwnerId, OpenMode.ForWrite, false) is not BlockTableRecord ownerBtr)
                            {
                                warnings.Add($"跳过 {token}：无法打开表格所属空间容器。");
                                continue;
                            }

                            var (srcLayer, dstLayer) = BilingualLayerNaming.BuildLayerPair(origLayer, dstLang);
                            BilingualLayerService.EnsureDerivedLayer(outer, document.Database, origLayer, srcLayer, 0);
                            BilingualLayerService.EnsureDerivedLayer(outer, document.Database, origLayer, dstLayer, layout.BilingualTranslatedLayerColorIndex);

                            srcTable.Layer = srcLayer;
                            srcTable.RecordGraphicsModified(true);
                            var clonedTable = (Table)srcTable.Clone();
                            clonedTable.Layer = dstLayer;
                            ownerBtr.AppendEntity(clonedTable);
                            outer.AddNewlyCreatedDBObject(clonedTable, true);
                            if (layout.OffsetTranslatedLayerVertically)
                            {
                                try
                                {
                                    var tblH = Math.Max(10.0, srcTable.Height);
                                    clonedTable.TransformBy(Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(
                                        new Autodesk.AutoCAD.Geometry.Vector3d(0, -tblH * 1.08, 0)));
                                }
                                catch { }
                            }

                            clonedInfo = (clonedTable, dstLayer, origLayer);
                            bilingualClonedTables[tableHandleKey] = clonedInfo;
                            committedHistory.Add(new TranslationHistoryEntry
                            {
                                Timestamp = now,
                                Command = "CADTRANSLATEIMPORT",
                                SourceLanguage = srcLang,
                                TargetLanguage = dstLang,
                                OutputMode = outputMode,
                                Kind = HistoryEntryKinds.BilingualClonedTable,
                                EntityType = "TABLE (双语译文层)",
                                Layer = dstLayer,
                                OriginalLayer = origLayer,
                                TargetHandle = clonedTable.Handle.ToString(),
                                SourceEntityHandle = srcTable.Handle.ToString(),
                                SourceContent = $"[表格 {srcTable.Rows.Count}×{srcTable.Columns.Count}]",
                                InitialTranslatedContent = $"[表格译文层导入]",
                                CurrentTranslatedContent = $"[表格译文层导入]",
                                SupportsMultiLine = true,
                                IsMText = true,
                                Status = HistoryEntryStatuses.Edited
                            });
                        }

                        writeTable = clonedInfo.ClonedTable;
                    }

                    var writeCell = writeTable.Cells[tRow, tCol];
                    writeCell.TextString = finalVal;
                    if (TextStyleAdjustCalculator.TryParsePreviewHeight(rawHeightText, out var parsedCellH, out var restoreCellOrig) &&
                        !restoreCellOrig && parsedCellH > 0.05)
                    {
                        writeCell.TextHeight = parsedCellH;
                    }
                    touchedTables[writeTable.ObjectId] = writeTable;

                    if (!isTableBilingualClone)
                    {
                        committedHistory.Add(new TranslationHistoryEntry
                        {
                            Timestamp = now,
                            Command = "CADTRANSLATEIMPORT",
                            SourceLanguage = srcLang,
                            TargetLanguage = dstLang,
                            OutputMode = outputMode,
                            Kind = HistoryEntryKinds.TableCell,
                            EntityType = $"TABLE [R{tRow + 1},C{tCol + 1}]",
                            Layer = writeTable.Layer ?? "0",
                            TargetHandle = writeTable.Handle.ToString(),
                            TableRow = tRow,
                            TableColumn = tCol,
                            SourceContent = origCellText,
                            InitialTranslatedContent = finalVal,
                            CurrentTranslatedContent = finalVal,
                            SupportsMultiLine = true,
                            IsMText = true,
                            Status = HistoryEntryStatuses.Edited
                        });
                    }

                    verifiedTmPairs.Add((origCellText, candidateCad));
                    applied++;
                }
            }

            // 批量刷新所有已修改表格（每张表仅执行一次 GenerateLayout，大幅提升大表格回填性能）
            foreach (var tbl in touchedTables.Values)
            {
                try { tbl.GenerateLayout(); } catch { }
                tbl.RecordGraphicsModified(true);
            }

            // 标记受穿透图块修改影响的全部图块实例
            foreach (var btrId in penetratedBlockDefIds)
            {
                try
                {
                    if (!btrId.IsValid || btrId.IsErased) continue;
                    if (outer.GetObject(btrId, OpenMode.ForRead, false) is not BlockTableRecord btr || btr.IsLayout) continue;
                    foreach (ObjectId refId in btr.GetBlockReferenceIds(true, false))
                    {
                        if (!refId.IsValid || refId.IsErased) continue;
                        if (outer.GetObject(refId, OpenMode.ForWrite, false) is BlockReference br)
                        {
                            br.RecordGraphicsModified(true);
                        }
                    }
                }
                catch { }
            }

            outer.Commit();
        }

        if (applied > 0)
        {
            try { document.Editor.Regen(); } catch { }
        }

        if (committedHistory.Count > 0)
        {
            try
            {
                var identity = TranslationHistoryApplier.ResolveIdentity(document);
                TranslationHistoryService.Default.AppendEntries(identity, committedHistory);
            }
            catch { }
        }

        if (verifiedTmPairs.Count > 0)
        {
            try
            {
                TranslationMemoryService.Default.RecordBatch(
                    verifiedTmPairs,
                    srcLang,
                    dstLang,
                    settings.Translation.DrawingStandard,
                    settings.Translation.Discipline,
                    isVerified: true);
            }
            catch { }
        }

        return new RoundtripImportSummary(sheet.Rows.Count, applied, skippedEmpty, conflicts, missing, warnings);
    }

    public static List<ObjectId> CollectAllDrawingCandidateIds(Transaction transaction, Database database)
    {
        var ids = new List<ObjectId>();
        var blockTable = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
        foreach (ObjectId btrId in blockTable)
        {
            if (!btrId.IsValid || btrId.IsErased) continue;
            if (transaction.GetObject(btrId, OpenMode.ForRead, false) is not BlockTableRecord btr) continue;
            if (!btr.IsLayout || btr.IsFromExternalReference || btr.IsFromOverlayReference) continue;

            foreach (ObjectId entId in btr)
            {
                if (entId.IsValid && !entId.IsErased)
                {
                    ids.Add(entId);
                }
            }
        }
        return ids;
    }

    internal static string ResolveOwnerSpaceLabel(Transaction tx, ObjectId ownerId, Dictionary<ObjectId, string> cache)
    {
        if (!ownerId.IsValid) return "模型空间";
        if (cache.TryGetValue(ownerId, out var cached)) return cached;

        var label = "模型空间";
        try
        {
            if (tx.GetObject(ownerId, OpenMode.ForRead, false) is BlockTableRecord btr)
            {
                if (string.Equals(btr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase))
                {
                    label = "模型空间";
                }
                else if (btr.IsLayout && btr.LayoutId.IsValid &&
                         tx.GetObject(btr.LayoutId, OpenMode.ForRead, false) is Layout layout)
                {
                    label = $"布局:{layout.LayoutName}";
                }
                else
                {
                    label = $"图块:{btr.Name}";
                }
            }
        }
        catch { }

        cache[ownerId] = label;
        return label;
    }

    private static (string PreFill, string Note) TryResolveOfflineMatch(
        string rawSource,
        bool isMText,
        AppSettings settings,
        GlossaryService.GlossaryMatcher matcher)
    {
        if (RebarNotationConverter.TryTranslatePureRebarFastPath(
                rawSource,
                isMText: isMText,
                settings.Provider.SourceLanguage,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                settings.Translation.UsUppercaseStyle,
                out var rebarHit,
                settings.Translation.Discipline))
        {
            var formatted = DrawingStandardFormatter.Format(
                rebarHit,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                settings.Translation.UsUppercaseStyle,
                isMText: isMText);
            return (formatted, "配筋标准直译");
        }

        if (settings.Translation.UseTranslationMemory &&
            TranslationMemoryService.Default.TryLookup(
                rawSource,
                settings.Provider.SourceLanguage,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                out var tmHit,
                out var verified))
        {
            var formatted = DrawingStandardFormatter.Format(
                tmHit,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                settings.Translation.UsUppercaseStyle,
                isMText: isMText);
            return (formatted, verified ? "记忆库(人工审定)" : "记忆库(自动缓存)");
        }

        if (settings.Translation.UseExactGlossaryFastPath && matcher.TryExactMatch(rawSource, out var glossaryHit))
        {
            var formatted = DrawingStandardFormatter.Format(
                glossaryHit,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                settings.Translation.UsUppercaseStyle,
                isMText: isMText);
            return (formatted, "专业词库精确匹配");
        }

        return (string.Empty, "待翻译/审校");
    }

    private static int? FindColumn(IReadOnlyList<string> headers, params string[] keywords)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            var h = headers[i] ?? string.Empty;
            foreach (var kw in keywords)
            {
                if (RuntimeCompatibility.Contains(h, kw, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }
        return null;
    }

    private static string GetCell(string[] row, int index) =>
        index >= 0 && index < row.Length ? (row[index] ?? string.Empty) : string.Empty;

    private static bool TryResolveHandle(Database database, string handleText, out ObjectId objectId)
    {
        objectId = ObjectId.Null;
        if (!long.TryParse(handleText.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var val))
        {
            return false;
        }
        return database.TryGetObjectId(new Handle(val), out objectId);
    }
}
