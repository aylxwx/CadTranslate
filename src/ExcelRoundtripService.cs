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
                !CadTextFilter.NeedsTranslation(snap.SourceContent, snap.IsMText, settings.Provider.SourceLanguage, settings.Translation.SkipNonTranslatableCodes))
            {
                continue;
            }

            var token = $"E:{snap.Handle}";
            if (!seenTokens.Add(token)) continue;

            var spaceLabel = !string.IsNullOrWhiteSpace(snap.OwnerBlockName)
                ? $"图块:{snap.OwnerBlockName}"
                : ResolveOwnerSpaceLabel(tx, snap.OwnerId, spaceNameCache);

            var (preFill, note) = TryResolveOfflineMatch(snap.SourceContent, settings, matcher);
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
                        !CadTextFilter.NeedsTranslation(raw, isMText: true, settings.Provider.SourceLanguage, settings.Translation.SkipNonTranslatableCodes))
                    {
                        continue;
                    }

                    var token = $"T:{table.Handle}:{r}:{c}";
                    if (!seenTokens.Add(token)) continue;

                    var cellHeight = cell.TextHeight.HasValue && cell.TextHeight.Value > 0.001 ? cell.TextHeight.Value : 2.5;
                    var (preFill, note) = TryResolveOfflineMatch(raw, settings, matcher);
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

        // 按相同原文去重后分批发送，成倍减少请求耗时与 Token
        var groupsByProtected = new Dictionary<string, List<(int RowIdx, IReadOnlyDictionary<string, string> FormatTokens)>>(StringComparer.Ordinal);
        foreach (var rowIdx in pendingIndices)
        {
            var row = updated[rowIdx];
            var (prot, fmtTokens) = MTextFormatProtector.Protect(row.RawSourceContent, row.IsMText);
            if (!groupsByProtected.TryGetValue(prot, out var bucket))
            {
                bucket = new List<(int, IReadOnlyDictionary<string, string>)>();
                groupsByProtected[prot] = bucket;
            }
            bucket.Add((rowIdx, fmtTokens));
        }

        var uniqueKeys = groupsByProtected.Keys.ToList();
        var batchSize = Math.Max(1, Math.Min(25, settings.Translation.BatchSize));
        var totalBatches = (uniqueKeys.Count + batchSize - 1) / batchSize;

        for (var b = 0; b < totalBatches; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = uniqueKeys.Skip(b * batchSize).Take(batchSize).ToList();
            var hints = glossaryMode == GlossaryConstraintModes.PromptHints && !matcher.IsEmpty
                ? matcher.FindRelevantTerms(slice, 40)
                : null;

            var requests = slice.Select((text, idx) => new TranslationRequestItem(
                $"R{idx}",
                text,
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

                var key = slice[localIdx];
                foreach (var (rowIdx, fmtTokens) in groupsByProtected[key])
                {
                    var row = updated[rowIdx];
                    if (MTextFormatProtector.TryRestore(res.TranslatedText!, fmtTokens, out var restored, out _) && restored is not null)
                    {
                        var formatted = DrawingStandardFormatter.Format(
                            restored,
                            settings.Provider.TargetLanguage,
                            settings.Translation.DrawingStandard,
                            settings.Translation.UsUppercaseStyle,
                            row.IsMText);
                        updated[rowIdx] = row with { PreFilledTranslation = formatted, Note = "AI初译(待审校)" };
                    }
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
        var sourceCol = FindColumn(sheet.Headers, "原文", "source") ?? 7;
        var targetCol = FindColumn(sheet.Headers, "审定译文", "译文", "translated", "target") ?? 8;

        var applied = 0;
        var skippedEmpty = 0;
        var conflicts = 0;
        var missing = 0;
        var warnings = new List<string>();
        var committedHistory = new List<TranslationHistoryEntry>();
        var verifiedTmPairs = new List<(string Source, string Target)>();
        var penetratedBlockDefIds = new HashSet<ObjectId>();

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
                    if (outputMode == TranslationOutputModes.BilingualSeparateLayer)
                    {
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
                                out _))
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
                        outer.GetObject(tblId, OpenMode.ForWrite, false) is not Table table ||
                        tRow < 0 || tRow >= table.Rows.Count || tCol < 0 || tCol >= table.Columns.Count)
                    {
                        missing++;
                        continue;
                    }

                    var liveCell = table.Cells[tRow, tCol];
                    var origCellText = liveCell.TextString ?? string.Empty;
                    if (skipSourceChangedConflicts &&
                        !string.IsNullOrWhiteSpace(expectedHash) &&
                        !string.Equals(AuditLogger.Hash(origCellText), expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts++;
                        continue;
                    }

                    var candidateCad = TranslationHistoryService.ConvertDisplayToCadText(rawTargetDisplay, supportsMultiLine: true);
                    var finalVal = CadTextFilter.FormatOutput(origCellText, candidateCad, supportsMultiLine: true, outputMode);
                    liveCell.TextString = finalVal;
                    if (TextStyleAdjustCalculator.TryParsePreviewHeight(rawHeightText, out var parsedCellH, out var restoreCellOrig) &&
                        !restoreCellOrig && parsedCellH > 0.05)
                    {
                        liveCell.TextHeight = parsedCellH;
                    }
                    table.GenerateLayout();
                    table.RecordGraphicsModified(true);

                    committedHistory.Add(new TranslationHistoryEntry
                    {
                        Timestamp = now,
                        Command = "CADTRANSLATEIMPORT",
                        SourceLanguage = srcLang,
                        TargetLanguage = dstLang,
                        OutputMode = outputMode,
                        Kind = HistoryEntryKinds.TableCell,
                        EntityType = $"TABLE [R{tRow + 1},C{tCol + 1}]",
                        Layer = table.Layer ?? "0",
                        TargetHandle = table.Handle.ToString(),
                        TableRow = tRow,
                        TableColumn = tCol,
                        SourceContent = origCellText,
                        InitialTranslatedContent = finalVal,
                        CurrentTranslatedContent = finalVal,
                        SupportsMultiLine = true,
                        IsMText = true,
                        Status = HistoryEntryStatuses.Edited
                    });
                    verifiedTmPairs.Add((origCellText, candidateCad));
                    applied++;
                }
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
        AppSettings settings,
        GlossaryService.GlossaryMatcher matcher)
    {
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
                isMText: true);
            return (formatted, verified ? "记忆库(人工审定)" : "记忆库(自动缓存)");
        }

        if (settings.Translation.UseExactGlossaryFastPath && matcher.TryExactMatch(rawSource, out var glossaryHit))
        {
            var formatted = DrawingStandardFormatter.Format(
                glossaryHit,
                settings.Provider.TargetLanguage,
                settings.Translation.DrawingStandard,
                settings.Translation.UsUppercaseStyle,
                isMText: true);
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
