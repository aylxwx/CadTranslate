using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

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

public sealed record BatchPreScanSummary(
    int TotalFiles,
    int ReadableFiles,
    int TotalTextAndCellInstances,
    int UniquePhrasesCount,
    int LocalFastPathHits,
    int CheckpointRestoredCount,
    int PendingApiPhrases,
    int EstimatedInputTokens,
    int EstimatedOutputTokens,
    int EstimatedApiBatches,
    bool HasExistingCheckpoint,
    string CheckpointPath);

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
    IReadOnlyList<BatchFileResult> FileResults,
    int CheckpointRestoredCount = 0,
    int FailedApiChunks = 0);

/// <summary>
/// 多 DWG 文件夹后台免开图批量翻译流水线（基于 Side Database: new Database(false, true) + ReadDwgFile）：
/// - 严格遵循 ObjectARX 线程亲和性与 WorkingDatabase 切换规则：所有 Database 读取/写回/SaveAs 均在主 UI Dispatcher 分片调度，大模型网络请求在后台并发执行；
/// - 复用统一 TextTranslationPipeline（纯配筋 0ms → 人工审定记忆库 → 精确词库 → 普通记忆库 → PlaceholderLock 严格还原）；
/// - 内置 Token/批次费用预估（PreScanBatchAsync）与增量断点续传（.cadtranslate-batch-checkpoint.jsonl），中断后重跑零重复扣费；
/// - 默认安全另存至 &lt;源目录&gt;_Translated 并保持原 DWG 文件版本号不变，自动输出《批量翻译汇总报告.xlsx》。
/// </summary>
public static class SideDatabaseBatchProcessor
{
    private const string CheckpointFileName = ".cadtranslate-batch-checkpoint.jsonl";

    /// <summary>
    /// 批量翻译前预扫描（零 API 消耗）：统计目标文件夹 DWG 数量、去重词句、本地 0ms 秒中数、断点续传可复用数与预估 Token/批次数。
    /// </summary>
    public static async Task<BatchPreScanSummary> PreScanBatchAsync(
        Dispatcher cadDispatcher,
        BatchTranslationJobOptions options,
        Action<string, int, int>? progressCallback,
        CancellationToken cancellationToken)
    {
        var settings = options.Settings;
        var dwgFiles = EnumerateTargetDwgFiles(options.SourceFolder, options.IncludeSubfolders);
        if (dwgFiles.Length == 0)
        {
            throw new InvalidOperationException("所选文件夹内未找到待处理的 .dwg 文件。");
        }

        var outputRoot = ResolveOutputRoot(options);
        var pipelineCtx = CreatePipelineContext(settings);
        var checkpointPath = Path.Combine(outputRoot, CheckpointFileName);
        var scopeKey = BuildCheckpointScopeKey(pipelineCtx);
        var checkpointMap = LoadCheckpoint(checkpointPath, scopeKey);

        var uniqueByCacheKey = new Dictionary<string, PreparedTextPayload>(StringComparer.Ordinal);
        var readableFiles = 0;
        var totalInstances = 0;

        for (var i = 0; i < dwgFiles.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dwgPath = dwgFiles[i];
            progressCallback?.Invoke($"[费用预估扫描] ({i + 1}/{dwgFiles.Length}) {Path.GetFileName(dwgPath)}", i, dwgFiles.Length);

            var plan = await cadDispatcher.InvokeAsync(() => ExtractDwgPlanOnCadThread(dwgPath, settings, pipelineCtx));
            if (plan.ReadError is null)
            {
                readableFiles++;
                totalInstances += plan.TextItems.Count + plan.TableCells.Count;
                foreach (var item in plan.TextItems)
                {
                    if (!uniqueByCacheKey.ContainsKey(item.Prepared.CacheKey))
                    {
                        uniqueByCacheKey[item.Prepared.CacheKey] = item.Prepared;
                    }
                }
                foreach (var cell in plan.TableCells)
                {
                    if (!uniqueByCacheKey.ContainsKey(cell.Prepared.CacheKey))
                    {
                        uniqueByCacheKey[cell.Prepared.CacheKey] = cell.Prepared;
                    }
                }
            }

            await Task.Yield();
        }

        var localHits = 0;
        var checkpointHits = 0;
        var pendingList = new List<PreparedTextPayload>();

        foreach (var pair in uniqueByCacheKey)
        {
            if (TextTranslationPipeline.TryResolveLocalFastPath(pair.Value, pipelineCtx, out _, out _))
            {
                localHits++;
                continue;
            }
            if (checkpointMap.ContainsKey(pair.Key))
            {
                checkpointHits++;
                continue;
            }
            pendingList.Add(pair.Value);
        }

        var batchSize = Math.Max(1, Math.Min(30, settings.Translation.BatchSize));
        var estimatedBatches = pendingList.Count == 0 ? 0 : (pendingList.Count + batchSize - 1) / batchSize;
        var contentInputTokens = pendingList.Sum(p => EstimateTextTokens(p.FinalProtectedText));
        var promptOverheadTokens = estimatedBatches * 420;
        var estimatedInputTokens = contentInputTokens + promptOverheadTokens;
        var estimatedOutputTokens = (int)Math.Ceiling(contentInputTokens * 1.35) + (estimatedBatches * 80);

        return new BatchPreScanSummary(
            TotalFiles: dwgFiles.Length,
            ReadableFiles: readableFiles,
            TotalTextAndCellInstances: totalInstances,
            UniquePhrasesCount: uniqueByCacheKey.Count,
            LocalFastPathHits: localHits,
            CheckpointRestoredCount: checkpointHits,
            PendingApiPhrases: pendingList.Count,
            EstimatedInputTokens: estimatedInputTokens,
            EstimatedOutputTokens: estimatedOutputTokens,
            EstimatedApiBatches: estimatedBatches,
            HasExistingCheckpoint: checkpointMap.Count > 0,
            CheckpointPath: checkpointPath);
    }

