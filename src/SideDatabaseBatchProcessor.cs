using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Threading;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadTranslate;

public sealed record BatchTranslationJobOptions(
    string SourceFolder,
    bool IncludeSubfolders,
    bool OverwriteWithBackup,
    string OutputFolder,
    bool AutoFixShxFontRisks,
    AppSettings Settings);

public sealed record BatchFileResult(
    string FileName,
    string RelativePath,
    string OutputPath,
    bool Success,
    int AppliedTextCount,
    int AppliedTableCellCount,
    int FixedFontStyleCount,
    double ElapsedSeconds,
    string StatusMessage);

public sealed record BatchJobSummary(
    int TotalFiles,
    int SucceededFiles,
    int FailedFiles,
    int UniquePhrasesCount,
    int MemoryAndGlossaryHits,
    int ApiTranslatedPhrases,
    int TotalAppliedItems,
    string OutputDirectory,
    string ReportExcelPath,
    IReadOnlyList<BatchFileResult> FileResults);

/// <summary>
/// 多 DWG 文件夹后台免开图批量翻译流水线（基于 Side Database: new Database(false, true) + ReadDwgFile）：
/// - 严格遵循 ObjectARX 线程亲和性：所有 Database 读取/写回/SaveAs 均在主 UI Dispatcher 分片调度，大模型网络请求在后台并发执行；
/// - 跨图纸全局去重合批：50 张图纸中重复出现的同一句说明或图签仅请求 1 次大模型（优先 0ms 命中持久记忆库与专业词库）；
/// - 默认安全另存至 &lt;源目录&gt;_Translated 并保持原 DWG 文件版本号不变，自动输出《批量翻译汇总报告.xlsx》。
/// </summary>
public static class SideDatabaseBatchProcessor
{
    public static async Task<BatchJobSummary> RunBatchAsync(
        Dispatcher cadDispatcher,
        BatchTranslationJobOptions options,
        Action<string, int, int>? progressCallback,
        CancellationToken cancellationToken)
    {
        var settings = options.Settings;
        ProviderValidation.ValidateAndGetApiKey(settings);

        if (!Directory.Exists(options.SourceFolder))
        {
            throw new DirectoryNotFoundException($"源文件夹不存在：{options.SourceFolder}");
        }

        var searchOpt = options.IncludeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var dwgFiles = Directory.GetFiles(options.SourceFolder, "*.dwg", searchOpt)
            .Where(p =>
                !RuntimeCompatibility.Contains(p, "_Translated", StringComparison.OrdinalIgnoreCase) &&
                !RuntimeCompatibility.Contains(p, "_Backup", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (dwgFiles.Length == 0)
        {
            throw new InvalidOperationException("所选文件夹内未找到待处理的 .dwg 文件。");
        }

        var outputRoot = options.OverwriteWithBackup
            ? options.SourceFolder
            : (string.IsNullOrWhiteSpace(options.OutputFolder) ? options.SourceFolder.TrimEnd('\\', '/') + "_Translated" : options.OutputFolder);
        Directory.CreateDirectory(outputRoot);

        var glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        var glossaryMatcher = new GlossaryService().LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            glossaryMode != GlossaryConstraintModes.Off,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);
        var usePlaceholderLock = glossaryMode == GlossaryConstraintModes.PlaceholderLock && glossaryMatcher is not null && !glossaryMatcher.IsEmpty;
        var allowExactFast = settings.Translation.UseExactGlossaryFastPath && glossaryMode != GlossaryConstraintModes.Off && glossaryMatcher is not null && !glossaryMatcher.IsEmpty;

        // ==================== 阶段 1：逐张免开图扫描收集全局唯一待译短语 ====================
        var filePlans = new List<DwgPendingPlan>(dwgFiles.Length);
        var uniqueProtectedTexts = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < dwgFiles.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dwgPath = dwgFiles[i];
            var shortName = Path.GetFileName(dwgPath);
            progressCallback?.Invoke($"[阶段 1/3 扫描图纸] ({i + 1}/{dwgFiles.Length}) {shortName}", i, dwgFiles.Length * 3);

            var plan = await cadDispatcher.InvokeAsync(() =>
                ExtractDwgPlanOnCadThread(dwgPath, settings, glossaryMatcher, usePlaceholderLock));
            filePlans.Add(plan);

            if (plan.ReadError is null)
            {
                foreach (var item in plan.TextItems)
                {
                    uniqueProtectedTexts.Add(item.ProtectedText);
                }
                foreach (var cell in plan.TableCells)
                {
                    uniqueProtectedTexts.Add(cell.ProtectedText);
                }
            }

            await Task.Yield();
        }

        // ==================== 阶段 2：跨图纸全局去重（记忆库 + 词库 + 并发大模型） ====================
        var globalTranslations = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var pendingForApi = new List<string>();
        var localHitCount = 0;

        foreach (var protectedText in uniqueProtectedTexts)
        {
            if (settings.Translation.UseTranslationMemory &&
                !RuntimeCompatibility.Contains(protectedText, MTextFormatProtector.TokenPrefix, StringComparison.Ordinal) &&
                TranslationMemoryService.Default.TryLookup(
                    protectedText,
                    settings.Provider.SourceLanguage,
                    settings.Provider.TargetLanguage,
                    settings.Translation.DrawingStandard,
                    out var tmVerified,
                    out var isVerified) && isVerified)
            {
                globalTranslations[protectedText] = tmVerified;
                localHitCount++;
                continue;
            }

            if (allowExactFast && glossaryMatcher!.TryExactMatch(protectedText, out var exactHit))
            {
                globalTranslations[protectedText] = exactHit;
                localHitCount++;
                continue;
            }

            if (settings.Translation.UseTranslationMemory &&
                !RuntimeCompatibility.Contains(protectedText, MTextFormatProtector.TokenPrefix, StringComparison.Ordinal) &&
                TranslationMemoryService.Default.TryLookup(
                    protectedText,
                    settings.Provider.SourceLanguage,
                    settings.Provider.TargetLanguage,
                    settings.Translation.DrawingStandard,
                    out var tmAuto,
                    out _))
            {
                globalTranslations[protectedText] = tmAuto;
                localHitCount++;
                continue;
            }

            pendingForApi.Add(protectedText);
        }

        var apiTranslatedCount = 0;
        if (pendingForApi.Count > 0)
        {
            var provider = TranslationProviderFactory.Create(settings);
            var batchSize = Math.Max(1, Math.Min(30, settings.Translation.BatchSize));
            var chunks = new List<List<string>>();
            for (var idx = 0; idx < pendingForApi.Count; idx += batchSize)
            {
                chunks.Add(pendingForApi.GetRange(idx, Math.Min(batchSize, pendingForApi.Count - idx)));
            }

            var maxConcurrency = Math.Max(1, Math.Min(8, settings.Translation.MaxConcurrentRequests));
            using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            var doneChunks = 0;
            var newTmPairs = new ConcurrentBag<(string Source, string Target)>();

            var tasks = chunks.Select(async chunk =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var hints = glossaryMode == GlossaryConstraintModes.PromptHints && glossaryMatcher is not null && !glossaryMatcher.IsEmpty
                        ? glossaryMatcher.FindRelevantTerms(chunk, 40)
                        : null;

                    var reqItems = chunk.Select((txt, idx) => new TranslationRequestItem(
                        $"B{idx}",
                        txt,
                        null,
                        null,
                        null,
                        idx == 0 && hints is not null && hints.Count > 0 ? hints : null)).ToArray();

                    var resp = await ExecuteWithRetryAsync(provider, reqItems, settings, cancellationToken).ConfigureAwait(false);
                    for (var k = 0; k < reqItems.Length; k++)
                    {
                        var matched = resp.FirstOrDefault(r => r.Id == reqItems[k].Id);
                        if (matched is not null && matched.Success && !string.IsNullOrWhiteSpace(matched.TranslatedText))
                        {
                            var cleaned = matched.TranslatedText!.Trim();
                            globalTranslations[chunk[k]] = cleaned;
                            Interlocked.Increment(ref apiTranslatedCount);
                            if (!RuntimeCompatibility.Contains(chunk[k], MTextFormatProtector.TokenPrefix, StringComparison.Ordinal) &&
                                !RuntimeCompatibility.Contains(chunk[k], "[[T", StringComparison.Ordinal))
                            {
                                newTmPairs.Add((chunk[k], cleaned));
                            }
                        }
                    }

                    var finished = Interlocked.Increment(ref doneChunks);
                    progressCallback?.Invoke(
                        $"[阶段 2/3 全局去重翻译] 批次 {finished}/{chunks.Count}（唯一词句 {uniqueProtectedTexts.Count} 条，本地秒中 {localHitCount} 条）",
                        dwgFiles.Length + (int)((double)finished / chunks.Count * dwgFiles.Length),
                        dwgFiles.Length * 3);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (settings.Translation.UseTranslationMemory && !newTmPairs.IsEmpty)
            {
                try
                {
                    TranslationMemoryService.Default.RecordBatch(
                        newTmPairs.ToArray(),
                        settings.Provider.SourceLanguage,
                        settings.Provider.TargetLanguage,
                        settings.Translation.DrawingStandard,
                        settings.Translation.Discipline,
                        isVerified: false,
                        projectTag: Path.GetFileName(options.SourceFolder.TrimEnd('\\', '/')));
                }
                catch { }
            }
        }

        // ==================== 阶段 3：逐张写回、可选字体修复并安全保存 ====================
        var results = new List<BatchFileResult>(filePlans.Count);
        for (var i = 0; i < filePlans.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = filePlans[i];
            var shortName = Path.GetFileName(plan.SourcePath);
            progressCallback?.Invoke(
                $"[阶段 3/3 写回保存] ({i + 1}/{filePlans.Count}) {shortName}",
                dwgFiles.Length * 2 + i + 1,
                dwgFiles.Length * 3);

            var fileResult = await cadDispatcher.InvokeAsync(() =>
                ApplyAndSaveDwgOnCadThread(plan, options, outputRoot, globalTranslations));
            results.Add(fileResult);
            await Task.Yield();
        }

        var reportPath = Path.Combine(outputRoot, $"批量翻译汇总报告_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
        try
        {
            WriteBatchSummaryExcel(reportPath, options, results, uniqueProtectedTexts.Count, localHitCount, apiTranslatedCount);
        }
        catch { }

        return new BatchJobSummary(
            TotalFiles: results.Count,
            SucceededFiles: results.Count(x => x.Success),
            FailedFiles: results.Count(x => !x.Success),
            UniquePhrasesCount: uniqueProtectedTexts.Count,
            MemoryAndGlossaryHits: localHitCount,
            ApiTranslatedPhrases: apiTranslatedCount,
            TotalAppliedItems: results.Sum(x => x.AppliedTextCount + x.AppliedTableCellCount),
            OutputDirectory: outputRoot,
            ReportExcelPath: reportPath,
            FileResults: results);
    }

    private static DwgPendingPlan ExtractDwgPlanOnCadThread(
        string dwgPath,
        AppSettings settings,
        GlossaryService.GlossaryMatcher? glossaryMatcher,
        bool usePlaceholderLock)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var db = new Database(false, true);
            db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, null);
            db.CloseInput(true);

            var textItems = new List<PendingEntityToken>();
            var tableCells = new List<PendingTableCellToken>();

            using var tx = db.TransactionManager.StartTransaction();
            var bt = (BlockTable)tx.GetObject(db.BlockTableId, OpenMode.ForRead);
            var spaces = DrawingQaService.CollectModelAndPaperSpaces(tx, db, bt);
            var candidateIds = new List<ObjectId>();
            var tableIds = new List<ObjectId>();

            foreach (var (spaceId, _, _) in spaces)
            {
                if (tx.GetObject(spaceId, OpenMode.ForRead, false) is not BlockTableRecord btr) continue;
                foreach (ObjectId entId in btr)
                {
                    if (!entId.IsValid || entId.IsErased) continue;
                    if (tx.GetObject(entId, OpenMode.ForRead, false) is not Entity ent) continue;
                    if (BilingualLayerNaming.IsSourceTextLayer(ent.Layer) ||
                        BilingualLayerNaming.IsTranslatedTextLayer(ent.Layer))
                    {
                        continue;
                    }

                    if (ent is Table)
                    {
                        tableIds.Add(entId);
                    }
                    else if (ent is DBText or MText or MLeader or Dimension or BlockReference)
                    {
                        candidateIds.Add(entId);
                    }
                }
            }

            var snapshots = CadTextAccess.ExtractFromIds(tx, candidateIds, settings.Translation, settings.Layout, out _);
            foreach (var snap in snapshots)
            {
                if (snap.HasFormatRisk ||
                    string.IsNullOrWhiteSpace(snap.SourceContent) ||
                    BilingualLayerNaming.IsSourceTextLayer(snap.Layer) ||
                    CadTextFilter.MatchesProtectedKeywords(snap.SourceContent, snap.OwnerBlockName, settings.Translation.ProtectedKeywords) ||
                    !CadTextFilter.NeedsTranslation(snap.SourceContent, snap.IsMText, settings.Provider.SourceLanguage, settings.Translation.SkipNonTranslatableCodes))
                {
                    continue;
                }

                var isDim = string.Equals(snap.ObjectType, "Dimension", StringComparison.OrdinalIgnoreCase);
                var (fmtProtected, fmtTokens) = MTextFormatProtector.Protect(snap.SourceContent, snap.IsMText, isDim);
                string finalProtected = fmtProtected;
                IReadOnlyDictionary<string, string> allTokens = fmtTokens;

                if (usePlaceholderLock && glossaryMatcher is not null)
                {
                    var (termProtected, termTokens) = glossaryMatcher.ProtectTerms(fmtProtected);
                    finalProtected = termProtected;
                    allTokens = fmtTokens.Concat(termTokens).ToDictionary(x => x.Key, x => x.Value);
                }

                textItems.Add(new PendingEntityToken(snap.Handle, snap.IsMText, snap.SupportsMultiLine, snap.SourceContent, finalProtected, allTokens));
            }

            foreach (var tableId in tableIds)
            {
                if (tx.GetObject(tableId, OpenMode.ForRead, false) is not Table table) continue;
                var visitedMerged = new HashSet<string>(StringComparer.Ordinal);
                var tableHandle = table.Handle.ToString();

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
                        if (string.IsNullOrWhiteSpace(raw) ||
                            cell.IsContentEditable == false ||
                            cell.IsLinked == true ||
                            !cell.FieldId.IsNull ||
                            RuntimeCompatibility.Contains(raw, "%<", StringComparison.Ordinal) ||
                            MTextFormatProtector.HasUnsupportedSyntax(raw) ||
                            !CadTextFilter.NeedsTranslation(raw, isMText: true, settings.Provider.SourceLanguage, settings.Translation.SkipNonTranslatableCodes))
                        {
                            continue;
                        }

                        var (fmtProtected, fmtTokens) = MTextFormatProtector.Protect(raw, isMText: true);
                        string finalProtected = fmtProtected;
                        IReadOnlyDictionary<string, string> allTokens = fmtTokens;
                        if (usePlaceholderLock && glossaryMatcher is not null)
                        {
                            var (termProtected, termTokens) = glossaryMatcher.ProtectTerms(fmtProtected);
                            finalProtected = termProtected;
                            allTokens = fmtTokens.Concat(termTokens).ToDictionary(x => x.Key, x => x.Value);
                        }

                        tableCells.Add(new PendingTableCellToken(tableHandle, r, c, raw, finalProtected, allTokens));
                    }
                }
            }

            tx.Commit();
            sw.Stop();
            return new DwgPendingPlan(dwgPath, textItems, tableCells, sw.Elapsed.TotalSeconds, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DwgPendingPlan(dwgPath, Array.Empty<PendingEntityToken>(), Array.Empty<PendingTableCellToken>(), sw.Elapsed.TotalSeconds, ex.Message);
        }
    }

    private static BatchFileResult ApplyAndSaveDwgOnCadThread(
        DwgPendingPlan plan,
        BatchTranslationJobOptions options,
        string outputRoot,
        ConcurrentDictionary<string, string> globalTranslations)
    {
        var relativePath = MakeRelativePathCompat(options.SourceFolder, plan.SourcePath);
        var destPath = options.OverwriteWithBackup
            ? plan.SourcePath
            : Path.Combine(outputRoot, relativePath);

        if (plan.ReadError is not null)
        {
            return new BatchFileResult(
                Path.GetFileName(plan.SourcePath),
                relativePath,
                destPath,
                Success: false,
                AppliedTextCount: 0,
                AppliedTableCellCount: 0,
                FixedFontStyleCount: 0,
                ElapsedSeconds: plan.ScanSeconds,
                StatusMessage: $"读取失败：{plan.ReadError}");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var settings = options.Settings;
            var outputMode = TranslationOutputModes.Normalize(settings.Translation.OutputMode);
            var isSeparateLayer = outputMode == TranslationOutputModes.BilingualSeparateLayer;
            var dstLang = settings.Provider.TargetLanguage;
            var drawingStandard = settings.Translation.DrawingStandard;
            var usUpper = settings.Translation.UsUppercaseStyle;

            using var db = new Database(false, true);
            db.ReadDwgFile(plan.SourcePath, FileOpenMode.OpenForReadAndAllShare, true, null);
            db.CloseInput(true);

            var appliedTexts = 0;
            var appliedCells = 0;
            var fixedFonts = 0;

            using (var tx = db.TransactionManager.StartTransaction())
            {
                // 1. 写回文字与块内文字
                foreach (var item in plan.TextItems)
                {
                    if (!globalTranslations.TryGetValue(item.ProtectedText, out var rawTranslated)) continue;
                    if (!MTextFormatProtector.TryRestore(rawTranslated, item.Tokens, out var restored, out _)) continue;

                    var formatted = DrawingStandardFormatter.Format(restored, dstLang, drawingStandard, usUpper, item.IsMText);
                    var finalOut = CadTextFilter.FormatOutput(item.OriginalRaw, formatted, item.SupportsMultiLine, outputMode);
                    if (item.IsMText && !MTextFormatProtector.HasBalancedBraces(finalOut)) continue;

                    if (!TryResolveHandle(db, item.Handle, out var objId) || objId.IsErased) continue;
                    var liveSnap = CadTextAccess.Read(tx, objId);
                    if (liveSnap is null) continue;

                    if (isSeparateLayer &&
                        BilingualLayerService.TryWriteSingleEntityToSeparateLayer(
                            tx, db, liveSnap, finalOut, dstLang, settings.Layout, explicitHeightOverride: null,
                            out _, out _, out _, out _, out _))
                    {
                        appliedTexts++;
                    }
                    else
                    {
                        CadTextAccess.Write(tx, db, liveSnap, finalOut, settings.Layout);
                        appliedTexts++;
                    }
                }

                // 2. 写回原生表格
                var cellsByTable = plan.TableCells.GroupBy(c => c.TableHandle, StringComparer.OrdinalIgnoreCase);
                foreach (var group in cellsByTable)
                {
                    if (!TryResolveHandle(db, group.Key, out var tableId) || tableId.IsErased) continue;
                    if (tx.GetObject(tableId, OpenMode.ForWrite, false) is not Table srcTable) continue;

                    Table writeTable = srcTable;
                    if (isSeparateLayer)
                    {
                        var origLayer = string.IsNullOrWhiteSpace(srcTable.Layer) ? "0" : srcTable.Layer;
                        var (srcLayer, dstLayer) = BilingualLayerNaming.BuildLayerPair(origLayer, dstLang);
                        BilingualLayerService.EnsureDerivedLayer(tx, db, origLayer, srcLayer, 0);
                        BilingualLayerService.EnsureDerivedLayer(tx, db, origLayer, dstLayer, settings.Layout.BilingualTranslatedLayerColorIndex);
                        if (srcTable.OwnerId.IsValid && tx.GetObject(srcTable.OwnerId, OpenMode.ForWrite, false) is BlockTableRecord ownerBtr)
                        {
                            srcTable.Layer = srcLayer;
                            writeTable = (Table)srcTable.Clone();
                            writeTable.Layer = dstLayer;
                            ownerBtr.AppendEntity(writeTable);
                            tx.AddNewlyCreatedDBObject(writeTable, true);
                        }
                    }

                    var touchedThisTable = false;
                    foreach (var cellToken in group)
                    {
                        if (cellToken.Row < 0 || cellToken.Row >= writeTable.Rows.Count ||
                            cellToken.Column < 0 || cellToken.Column >= writeTable.Columns.Count)
                        {
                            continue;
                        }

                        if (!globalTranslations.TryGetValue(cellToken.ProtectedText, out var rawTranslated)) continue;
                        if (!MTextFormatProtector.TryRestore(rawTranslated, cellToken.Tokens, out var restored, out _)) continue;

                        var formatted = DrawingStandardFormatter.Format(restored, dstLang, drawingStandard, usUpper, isMText: true);
                        var finalCell = CadTextFilter.FormatOutput(cellToken.OriginalRaw, formatted, supportsMultiLine: true, outputMode);
                        if (!MTextFormatProtector.HasBalancedBraces(finalCell)) continue;

                        writeTable.Cells[cellToken.Row, cellToken.Column].TextString = finalCell;
                        appliedCells++;
                        touchedThisTable = true;
                    }

                    if (touchedThisTable)
                    {
                        try { writeTable.GenerateLayout(); } catch { }
                    }
                }

                tx.Commit();
            }

            // 3. 可选自动修复 SHX ??? 乱码风险样式
            if (options.AutoFixShxFontRisks)
            {
                var qa = DrawingQaService.ScanDatabase(db, settings);
                if (qa.FontIssues.Count > 0)
                {
                    var fixes = qa.FontIssues.Select(f => (f.StyleName, f.RecommendedTypeFace)).ToArray();
                    fixedFonts = DrawingQaService.FixFontStylesInDatabase(db, fixes);
                }
            }

            // 4. 安全备份或另存为原 DWG 版本
            if (options.OverwriteWithBackup)
            {
                var backupDir = Path.Combine(options.SourceFolder, "_Backup");
                var backupPath = Path.Combine(backupDir, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                if (!File.Exists(backupPath))
                {
                    File.Copy(plan.SourcePath, backupPath, overwrite: false);
                }
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            }

            var saveVer = db.OriginalFileVersion;
            if ((int)saveVer <= 0)
            {
                saveVer = DwgVersion.Current;
            }
            db.SaveAs(destPath, saveVer);

            sw.Stop();
            return new BatchFileResult(
                Path.GetFileName(plan.SourcePath),
                relativePath,
                destPath,
                Success: true,
                AppliedTextCount: appliedTexts,
                AppliedTableCellCount: appliedCells,
                FixedFontStyleCount: fixedFonts,
                ElapsedSeconds: Math.Round(plan.ScanSeconds + sw.Elapsed.TotalSeconds, 2),
                StatusMessage: appliedTexts + appliedCells > 0 ? "翻译并保存成功" : "无待译文字（已原样输出）");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new BatchFileResult(
                Path.GetFileName(plan.SourcePath),
                relativePath,
                destPath,
                Success: false,
                AppliedTextCount: 0,
                AppliedTableCellCount: 0,
                FixedFontStyleCount: 0,
                ElapsedSeconds: Math.Round(plan.ScanSeconds + sw.Elapsed.TotalSeconds, 2),
                StatusMessage: $"写回或保存失败：{ex.Message}");
        }
    }

    private static async Task<IReadOnlyList<TranslationResultItem>> ExecuteWithRetryAsync(
        ITranslationProvider provider,
        IReadOnlyList<TranslationRequestItem> requestItems,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, settings.Translation.MaxRetries + 1);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await provider.TranslateAsync(requestItems, settings, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt >= maxAttempts) break;
                await Task.Delay(Math.Max(200, settings.Translation.RetryBaseDelayMs * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
        throw lastError ?? new InvalidOperationException("批量翻译请求失败。");
    }

    private static void WriteBatchSummaryExcel(
        string reportPath,
        BatchTranslationJobOptions options,
        IReadOnlyList<BatchFileResult> results,
        int uniquePhrases,
        int localHits,
        int apiCount)
    {
        var headers = new[]
        {
            "序号", "图纸文件名", "相对路径", "处理状态", "写回文字数", "写回表格格数", "修复字体样式数", "耗时(秒)", "输出路径", "详情说明"
        };
        var widths = new double[] { 8, 28, 32, 12, 14, 14, 15, 12, 46, 42 };
        var rows = results.Select((r, idx) => new[]
        {
            (idx + 1).ToString(),
            r.FileName,
            r.RelativePath,
            r.Success ? "成功" : "失败",
            r.AppliedTextCount.ToString(),
            r.AppliedTableCellCount.ToString(),
            r.FixedFontStyleCount.ToString(),
            r.ElapsedSeconds.ToString("0.00"),
            r.OutputPath,
            r.StatusMessage
        }).ToList();

        rows.Add(new[]
        {
            "汇总",
            $"共 {results.Count} 张图纸",
            $"{options.Settings.Provider.SourceLanguage.ToUpperInvariant()}→{options.Settings.Provider.TargetLanguage.ToUpperInvariant()} ({DrawingStandards.GetShortName(options.Settings.Translation.DrawingStandard)})",
            $"成功 {results.Count(x => x.Success)} 张",
            results.Sum(x => x.AppliedTextCount).ToString(),
            results.Sum(x => x.AppliedTableCellCount).ToString(),
            results.Sum(x => x.FixedFontStyleCount).ToString(),
            results.Sum(x => x.ElapsedSeconds).ToString("0.00"),
            $"全局去重 {uniquePhrases} 句",
            $"记忆库/词库秒中 {localHits} 句，API 翻译 {apiCount} 句"
        });

        ExcelXlsxExporter.ExportTable(
            reportPath,
            "批量翻译汇总",
            headers,
            widths,
            rows,
            centeredColumns: new HashSet<int> { 0, 3, 4, 5, 6, 7 });
    }

    private static string MakeRelativePathCompat(string baseFolder, string fullPath)
    {
        var normalizedBase = Path.GetFullPath(baseFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var normalizedFull = Path.GetFullPath(fullPath);
        if (normalizedFull.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedFull.Substring(normalizedBase.Length);
        }
        return Path.GetFileName(fullPath);
    }

    private static bool TryResolveHandle(Database db, string handleHex, out ObjectId id)
    {
        id = ObjectId.Null;
        try
        {
            return db.TryGetObjectId(new Handle(Convert.ToInt64(handleHex.Trim(), 16)), out id) && id.IsValid;
        }
        catch
        {
            return false;
        }
    }

    private sealed record PendingEntityToken(
        string Handle,
        bool IsMText,
        bool SupportsMultiLine,
        string OriginalRaw,
        string ProtectedText,
        IReadOnlyDictionary<string, string> Tokens);

    private sealed record PendingTableCellToken(
        string TableHandle,
        int Row,
        int Column,
        string OriginalRaw,
        string ProtectedText,
        IReadOnlyDictionary<string, string> Tokens);

    private sealed record DwgPendingPlan(
        string SourcePath,
        IReadOnlyList<PendingEntityToken> TextItems,
        IReadOnlyList<PendingTableCellToken> TableCells,
        double ScanSeconds,
        string? ReadError);
}