    public static async Task<BatchJobSummary> RunBatchAsync(
        Dispatcher cadDispatcher,
        BatchTranslationJobOptions options,
        Action<string, int, int>? progressCallback,
        CancellationToken cancellationToken)
    {
        var settings = options.Settings;
        ProviderValidation.ValidateAndGetApiKey(settings);

        var dwgFiles = EnumerateTargetDwgFiles(options.SourceFolder, options.IncludeSubfolders);
        if (dwgFiles.Length == 0)
        {
            throw new InvalidOperationException("所选文件夹内未找到待处理的 .dwg 文件。");
        }

        var outputRoot = ResolveOutputRoot(options);
        Directory.CreateDirectory(outputRoot);

        var pipelineCtx = CreatePipelineContext(settings);
        var glossarySvc = new GlossaryService();
        var checkpointPath = Path.Combine(outputRoot, CheckpointFileName);
        var scopeKey = BuildCheckpointScopeKey(pipelineCtx);
        var checkpointMap = LoadCheckpoint(checkpointPath, scopeKey);

        // ==================== 阶段 1：逐张免开图扫描收集全局唯一待译短语 ====================
        var filePlans = new List<DwgPendingPlan>(dwgFiles.Length);
        var uniqueByCacheKey = new Dictionary<string, PreparedTextPayload>(StringComparer.Ordinal);

        for (var i = 0; i < dwgFiles.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dwgPath = dwgFiles[i];
            var shortName = Path.GetFileName(dwgPath);
            progressCallback?.Invoke($"[阶段 1/3 扫描图纸] ({i + 1}/{dwgFiles.Length}) {shortName}", i, dwgFiles.Length * 3);

            var plan = await cadDispatcher.InvokeAsync(() =>
                ExtractDwgPlanOnCadThread(dwgPath, settings, pipelineCtx));
            filePlans.Add(plan);

            if (plan.ReadError is null)
            {
                foreach (var item in plan.TextItems)
                {
                    if (!uniqueByCacheKey.ContainsKey(item.Prepared.CacheKey))
                    {
                        uniqueByCacheKey[item.Prepared.CacheKey] = item.Prepared;
                    }
                }
                foreach (var cell in plan.TableCells)
                {
                    if (!uniqueByCacheKey.ContainsKey(cell.Prepared.CacheKey))
                    {
                        uniqueByCacheKey[cell.Prepared.CacheKey] = cell.Prepared;
                    }
                }
            }

            await Task.Yield();
        }

        // ==================== 阶段 2：跨图纸全局去重（本地快路径 + 断点续传 + 并发大模型） ====================
        var globalRestoredTranslations = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var pendingForApi = new List<PreparedTextPayload>();
        var localHitCount = 0;
        var checkpointRestoredCount = 0;

        foreach (var pair in uniqueByCacheKey)
        {
            var cacheKey = pair.Key;
            var prepared = pair.Value;

            if (TextTranslationPipeline.TryResolveLocalFastPath(prepared, pipelineCtx, out var localRestored, out _))
            {
                globalRestoredTranslations[cacheKey] = localRestored;
                localHitCount++;
                continue;
            }

            if (checkpointMap.TryGetValue(cacheKey, out var cachedRestored) && !string.IsNullOrWhiteSpace(cachedRestored))
            {
                globalRestoredTranslations[cacheKey] = cachedRestored;
                checkpointRestoredCount++;
                continue;
            }

            pendingForApi.Add(prepared);
        }

        var apiTranslatedCount = 0;
        var failedApiChunks = 0;
        if (pendingForApi.Count > 0)
        {
            var provider = TranslationProviderFactory.Create(settings);
            var batchSize = Math.Max(1, Math.Min(30, settings.Translation.BatchSize));
            var chunks = new List<List<PreparedTextPayload>>();
            for (var idx = 0; idx < pendingForApi.Count; idx += batchSize)
            {
                chunks.Add(pendingForApi.GetRange(idx, Math.Min(batchSize, pendingForApi.Count - idx)));
            }

            var maxConcurrency = Math.Max(1, Math.Min(8, settings.Translation.MaxConcurrentRequests));
            using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            var checkpointWriteLock = new object();
            var doneChunks = 0;
            var newTmPairs = new ConcurrentBag<(string Source, string Target)>();

            var tasks = chunks.Select(async chunk =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var hints = pipelineCtx.GlossaryMode == GlossaryConstraintModes.PromptHints &&
                                pipelineCtx.GlossaryMatcher is not null && !pipelineCtx.GlossaryMatcher.IsEmpty
                        ? pipelineCtx.GlossaryMatcher.FindRelevantTerms(chunk.Select(x => x.FinalProtectedText), 40)
                        : null;

                    var reqItems = chunk.Select((p, idx) => new TranslationRequestItem(
                        $"B{idx}",
                        p.FinalProtectedText,
                        null,
                        null,
                        null,
                        idx == 0 && hints is not null && hints.Count > 0 ? hints : null)).ToArray();

                    IReadOnlyList<TranslationResultItem> resp;
                    try
                    {
                        resp = await ExecuteWithRetryAsync(provider, reqItems, settings, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // 单批失败隔离：不中止其余已完成或待执行批次
                        Interlocked.Increment(ref failedApiChunks);
                        var finishedOnErr = Interlocked.Increment(ref doneChunks);
                        progressCallback?.Invoke(
                            $"[阶段 2/3 全局去重翻译] 批次 {finishedOnErr}/{chunks.Count}（部分批次失败 {failedApiChunks}，将继续处理其余批次）",
                            dwgFiles.Length + (int)((double)finishedOnErr / chunks.Count * dwgFiles.Length),
                            dwgFiles.Length * 3);
                        return;
                    }

                    var newlyRestoredForCheckpoint = new List<(string CacheKey, string Restored)>();
                    for (var k = 0; k < reqItems.Length; k++)
                    {
                        var matched = resp.FirstOrDefault(r => r.Id == reqItems[k].Id);
                        if (matched is null || !matched.Success || string.IsNullOrWhiteSpace(matched.TranslatedText))
                        {
                            continue;
                        }

                        var prepared = chunk[k];
                        var rawModelOut = matched.TranslatedText!.Trim();
                        if (!TextTranslationPipeline.TryRestoreAllTokens(
                                rawModelOut,
                                prepared.FormatTokens,
                                prepared.TermTokens,
                                glossarySvc,
                                out var restored,
                                out _))
                        {
                            continue;
                        }

                        globalRestoredTranslations[prepared.CacheKey] = restored;
                        newlyRestoredForCheckpoint.Add((prepared.CacheKey, restored));
                        Interlocked.Increment(ref apiTranslatedCount);

                        if (prepared.FormatTokens.Count == 0 &&
                            !RuntimeCompatibility.Contains(restored, MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
                        {
                            newTmPairs.Add((prepared.FormatProtectedText, restored));
                        }
                    }

                    if (newlyRestoredForCheckpoint.Count > 0)
                    {
                        AppendCheckpointEntries(checkpointPath, scopeKey, newlyRestoredForCheckpoint, checkpointWriteLock);
                    }

                    var finished = Interlocked.Increment(ref doneChunks);
                    var resumeNote = checkpointRestoredCount > 0 ? $"，续传复用 {checkpointRestoredCount} 条" : string.Empty;
                    progressCallback?.Invoke(
                        $"[阶段 2/3 全局去重翻译] 批次 {finished}/{chunks.Count}（唯一词句 {uniqueByCacheKey.Count} 条，本地秒中 {localHitCount} 条{resumeNote}）",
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
                ApplyAndSaveDwgOnCadThread(plan, options, outputRoot, globalRestoredTranslations));
            results.Add(fileResult);
            await Task.Yield();
        }

        var succeededFiles = results.Count(x => x.Success);
        var failedFiles = results.Count - succeededFiles;

        // 全部成功且无失败批次时自动清理断点文件；若存在失败或中断则保留以便下次秒级续传
        if (failedFiles == 0 && failedApiChunks == 0)
        {
            TryDeleteFileQuietly(checkpointPath);
        }

        var reportPath = Path.Combine(outputRoot, $"批量翻译汇总报告_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
        try
        {
            WriteBatchSummaryExcel(reportPath, options, results, uniqueByCacheKey.Count, localHitCount, checkpointRestoredCount, apiTranslatedCount);
        }
        catch { }

        return new BatchJobSummary(
            TotalFiles: results.Count,
            SucceededFiles: succeededFiles,
            FailedFiles: failedFiles,
            UniquePhrasesCount: uniqueByCacheKey.Count,
            MemoryAndGlossaryHits: localHitCount,
            ApiTranslatedPhrases: apiTranslatedCount,
            TotalAppliedItems: results.Sum(x => x.AppliedTextCount + x.AppliedTableCellCount),
            OutputDirectory: outputRoot,
            ReportExcelPath: reportPath,
            FileResults: results,
            CheckpointRestoredCount: checkpointRestoredCount,
            FailedApiChunks: failedApiChunks);
    }

    internal static string[] EnumerateTargetDwgFiles(string sourceFolder, bool includeSubfolders)
    {
        if (!Directory.Exists(sourceFolder))
        {
            throw new DirectoryNotFoundException($"源文件夹不存在：{sourceFolder}");
        }

        var searchOpt = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.GetFiles(sourceFolder, "*.dwg", searchOpt)
            .Where(p =>
            {
                var rel = MakeRelativePathCompat(sourceFolder, p);
                return !RuntimeCompatibility.Contains(rel, "_Translated", StringComparison.OrdinalIgnoreCase) &&
                       !RuntimeCompatibility.Contains(rel, "_Backup", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ResolveOutputRoot(BatchTranslationJobOptions options) =>
        options.OverwriteWithBackup
            ? options.SourceFolder
            : (string.IsNullOrWhiteSpace(options.OutputFolder)
                ? options.SourceFolder.TrimEnd('\\', '/') + "_Translated"
                : options.OutputFolder);

    private static TextPipelineContext CreatePipelineContext(AppSettings settings)
    {
        var glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        var glossaryMatcher = new GlossaryService().LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            glossaryMode != GlossaryConstraintModes.Off,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);
        return TextPipelineContext.Create(settings, glossaryMatcher);
    }

    private static DwgPendingPlan ExtractDwgPlanOnCadThread(
        string dwgPath,
        AppSettings settings,
        TextPipelineContext pipelineCtx)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var db = new Database(false, true);
            db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, null);
            db.CloseInput(true);

            var prevWorkingDb = HostApplicationServices.WorkingDatabase;
            HostApplicationServices.WorkingDatabase = db;
            try
            {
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
                        BilingualLayerNaming.IsTranslatedTextLayer(snap.Layer) ||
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

                    var prepared = TextTranslationPipeline.Prepare(snap.SourceContent, snap.IsMText, snap.IsDimension, pipelineCtx);
                    textItems.Add(new PendingEntityToken(
                        snap.Handle,
                        snap.IsMText,
                        snap.SupportsMultiLine,
                        snap.SourceContent,
                        prepared,
                        snap.CellInnerWidth,
                        snap.CellInnerHeight,
                        snap.CellKey));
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
                            var hasFormula = cell.Contents is not null && cell.Contents.Any(x => x.HasFormula);
                            if (string.IsNullOrWhiteSpace(raw) ||
                                hasFormula ||
                                cell.IsContentEditable == false ||
                                cell.IsLinked == true ||
                                !cell.FieldId.IsNull ||
                                RuntimeCompatibility.Contains(raw, "%<", StringComparison.Ordinal) ||
                                MTextFormatProtector.HasUnsupportedSyntax(raw) ||
                                CadTextFilter.MatchesProtectedKeywords(raw, null, settings.Translation.ProtectedKeywords) ||
                                !CadTextFilter.NeedsTranslation(
                                    raw,
                                    isMText: true,
                                    settings.Provider.SourceLanguage,
                                    settings.Translation.SkipNonTranslatableCodes,
                                    settings.Translation.Discipline))
                            {
                                continue;
                            }

                            var prepared = TextTranslationPipeline.Prepare(raw, isMText: true, isDimension: false, pipelineCtx);
                            tableCells.Add(new PendingTableCellToken(tableHandle, r, c, raw, prepared));
                        }
                    }
                }

                tx.Commit();
                sw.Stop();
                return new DwgPendingPlan(dwgPath, textItems, tableCells, sw.Elapsed.TotalSeconds, null);
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorkingDb;
            }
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
        ConcurrentDictionary<string, string> globalRestoredTranslations)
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

        if (options.OverwriteWithBackup && IsDrawingCurrentlyOpenInAutoCad(plan.SourcePath))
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
                StatusMessage: "该图纸已在 AutoCAD 中打开，原位覆盖模式无法保存，请先关闭图纸或改用另存目录模式。");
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

            var prevWorkingDb = HostApplicationServices.WorkingDatabase;
            HostApplicationServices.WorkingDatabase = db;
            try
            {
                using (var tx = db.TransactionManager.StartTransaction())
                {
                    var touchedBlockDefIds = new HashSet<ObjectId>();

                    // 1. 写回文字与块内文字
                    foreach (var item in plan.TextItems)
                    {
                        if (!globalRestoredTranslations.TryGetValue(item.Prepared.CacheKey, out var restored)) continue;

                        var formatted = DrawingStandardFormatter.Format(restored, dstLang, drawingStandard, usUpper, item.IsMText);
                        var finalOut = CadTextFilter.FormatOutput(item.OriginalRaw, formatted, item.SupportsMultiLine, outputMode);
                        if (item.IsMText && !MTextFormatProtector.HasBalancedBraces(finalOut)) continue;

                        if (!TryResolveHandle(db, item.Handle, out var objId) || objId.IsErased) continue;
                        var liveSnap = CadTextAccess.Read(tx, objId);
                        if (liveSnap is null) continue;

                        if (item.CellInnerWidth > 0.01)
                        {
                            liveSnap = liveSnap with
                            {
                                CellInnerWidth = item.CellInnerWidth,
                                CellInnerHeight = item.CellInnerHeight,
                                CellKey = item.CellKey
                            };
                        }

                        if (isSeparateLayer)
                        {
                            // 双语分图层模式：严禁失败后降级覆写原实体
                            if (BilingualLayerService.TryWriteSingleEntityToSeparateLayer(
                                    tx, db, liveSnap, finalOut, dstLang, settings.Layout, explicitHeightOverride: null,
                                    out _, out _, out _, out _, out _))
                            {
                                appliedTexts++;
                            }
                        }
                        else
                        {
                            CadTextAccess.Write(tx, db, liveSnap, finalOut, settings.Layout);
                            if (liveSnap.OwnerId.IsValid) touchedBlockDefIds.Add(liveSnap.OwnerId);
                            appliedTexts++;
                        }
                    }

                    // 标记受影响的图块实例刷新显示
                    MarkBlockReferencesModified(tx, db, touchedBlockDefIds);

                    // 2. 写回原生表格（仅当确实存在可写译文时才在双语分图层下克隆表格并错位避让）
                    var cellsByTable = plan.TableCells.GroupBy(c => c.TableHandle, StringComparer.OrdinalIgnoreCase);
                    foreach (var group in cellsByTable)
                    {
                        if (!TryResolveHandle(db, group.Key, out var tableId) || tableId.IsErased) continue;
                        if (tx.GetObject(tableId, OpenMode.ForWrite, false) is not Table srcTable) continue;

                        var updates = new List<(int Row, int Col, string Value)>();
                        foreach (var cellToken in group)
                        {
                            if (cellToken.Row < 0 || cellToken.Row >= srcTable.Rows.Count ||
                                cellToken.Column < 0 || cellToken.Column >= srcTable.Columns.Count)
                            {
                                continue;
                            }

                            if (!globalRestoredTranslations.TryGetValue(cellToken.Prepared.CacheKey, out var restored)) continue;
                            var formatted = DrawingStandardFormatter.Format(restored, dstLang, drawingStandard, usUpper, isMText: true);
                            var finalCell = CadTextFilter.FormatOutput(cellToken.OriginalRaw, formatted, supportsMultiLine: true, outputMode);
                            if (!MTextFormatProtector.HasBalancedBraces(finalCell)) continue;
                            updates.Add((cellToken.Row, cellToken.Column, finalCell));
                        }

                        if (updates.Count == 0) continue;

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
                                srcTable.RecordGraphicsModified(true);
                                writeTable = (Table)srcTable.Clone();
                                writeTable.Layer = dstLayer;
                                ownerBtr.AppendEntity(writeTable);
                                tx.AddNewlyCreatedDBObject(writeTable, true);
                                if (settings.Layout.OffsetTranslatedLayerVertically)
                                {
                                    try
                                    {
                                        var tableHeight = Math.Max(10.0, srcTable.Height);
                                        writeTable.TransformBy(Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(
                                            new Autodesk.AutoCAD.Geometry.Vector3d(0, -tableHeight * 1.08, 0)));
                                    }
                                    catch { }
                                }
                            }
                            else
                            {
                                continue;
                            }
                        }

                        foreach (var (row, col, val) in updates)
                        {
                            writeTable.Cells[row, col].TextString = val;
                            appliedCells++;
                        }

                        try { writeTable.GenerateLayout(); } catch { }
                        writeTable.RecordGraphicsModified(true);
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

                // 4. 安全备份或另存为原 DWG 版本（旧版 R12/R14 向上钳制为 AC1015 并在无效版本时自动回退 Current）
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
                if ((int)saveVer < (int)DwgVersion.AC1015)
                {
                    saveVer = DwgVersion.Current;
                }
                try
                {
                    db.SaveAs(destPath, saveVer);
                }
                catch (Autodesk.AutoCAD.Runtime.Exception aex) when (aex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.InvalidInput)
                {
                    db.SaveAs(destPath, DwgVersion.Current);
                }
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorkingDb;
            }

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

    private static bool IsDrawingCurrentlyOpenInAutoCad(string filePath)
    {
        try
        {
            var fullTarget = Path.GetFullPath(filePath);
            foreach (Document doc in AcadApp.DocumentManager)
            {
                if (doc is null || string.IsNullOrWhiteSpace(doc.Name) || !Path.IsPathRooted(doc.Name))
                {
                    continue;
                }
                if (string.Equals(Path.GetFullPath(doc.Name), fullTarget, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static void MarkBlockReferencesModified(Transaction tx, Database db, HashSet<ObjectId> blockDefIds)
    {
        if (blockDefIds.Count == 0) return;
        try
        {
            foreach (var btrId in blockDefIds)
            {
                if (!btrId.IsValid || btrId.IsErased) continue;
                if (tx.GetObject(btrId, OpenMode.ForRead, false) is not BlockTableRecord btr || btr.IsLayout) continue;
                foreach (ObjectId refId in btr.GetBlockReferenceIds(true, false))
                {
                    if (!refId.IsValid || refId.IsErased) continue;
                    if (tx.GetObject(refId, OpenMode.ForWrite, false) is BlockReference br)
                    {
                        br.RecordGraphicsModified(true);
                    }
                }
            }
        }
        catch { }
    }

    private static string BuildCheckpointScopeKey(TextPipelineContext ctx) =>
        $"{ctx.SourceLanguage}|{ctx.TargetLanguage}|{ctx.DrawingStandard}|{ctx.Discipline}|{(ctx.UsUppercaseStyle ? 1 : 0)}";

    private static Dictionary<string, string> LoadCheckpoint(string checkpointPath, string scopeKey)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(checkpointPath))
        {
            return map;
        }

        try
        {
            using var fs = new FileStream(checkpointPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var rec = JsonSerializer.Deserialize<BatchCheckpointRecord>(line, AppSettings.JsonOptions);
                    if (rec is not null &&
                        string.Equals(rec.Scope, scopeKey, StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(rec.Key) &&
                        !string.IsNullOrWhiteSpace(rec.Value))
                    {
                        map[rec.Key] = rec.Value;
                    }
                }
                catch { }
            }
        }
        catch { }

        return map;
    }

    private static void AppendCheckpointEntries(
        string checkpointPath,
        string scopeKey,
        IReadOnlyList<(string CacheKey, string Restored)> entries,
        object syncLock)
    {
        try
        {
            var sb = new StringBuilder(entries.Count * 120);
            foreach (var (k, v) in entries)
            {
                var line = JsonSerializer.Serialize(new BatchCheckpointRecord(scopeKey, k, v), AppSettings.JsonOptions);
                sb.AppendLine(line);
            }

            lock (syncLock)
            {
                var dir = Path.GetDirectoryName(checkpointPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);
                File.AppendAllText(checkpointPath, sb.ToString(), new UTF8Encoding(false));
            }
        }
        catch { }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    internal static int EstimateTextTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double tokens = 4; // JSON key/wrapper overhead
        foreach (var ch in text)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF')
            {
                tokens += 1.5;
            }
            else if (ch > 127)
            {
                tokens += 1.2;
            }
            else
            {
                tokens += 0.3;
            }
        }
        return Math.Max(1, (int)Math.Ceiling(tokens));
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
                var delayMs = Math.Min(30000, Math.Max(200, settings.Translation.RetryBaseDelayMs * (1 << Math.Min(attempt - 1, 6))));
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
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
        int checkpointHits,
        int apiCount)
    {
        var headers = new[]
        {
            "序号", "图纸文件名", "相对路径", "处理状态", "写回文字数", "写回表格格数", "修复字体样式数", "耗时(秒)", "输出路径", "详情说明"
        };
        var widths = new double[] { 8, 28, 32, 12, 14, 14, 15, 12, 46, 42 };
        var rows = results.Select((r, idx) => new[]
        {
            (idx + 1).ToString(CultureInfo.InvariantCulture),
            r.FileName,
            r.RelativePath,
            r.Success ? "成功" : "失败",
            r.AppliedTextCount.ToString(CultureInfo.InvariantCulture),
            r.AppliedTableCellCount.ToString(CultureInfo.InvariantCulture),
            r.FixedFontStyleCount.ToString(CultureInfo.InvariantCulture),
            r.ElapsedSeconds.ToString("0.00", CultureInfo.InvariantCulture),
            r.OutputPath,
            r.StatusMessage
        }).ToList();

        var resumeSummary = checkpointHits > 0 ? $"，断点续传 {checkpointHits} 句" : string.Empty;
        rows.Add(new[]
        {
            "汇总",
            $"共 {results.Count} 张图纸",
            $"{options.Settings.Provider.SourceLanguage.ToUpperInvariant()}→{options.Settings.Provider.TargetLanguage.ToUpperInvariant()} ({DrawingStandards.GetShortName(options.Settings.Translation.DrawingStandard)})",
            $"成功 {results.Count(x => x.Success)} 张",
            results.Sum(x => x.AppliedTextCount).ToString(CultureInfo.InvariantCulture),
            results.Sum(x => x.AppliedTableCellCount).ToString(CultureInfo.InvariantCulture),
            results.Sum(x => x.FixedFontStyleCount).ToString(CultureInfo.InvariantCulture),
            results.Sum(x => x.ElapsedSeconds).ToString("0.00", CultureInfo.InvariantCulture),
            $"全局去重 {uniquePhrases} 句",
            $"记忆库/词库秒中 {localHits} 句{resumeSummary}，API 翻译 {apiCount} 句"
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

    private sealed record BatchCheckpointRecord(string Scope, string Key, string Value);

    private sealed record PendingEntityToken(
        string Handle,
        bool IsMText,
        bool SupportsMultiLine,
        string OriginalRaw,
        PreparedTextPayload Prepared,
        double CellInnerWidth,
        double CellInnerHeight,
        string CellKey);

    private sealed record PendingTableCellToken(
        string TableHandle,
        int Row,
        int Column,
        string OriginalRaw,
        PreparedTextPayload Prepared);

    private sealed record DwgPendingPlan(
        string SourcePath,
        IReadOnlyList<PendingEntityToken> TextItems,
        IReadOnlyList<PendingTableCellToken> TableCells,
        double ScanSeconds,
        string? ReadError);
}
