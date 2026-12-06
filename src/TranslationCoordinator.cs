using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadTranslate;

/// <summary>
/// 工程文字翻译协调器（V0.8.2）：
/// - 支持 DBText、MText、MLeader、块属性（AttributeReference）与标注附注（Dimension）
/// - 设计说明模式：先聚类再过滤（保留同栏“1.”/“Notes:”等避免遗留孤立单行），将整段逻辑条目作为结构化列表同批翻译（零 \P 占位符噪音、支持折半分片兜底），最终 100% 确定性拼回单个单栏定宽 MText
/// - 普通文字模式：支持碎行自动合并理解、真实包围盒宽度的自动缩宽防重叠，以及独立散落标签自动合批加速
/// - 内置 0ms 精确词库本地快译、会话缓存去重、DispatcherTimer + Idle 双驱动批量写回与结束单次 Regen
/// </summary>
public sealed class TranslationCoordinator : ICancellableTranslationSession
{
    private const int MergedBlockMaxParagraphsPerRequest = 6;
    private const int MergedBlockMaxCharsPerRequest = 750;

    private readonly ITranslationProvider _provider;
    private readonly GlossaryService _glossaryService = new();
    private readonly AuditLogger _logger = new();
    private readonly DesignNoteLayoutService _designNoteLayoutService = new();
    private readonly ConcurrentQueue<BatchOutcome> _completedBatches = new();
    private readonly ConcurrentDictionary<string, string> _sessionCache = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<PreviewRowItem> _previewBuffer = new();

    private TranslationMode _mode = TranslationMode.NormalText;
    private GlossaryService.GlossaryMatcher? _glossaryMatcher;
    private TextPipelineContext? _pipelineContext;
    private string _glossaryMode = GlossaryConstraintModes.PromptHints;
    private string _sheetContextHint = string.Empty;
    private Action? _onSessionCompleted;
    private TranslationProgressWindow? _progressWindow;
    private TranslationPreviewWindow? _activePreviewWindow;
    private DispatcherTimer? _flushTimer;
    private SemaphoreSlim? _requestGate;

    private Document? _document;
    private AppSettings? _settings;
    private string _requestId = string.Empty;
    private string _commandName = "CADTRANSLATE";
    private int _totalEntities;
    private int _totalBatches;
    private int _mergedBlockCount;
    private int _skippedUnsupported;
    private int _skippedNonTranslatable;
    private int _cacheHits;
    private int _glossaryFastHits;
    private int _applied;
    private int _failed;
    private int _processedBatches;
    private List<ObjectId> _penetratedBlockRefIds = new();
    private bool _hasUnrenderedChanges;
    private bool _flushing;
    private volatile bool _workerCompleted;
    private volatile bool _awaitingPreviewDecision;
    private volatile bool _ended;
    private volatile bool _cancelled;
    private string? _cancelReason;

    public string SessionId => _requestId;
    public Document? Document => _document;

    public TranslationCoordinator(ITranslationProvider provider)
    {
        _provider = provider;
    }

    public static void Run(
        Document document,
        IReadOnlyCollection<ObjectId> ids,
        TranslationMode mode = TranslationMode.NormalText,
        Action? onSessionCompleted = null)
    {
        if (TranslationSessionRegistry.HasActivePreview(document))
        {
            document.Editor.WriteMessage($"\n{AppVersionInfo.ProductName}：当前图纸已有尚未确认的「译文校对预览」窗口，请先确认写回或放弃关闭后再发起新翻译。\n");
            return;
        }

        var settings = AppSettings.Load();
        var coordinator = new TranslationCoordinator(TranslationProviderFactory.Create(settings));
        coordinator._mode = mode;
        coordinator._commandName = mode == TranslationMode.DesignNote ? "CADTRANSLATENOTE" : "CADTRANSLATE";
        coordinator._onSessionCompleted = onSessionCompleted;
        coordinator.Start(document, ids, settings);
    }

    public void Cancel(string reason)
    {
        if (_ended) return;
        _cancelled = true;
        _cancelReason ??= reason;
        try { _cts.Cancel(); } catch { }
        try { _activePreviewWindow?.SafeCancelClose(); } catch { }
    }

    private void Start(Document document, IReadOnlyCollection<ObjectId> ids, AppSettings settings)
    {
        var editor = document.Editor;

        try
        {
            ProviderValidation.ValidateAndGetApiKey(settings);
        }
        catch (Exception ex)
        {
            editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{ex.Message}\n");
            return;
        }

        var isNonAi = ProviderTypes.IsLocalOffline(settings.Provider.Type);
        if (isNonAi && !LocalOfflineTranslationProvider.IsSupportedLanguagePair(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage))
        {
            editor.WriteMessage($"\n{AppVersionInfo.ProductName}：当前处于「非AI翻译 [灰度]」模式，目前支持中英互译，其他语种请在「翻译设置」切回 AI 大模型接口。\n");
            return;
        }
        if (isNonAi && _mode == TranslationMode.DesignNote)
        {
            editor.WriteMessage($"\n{AppVersionInfo.ProductName} 提示：当前为「非AI翻译 [灰度]」模式，仅支持词库、记忆库与工程短语，不支持长句设计说明翻译；未完整命中的长句将安全保留原文。\n");
        }

        var extracted = Extract(document.Database, ids, settings, out _penetratedBlockRefIds);
        if (extracted.Count == 0)
        {
            editor.WriteMessage("\n未在选择集中找到可翻译的文字实体（支持 DBText、MText、多重引线、块属性及标注附注）。\n");
            return;
        }

        // 先绑定文档、配置与统一翻译管线上下文（彻底杜绝 BuildTranslationBatches / ProtectContent 中 _settings 为 null 的隐患）
        _document = document;
        _settings = settings;
        _requestId = Guid.NewGuid().ToString("N");
        _glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        var glossaryEnabled = _glossaryMode != GlossaryConstraintModes.Off;
        _glossaryMatcher = _glossaryService.LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            glossaryEnabled,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);
        _pipelineContext = TextPipelineContext.Create(settings, _glossaryMatcher);
        _sheetContextHint = BuildSheetContextHint(document, extracted, settings);

        if (glossaryEnabled && !string.IsNullOrWhiteSpace(GlossaryService.LastLoadWarning))
        {
            editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{GlossaryService.LastLoadWarning}");
        }

        var skippedUnsupported = extracted.Where(x => x.Status == TranslationItemStatus.Skipped && x.ErrorCode == "UNSUPPORTED_MTEXT").ToList();
        var activeCandidates = extracted.Where(x => x.ErrorCode != "UNSUPPORTED_MTEXT").ToList();

        var batches = BuildTranslationBatches(activeCandidates, settings, _pipelineContext, out _mergedBlockCount, out var skippedCodesCount);

        if (skippedUnsupported.Count > 0)
        {
            editor.WriteMessage($"\n已安全跳过 {skippedUnsupported.Count} 个包含字段/堆叠的复杂对象。");
        }
        if (skippedCodesCount > 0)
        {
            editor.WriteMessage($"\n已智能过滤 {skippedCodesCount} 个纯编号/数字/非源语言对象（可在设置中调整）。");
        }

        if (batches.Count == 0)
        {
            editor.WriteMessage("\n没有需要提交翻译的文字实体。\n");
            InvokeOnSessionCompletedSafe();
            return;
        }

        var pendingEntityCount = batches.Sum(b => b.Units.Sum(u => u.EntityCount));

        _totalEntities = extracted.Count;
        _totalBatches = batches.Count;
        _skippedUnsupported = skippedUnsupported.Count;
        _skippedNonTranslatable = skippedCodesCount;

        TranslationSessionRegistry.Register(this);
        Application.Idle += OnApplicationIdle;

        try
        {
            _flushTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(80),
                DispatcherPriority.Background,
                OnFlushTimerTick,
                Dispatcher.CurrentDispatcher);
            _flushTimer.Start();
        }
        catch
        {
            _flushTimer = null;
        }

        var modeTitle = _mode == TranslationMode.DesignNote ? "设计说明翻译" : "普通文字翻译";
        if (isNonAi) modeTitle += " · 非AI[灰度]";
        var langLabel = LanguagePairs.FormatShort(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage);
        var disciplineName = EngineeringDisciplines.GetDisplayName(settings.Translation.Discipline);
        var outputLabel = TranslationOutputModes.GetDisplayName(settings.Translation.OutputMode);
        var mergeHint = _mergedBlockCount > 0 ? $" · 智能整段定宽重排 {_mergedBlockCount} 处" : string.Empty;

        if (settings.Translation.ShowProgressWindow)
        {
            _progressWindow = TranslationProgressWindow.ShowForSession(
                $"{modeTitle}（{langLabel}） · {disciplineName}",
                $"待译 {pendingEntityCount} 实体 / {_totalBatches} 批次{mergeHint} · {outputLabel}",
                _totalBatches,
                () => Cancel("用户手动中止了翻译任务。"));
        }

        var modeDescription = settings.Translation.PreviewBeforeApply
            ? "完成后将弹出译文校对预览窗口，确认后再统一写回。"
            : _mode == TranslationMode.DesignNote
                ? "设计说明模式已将多行整合为单栏定宽 MText 锁定总宽，支持一次 UNDO 还原。"
                : "已启用多行整段理解与实测宽度自动适配，结果将分批高速写回。";

        editor.WriteMessage(
            $"\n{AppVersionInfo.ProductName}：共扫描 {_totalEntities} 项（待处理 {pendingEntityCount}，过滤 {skippedCodesCount}，跳过复杂格式 {skippedUnsupported.Count}），已编排 {_totalBatches} 个翻译批次{mergeHint}。" +
            $"\n语言：{langLabel} | 专业：{disciplineName} | 输出：{outputLabel}。{modeDescription}（输入 CADTRANSLATECANCEL 可随时中止）\n");

        var workerTask = Task.Run(() => TranslateOnWorkerAsync(batches, settings, _cts.Token));
        _ = workerTask.ContinueWith(_ =>
        {
            try { _cts.Dispose(); } catch { }
            try { _requestGate?.Dispose(); } catch { }
        }, TaskScheduler.Default);
    }

    private static string BuildSheetContextHint(Document document, List<TranslationTaskItem> extracted, AppSettings settings)
    {
        var drawingName = Path.GetFileNameWithoutExtension(document.Name ?? string.Empty);
        var discipline = EngineeringDisciplines.GetDisplayName(settings.Translation.Discipline);
        var topTitle = extracted
            .Where(x => x.Status == TranslationItemStatus.Pending && !string.IsNullOrWhiteSpace(x.Snapshot.SourceContent))
            .OrderByDescending(x => x.Snapshot.TextHeight)
            .Select(x => MTextFormatProtector.StripForAnalysis(x.Snapshot.SourceContent, x.Snapshot.IsMText).Replace("\n", " ").Trim())
            .FirstOrDefault(t => t.Length is >= 2 and <= 48);

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(drawingName)) parts.Add($"Drawing={drawingName}");
        if (!string.IsNullOrWhiteSpace(discipline)) parts.Add($"Discipline={discipline}");
        if (!string.IsNullOrWhiteSpace(topTitle)) parts.Add($"SheetTitle={topTitle}");
        return parts.Count == 0 ? string.Empty : "SheetContext: " + string.Join("; ", parts);
    }

    private List<UnitBatch> BuildTranslationBatches(
        List<TranslationTaskItem> candidates,
        AppSettings settings,
        TextPipelineContext pipelineCtx,
        out int mergedBlockCount,
        out int skippedNonTranslatableCount)
    {
        mergedBlockCount = 0;

        // 空间聚类、整段合并判定、设计说明栏内编号吸收全部交给与 AutoCAD 无关的 TranslationPlanner（已单元测试覆盖）
        // 非AI翻译 [灰度] 模式下不把离散短标注强行合并成长段，以免降低词库/短语命中率
        var allowMergeInNormal = !ProviderTypes.IsLocalOffline(settings.Provider.Type) &&
                                 settings.Translation.MergeBrokenLinesInNormalMode;
        var plan = TranslationPlanner.Plan(
            candidates,
            item => item.Snapshot.ToSpatialInfo(item.Snapshot.SourceContent),
            item => item.Status == TranslationItemStatus.Pending,
            _mode,
            allowMergeInNormal);
        skippedNonTranslatableCount = plan.SkippedCount;

        var maxBatchItems = Math.Max(1, Math.Min(30, settings.Translation.BatchSize));

        var batches = new List<UnitBatch>();
        var standaloneSingles = new List<TranslationUnit>();
        var ordinal = 1;

        foreach (var planned in plan.Clusters)
        {
            if (planned.MergedBlock is not null)
            {
                mergedBlockCount++;
                var unit = TranslationUnit.FromMergedBlock(planned.MergedBlock);
                batches.Add(new UnitBatch($"B{ordinal++:D4}", new[] { unit }, string.Empty));
                continue;
            }

            var pendingInCluster = planned.PendingItems;
            if (pendingInCluster.Count == 0) continue;

            if (pendingInCluster.Count == 1)
            {
                var item = pendingInCluster[0];
                var prepared = TextTranslationPipeline.Prepare(
                    item.Snapshot.SourceContent,
                    item.Snapshot.IsMText,
                    item.Snapshot.IsDimension,
                    pipelineCtx);
                var combinedTokens = CombineTokens(prepared.FormatTokens, prepared.TermTokens);
                standaloneSingles.Add(TranslationUnit.FromSingle(
                    item with { ProtectedText = prepared.FinalProtectedText, Tokens = combinedTokens },
                    prepared));
                continue;
            }

            var preparedUnits = pendingInCluster.Select(item =>
            {
                var prepared = TextTranslationPipeline.Prepare(
                    item.Snapshot.SourceContent,
                    item.Snapshot.IsMText,
                    item.Snapshot.IsDimension,
                    pipelineCtx);
                var combinedTokens = CombineTokens(prepared.FormatTokens, prepared.TermTokens);
                return TranslationUnit.FromSingle(
                    item with { ProtectedText = prepared.FinalProtectedText, Tokens = combinedTokens },
                    prepared);
            }).ToList();

            var chunks = SplitUnitsByBudget(preparedUnits, maxBatchItems, maxChars: 2000);
            // 仅当同一聚类被迫跨多个批次拆片时才附带 paragraphContext（包括尾片），未拆片时绝不重复发送 2 倍 Token
            var contextText = chunks.Count > 1
                ? string.Join("\n", preparedUnits.Select(u => u.ProtectedText))
                : string.Empty;
            if (contextText.Length > 2400) contextText = contextText.Substring(0, 2400);

            foreach (var chunk in chunks)
            {
                batches.Add(new UnitBatch($"B{ordinal++:D4}", chunk, contextText));
            }
        }

        foreach (var chunk in SplitUnitsByBudget(standaloneSingles, maxBatchItems, maxChars: 2000))
        {
            batches.Add(new UnitBatch($"B{ordinal++:D4}", chunk, string.Empty));
        }

        return batches;
    }

    private static IReadOnlyDictionary<string, string> CombineTokens(
        IReadOnlyDictionary<string, string> formatTokens,
        IReadOnlyDictionary<string, string> termTokens)
    {
        if (termTokens.Count == 0) return formatTokens;
        if (formatTokens.Count == 0) return termTokens;
        var merged = new Dictionary<string, string>(formatTokens.Count + termTokens.Count, StringComparer.Ordinal);
        foreach (var p in formatTokens) merged[p.Key] = p.Value;
        foreach (var p in termTokens) merged[p.Key] = p.Value;
        return merged;
    }

    private static List<IReadOnlyList<TranslationUnit>> SplitUnitsByBudget(
        IReadOnlyList<TranslationUnit> units,
        int maxItems,
        int maxChars)
    {
        var result = new List<IReadOnlyList<TranslationUnit>>();
        var current = new List<TranslationUnit>();
        var chars = 0;

        foreach (var unit in units)
        {
            var len = unit.ProtectedText.Length;
            if (current.Count > 0 && (current.Count >= maxItems || chars + len > maxChars))
            {
                result.Add(current);
                current = new List<TranslationUnit>();
                chars = 0;
            }
            current.Add(unit);
            chars += len;
        }

        if (current.Count > 0)
        {
            result.Add(current);
        }

        return result;
    }

    private async Task TranslateOnWorkerAsync(
        IReadOnlyList<UnitBatch> batches,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            var maxConcurrency = Math.Max(1, Math.Min(8, settings.Translation.MaxConcurrentRequests));
            _requestGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            var gate = _requestGate;
            var tasks = batches.Select(async batch =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                try
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    var outcome = await TranslateBatchWithFallbackAsync(batch, settings, cancellationToken).ConfigureAwait(false);
                    _completedBatches.Enqueue(outcome);
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    _completedBatches.Enqueue(new BatchOutcome(
                        batch.Id,
                        batch.Units,
                        new Dictionary<string, string>(StringComparer.Ordinal),
                        Array.Empty<string>(),
                        exception.Message,
                        false));
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _completedBatches.Enqueue(BatchOutcome.Fatal(exception.Message));
        }
        finally
        {
            _workerCompleted = true;
        }
    }

    private void OnFlushTimerTick(object? sender, EventArgs e) => DrainCompletedOnCadThread();

    private void OnApplicationIdle(object? sender, EventArgs e) => DrainCompletedOnCadThread();

    private void DrainCompletedOnCadThread()
    {
        if (_flushing) return;
        _flushing = true;
        try
        {
            if (_ended)
            {
                EndSession();
                return;
            }

            if (!TranslationSessionRegistry.IsDocumentAlive(_document))
            {
                Cancel("目标图纸已关闭，后台翻译已中止。");
                EndSession();
                return;
            }

            if (_cancelled)
            {
                EndSession();
                return;
            }

            // 关键安全检查：用户正在执行 MOVE/STRETCH/夹点编辑等命令时不写库，等待下一次空闲再写回
            if (!TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
            {
                return;
            }

            var ready = new List<BatchOutcome>();
            while (_completedBatches.TryDequeue(out var outcome))
            {
                ready.Add(outcome);
            }

            if (ready.Count > 0)
            {
                ApplyBatchOutcomesOnCadThread(ready);
            }

            if (_workerCompleted && _completedBatches.IsEmpty)
            {
                if (_awaitingPreviewDecision)
                {
                    return;
                }

                if (_settings?.Translation.PreviewBeforeApply == true && _previewBuffer.Count > 0)
                {
                    ShowPreviewAndApply();
                    return;
                }
                EndSession();
            }
        }
        finally
        {
            _flushing = false;
        }
    }

    private void ApplyBatchOutcomesOnCadThread(List<BatchOutcome> outcomes)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            return;
        }

        var document = _document!;
        var editor = document.Editor;
        var previewMode = _settings?.Translation.PreviewBeforeApply == true;
        var outputMode = _settings?.Translation.OutputMode ?? TranslationOutputModes.Replace;
        var targetLang = _settings?.Provider.TargetLanguage ?? "en";
        var drawingStandard = DrawingStandards.Normalize(_settings?.Translation.DrawingStandard);
        var usUppercaseStyle = _settings?.Translation.UsUppercaseStyle ?? true;
        var layout = _settings?.Layout ?? new LayoutSettings();

        var directToApply = new List<(BatchOutcome Outcome, TranslationUnit Unit, string FinalText)>();

        foreach (var outcome in outcomes)
        {
            _processedBatches++;

            if (outcome.IsFatal)
            {
                _failed += Math.Max(1, outcome.Units.Sum(u => u.EntityCount));
                var msg = $"后台任务异常：{outcome.ErrorMessage}";
                editor.WriteMessage($"\n{AppVersionInfo.ProductName} {msg}");
                _logger.Write(new { requestId = _requestId, command = _commandName, result = "failed", error = outcome.ErrorMessage });
                continue;
            }

            foreach (var message in outcome.Messages)
            {
                editor.WriteMessage($"\n[{outcome.BatchId}] {message}");
            }

            if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
            {
                editor.WriteMessage($"\n[{outcome.BatchId}] 翻译失败：{outcome.ErrorMessage}");
                _logger.Write(new
                {
                    requestId = _requestId,
                    command = _commandName,
                    batch = outcome.BatchId,
                    entityCount = outcome.Units.Sum(u => u.EntityCount),
                    result = "translate-failed",
                    error = outcome.ErrorMessage
                });
            }

            foreach (var unit in outcome.Units)
            {
                if (!outcome.Translations.TryGetValue(unit.Id, out var translatedText) || string.IsNullOrWhiteSpace(translatedText))
                {
                    _failed += unit.EntityCount;
                    continue;
                }

                string finalContent;
                if (unit.PreRestored)
                {
                    // 结构化合并块已在翻译阶段完成逐段恢复、双语拼接与大字标题比例保留
                    finalContent = translatedText;
                }
                else if (outcome.PreRestoredIds is not null && outcome.PreRestoredIds.Contains(unit.Id))
                {
                    var isMTextEntity = unit.IsMergedBlock || (unit.SingleItem?.Snapshot.IsMText ?? false);
                    var normalizedRestored = DrawingStandardFormatter.Format(
                        translatedText,
                        targetLang,
                        drawingStandard,
                        usUppercaseStyle,
                        isMTextEntity);
                    finalContent = CadTextFilter.FormatOutput(unit.SourceContent, normalizedRestored, unit.SupportsMultiLine, outputMode);
                }
                else
                {
                    if (!TextTranslationPipeline.TryRestoreCombinedTokens(translatedText, unit.Tokens, _glossaryService, out var restored, out var restoreError) || restored is null)
                    {
                        _failed += unit.EntityCount;
                        editor.WriteMessage($"\n[{outcome.BatchId}] {unit.DisplayHandle} 恢复格式/术语失败：{restoreError}");
                        continue;
                    }
                    var isMTextEntity = unit.IsMergedBlock || (unit.SingleItem?.Snapshot.IsMText ?? false);
                    var normalizedRestored = DrawingStandardFormatter.Format(
                        restored,
                        targetLang,
                        drawingStandard,
                        usUppercaseStyle,
                        isMTextEntity);
                    finalContent = CadTextFilter.FormatOutput(unit.SourceContent, normalizedRestored, unit.SupportsMultiLine, outputMode);
                }

                if (previewMode)
                {
                    _previewBuffer.Add(new PreviewRowItem(unit, finalContent, layout));
                }
                else
                {
                    directToApply.Add((outcome, unit, finalContent));
                }
            }
        }

        if (previewMode)
        {
            _progressWindow?.UpdateProgress(
                _processedBatches,
                _totalBatches,
                _previewBuffer.Sum(x => x.Unit.EntityCount),
                _cacheHits + _glossaryFastHits,
                _skippedUnsupported + _skippedNonTranslatable,
                _failed,
                $"已准备批次 {_processedBatches}/{_totalBatches}（等待统一校对）");
            return;
        }

        if (directToApply.Count > 0)
        {
            var applyResult = ApplyUnitsIsolated(
                document,
                directToApply.Select(x => (x.Unit, x.FinalText, (double?)null)).ToList(),
                layout);
            foreach (var detail in applyResult.Errors.Take(4))
            {
                editor.WriteMessage($"\n{detail}");
            }
            if (applyResult.Errors.Count > 4)
            {
                editor.WriteMessage($"\n……另有 {applyResult.Errors.Count - 4} 项写回失败，详见日志。");
            }
        }

        var statusLine = $"进度 {_processedBatches}/{_totalBatches} 批：累计写回 {_applied}，本地快译/缓存 {_cacheHits + _glossaryFastHits}，失败 {_failed}";
        _progressWindow?.UpdateProgress(
            _processedBatches,
            _totalBatches,
            _applied,
            _cacheHits + _glossaryFastHits,
            _skippedUnsupported + _skippedNonTranslatable,
            _failed,
            statusLine);
    }

    /// <summary>
    /// 在一个外层事务中逐个写回，每个单元使用独立的嵌套事务：
    /// 单个对象失败（如锁定图层、对象已删除）只回滚它自己，不影响同批其他对象；
    /// 已写回计数在外层事务成功提交后才累加，确保统计与图纸实际状态一致。
    /// </summary>
    private ApplyBatchResult ApplyUnitsIsolated(
        Document document,
        IReadOnlyList<(TranslationUnit Unit, string FinalText, double? ExplicitHeightOverride)> units,
        LayoutSettings layout)
    {
        var errors = new List<string>();
        var committedHistory = new List<TranslationHistoryEntry>();
        var succeededEntities = 0;
        var failedEntities = 0;
        var now = DateTimeOffset.Now;
        var srcLang = _settings?.Provider.SourceLanguage ?? "zh";
        var dstLang = _settings?.Provider.TargetLanguage ?? "en";
        var outputMode = TranslationOutputModes.Normalize(_settings?.Translation.OutputMode);

        try
        {
            using (document.LockDocument())
            using (var outer = document.Database.TransactionManager.StartTransaction())
            {
                foreach (var (unit, finalText, explicitHeightOverride) in units)
                {
                    string? err = null;
                    var ok = false;
                    TranslationHistoryEntry? historyEntry = null;
                    try
                    {
                        using var inner = document.Database.TransactionManager.StartTransaction();
                        ok = ApplyUnitInTransaction(
                            inner,
                            document.Database,
                            unit,
                            finalText,
                            layout,
                            explicitHeightOverride,
                            now,
                            srcLang,
                            dstLang,
                            outputMode,
                            out historyEntry,
                            out err);
                        if (ok)
                        {
                            inner.Commit();
                        }
                        else
                        {
                            inner.Abort();
                        }
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        historyEntry = null;
                        err = TranslationSessionRegistry.DescribeWriteError(ex);
                    }

                    if (ok)
                    {
                        succeededEntities += unit.EntityCount;
                        if (historyEntry is not null)
                        {
                            committedHistory.Add(historyEntry);
                        }
                    }
                    else
                    {
                        failedEntities += unit.EntityCount;
                        if (!string.IsNullOrWhiteSpace(err))
                        {
                            errors.Add($"{unit.DisplayHandle}：{err}");
                            _logger.Write(new { requestId = _requestId, command = _commandName, handle = unit.DisplayHandle, result = "apply-skipped", reason = err });
                        }
                    }
                }

                // 若穿透修改了图块定义内部静态文字，通知所有对应图块引用实例刷新显示缓存
                if (succeededEntities > 0 && _penetratedBlockRefIds.Count > 0)
                {
                    foreach (var brId in _penetratedBlockRefIds)
                    {
                        if (!brId.IsValid || brId.IsErased) continue;
                        try
                        {
                            if (outer.GetObject(brId, OpenMode.ForWrite, false) is BlockReference br)
                            {
                                br.RecordGraphicsModified(true);
                            }
                        }
                        catch { }
                    }
                }

                outer.Commit();
            }

            _applied += succeededEntities;
            _failed += failedEntities;
            if (succeededEntities > 0)
            {
                _hasUnrenderedChanges = true;
            }

            if (committedHistory.Count > 0)
            {
                try
                {
                    var identity = TranslationHistoryApplier.ResolveIdentity(document);
                    TranslationHistoryService.Default.AppendEntries(identity, committedHistory);
                }
                catch
                {
                    // 历史落盘异常不应影响已提交的图纸翻译结果。
                }

                if (_settings?.Translation.UseTranslationMemory != false &&
                    outputMode is TranslationOutputModes.Replace or TranslationOutputModes.BilingualSeparateLayer)
                {
                    try
                    {
                        // 仅将已成功写回的单实体纯文本沉淀进 TM，避免多段 MergedMText 与 MText 控制码污染 20k 记忆库
                        var tmPairs = committedHistory
                            .Where(h => !string.Equals(h.Kind, HistoryEntryKinds.MergedMText, StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrWhiteSpace(h.SourceContent) &&
                                        !string.IsNullOrWhiteSpace(h.CurrentTranslatedContent) &&
                                        MTextFormatProtector.Protect(h.SourceContent, isMText: true).Tokens.Count == 0 &&
                                        MTextFormatProtector.Protect(h.CurrentTranslatedContent, isMText: true).Tokens.Count == 0)
                            .Select(h => (h.SourceContent, h.CurrentTranslatedContent))
                            .ToList();
                        if (tmPairs.Count > 0)
                        {
                            TranslationMemoryService.Default.RecordBatch(
                                tmPairs,
                                srcLang,
                                dstLang,
                                _settings?.Translation.DrawingStandard,
                                _settings?.Translation.Discipline,
                                isVerified: false);
                        }
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            // 外层事务本身失败（极少见，例如文档锁定冲突）：本轮全部视为未写回
            _failed += units.Sum(x => x.Unit.EntityCount);
            var reason = TranslationSessionRegistry.DescribeWriteError(ex);
            errors.Add($"写回图纸事务异常：{reason}");
            _logger.Write(new { requestId = _requestId, command = _commandName, result = "apply-failed", error = reason });
        }

        return new ApplyBatchResult(succeededEntities, errors);
    }

    private sealed record ApplyBatchResult(int AppliedEntities, IReadOnlyList<string> Errors);

    private bool ApplyUnitInTransaction(
        Transaction transaction,
        Database database,
        TranslationUnit unit,
        string finalContent,
        LayoutSettings layout,
        double? explicitHeightOverride,
        DateTimeOffset timestamp,
        string sourceLanguage,
        string targetLanguage,
        string outputMode,
        out TranslationHistoryEntry? historyEntry,
        out string? error)
    {
        error = null;
        historyEntry = null;
        var isSeparateBilingualLayer = outputMode == TranslationOutputModes.BilingualSeparateLayer;
        if (unit.IsMergedBlock && unit.MergedBlock is not null)
        {
            if (_designNoteLayoutService.TryApplyMergedMTextBlock(
                    transaction,
                    database,
                    unit.MergedBlock,
                    finalContent,
                    layout,
                    out var msg,
                    out var createdHandle,
                    out var sourceSnapshots,
                    out var actualWritten,
                    explicitHeightOverride,
                    separateBilingualLayer: isSeparateBilingualLayer,
                    targetLanguage: targetLanguage))
            {
                var (_, dstMergedLayer) = BilingualLayerNaming.BuildLayerPair(unit.Layer, targetLanguage);
                historyEntry = new TranslationHistoryEntry
                {
                    Timestamp = timestamp,
                    Command = _commandName,
                    SourceLanguage = sourceLanguage,
                    TargetLanguage = targetLanguage,
                    OutputMode = outputMode,
                    Kind = HistoryEntryKinds.MergedMText,
                    EntityType = $"设计说明({unit.EntityCount}行→MText)",
                    Layer = isSeparateBilingualLayer ? dstMergedLayer : unit.Layer,
                    OriginalLayer = unit.Layer,
                    TargetHandle = createdHandle,
                    SourceContent = unit.SourceContent,
                    InitialTranslatedContent = actualWritten,
                    CurrentTranslatedContent = actualWritten,
                    SupportsMultiLine = true,
                    IsMText = true,
                    IsDimension = false,
                    MergedSources = sourceSnapshots,
                    Status = HistoryEntryStatuses.Applied
                };
                return true;
            }
            error = msg;
            return false;
        }

        var item = unit.SingleItem!;
        if (CadTextAccess.HasSourceConflict(transaction, item.Snapshot))
        {
            error = "原文已被外部修改，跳过写回";
            return false;
        }

        if (isSeparateBilingualLayer)
        {
            if (!BilingualLayerService.TryWriteSingleEntityToSeparateLayer(
                    transaction,
                    database,
                    item.Snapshot,
                    finalContent,
                    targetLanguage,
                    layout,
                    explicitHeightOverride,
                    out var clonedHandle,
                    out var dstLayerName,
                    out var origLayerName,
                    out var clonedActualText,
                    out var cloneErr))
            {
                error = cloneErr;
                return false;
            }

            historyEntry = new TranslationHistoryEntry
            {
                Timestamp = timestamp,
                Command = _commandName,
                SourceLanguage = sourceLanguage,
                TargetLanguage = targetLanguage,
                OutputMode = outputMode,
                Kind = HistoryEntryKinds.BilingualClonedEntity,
                EntityType = item.Snapshot.DisplayObjectType,
                Layer = dstLayerName,
                OriginalLayer = origLayerName,
                TargetHandle = clonedHandle,
                SourceEntityHandle = item.Snapshot.Handle,
                SourceContent = item.Snapshot.SourceContent,
                InitialTranslatedContent = clonedActualText,
                CurrentTranslatedContent = clonedActualText,
                SupportsMultiLine = item.Snapshot.SupportsMultiLine,
                IsMText = item.Snapshot.IsMText,
                IsDimension = item.Snapshot.IsDimension,
                OriginalWidthFactor = item.Snapshot.WidthFactor,
                OriginalHeight = item.Snapshot.TextHeight,
                OriginalLayoutWidth = item.Snapshot.LayoutWidth,
                Status = HistoryEntryStatuses.Applied
            };
            return true;
        }

        if (_mode == TranslationMode.DesignNote)
        {
            if (!_designNoteLayoutService.TryApplySingleDesignNote(
                    transaction,
                    database,
                    item,
                    finalContent,
                    layout,
                    out var layoutMsg,
                    explicitHeightOverride))
            {
                error = layoutMsg;
                return false;
            }
        }
        else
        {
            CadTextAccess.Write(transaction, database, item.Snapshot, finalContent, layout, explicitHeightOverride);
        }

        var writtenSnapshot = CadTextAccess.Read(transaction, item.Snapshot.ObjectId);
        var actualText = writtenSnapshot?.SourceContent ?? finalContent;
        historyEntry = new TranslationHistoryEntry
        {
            Timestamp = timestamp,
            Command = _commandName,
            SourceLanguage = sourceLanguage,
            TargetLanguage = targetLanguage,
            OutputMode = outputMode,
            Kind = HistoryEntryKinds.SingleEntity,
            EntityType = item.Snapshot.DisplayObjectType,
            Layer = item.Snapshot.Layer,
            TargetHandle = item.Snapshot.Handle,
            SourceContent = item.Snapshot.SourceContent,
            InitialTranslatedContent = actualText,
            CurrentTranslatedContent = actualText,
            SupportsMultiLine = item.Snapshot.SupportsMultiLine,
            IsMText = item.Snapshot.IsMText,
            IsDimension = item.Snapshot.IsDimension,
            OriginalWidthFactor = item.Snapshot.WidthFactor,
            OriginalHeight = item.Snapshot.TextHeight,
            OriginalLayoutWidth = item.Snapshot.LayoutWidth,
            Status = HistoryEntryStatuses.Applied
        };
        return true;
    }

    private void ShowPreviewAndApply()
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            EndSession();
            return;
        }

        var document = _document!;
        _awaitingPreviewDecision = true;

        // 翻译已完成，先暂停轮询定时器，交由非模态校对窗口等待用户定位核对与确认
        try { _flushTimer?.Stop(); } catch { }
        try { Application.Idle -= OnApplicationIdle; } catch { }

        _progressWindow?.SafeClose();
        _progressWindow = null;

        var layout = _settings?.Layout ?? new LayoutSettings();
        _activePreviewWindow = TranslationPreviewWindow.ShowModeless(
            document,
            _previewBuffer,
            _mode,
            layout,
            _settings?.Translation.DrawingStandard,
            confirmed => CompletePreviewDecision(document, layout, confirmed));
    }

    private void CompletePreviewDecision(Document document, LayoutSettings layout, bool confirmed)
    {
        _activePreviewWindow = null;
        _awaitingPreviewDecision = false;

        if (!confirmed || !TranslationSessionRegistry.IsDocumentAlive(document))
        {
            _cancelReason ??= "用户在校对预览窗口取消了写回。";
            _cancelled = true;
            EndSession();
            return;
        }

        var selectedRows = _previewBuffer.Where(x => x.Selected && !string.IsNullOrWhiteSpace(x.FinalText)).ToList();
        if (selectedRows.Count == 0)
        {
            EndSession();
            return;
        }

        var result = ApplyUnitsIsolated(
            document,
            selectedRows.Select(r => (r.Unit, r.FinalText, r.ExplicitHeightOverride)).ToList(),
            layout);

        // 仅当写回至少成功提交时，才把用户在校对窗口中手工编辑过的纯文本沉淀为“人工审定”记忆
        var verifiedRows = result.AppliedEntities > 0
            ? selectedRows
                .Where(r => r.TextManuallyEdited &&
                            !r.Unit.IsMergedBlock &&
                            r.Unit.Tokens.Count == 0 &&
                            (_settings?.Translation.OutputMode ?? TranslationOutputModes.Replace) is TranslationOutputModes.Replace or TranslationOutputModes.BilingualSeparateLayer)
                .Select(r => (r.Unit.SourceContent, r.FinalText))
                .ToList()
            : new List<(string, string)>();
        if (verifiedRows.Count > 0 && _settings is not null)
        {
            try
            {
                TranslationMemoryService.Default.RecordBatch(
                    verifiedRows,
                    _settings.Provider.SourceLanguage,
                    _settings.Provider.TargetLanguage,
                    _settings.Translation.DrawingStandard,
                    _settings.Translation.Discipline,
                    isVerified: true);
            }
            catch { }
        }
        foreach (var detail in result.Errors.Take(4))
        {
            document.Editor.WriteMessage($"\n{detail}");
        }

        EndSession();
    }

    private void EndSession()
    {
        if (_ended) return;
        _ended = true;

        try
        {
            if (_flushTimer is not null)
            {
                _flushTimer.Stop();
                _flushTimer.Tick -= OnFlushTimerTick;
                _flushTimer = null;
            }
        }
        catch { }

        try { Application.Idle -= OnApplicationIdle; } catch { }
        TranslationSessionRegistry.Unregister(_requestId);

        // 只在图纸空闲时 Regen；若用户正在执行其他命令则跳过（实体已通过 RecordGraphicsModified 刷新显示）
        if (_hasUnrenderedChanges && TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
        {
            TryRegen(_document!);
        }

        var totalSkipped = _skippedUnsupported + _skippedNonTranslatable;
        var fastText = _glossaryFastHits > 0 ? $"（含词库 0ms 直译 {_glossaryFastHits}）" : string.Empty;
        var mergeText = _mergedBlockCount > 0 ? $"，整段定宽重排 {_mergedBlockCount} 处" : string.Empty;
        var summary = _cancelled
            ? $"{_cancelReason ?? "翻译任务已中止。"} 已写回 {_applied}，复用/快译 {_cacheHits + _glossaryFastHits}{fastText}，失败 {_failed}，跳过 {totalSkipped}。"
            : $"翻译完成：已写回 {_applied}{mergeText}，复用/快译 {_cacheHits + _glossaryFastHits}{fastText}，失败 {_failed}，跳过 {totalSkipped}。可用 UNDO 撤销。";

        _progressWindow?.MarkCompleted(!_cancelled && _failed == 0, summary);

        _logger.Write(new
        {
            requestId = _requestId,
            command = _commandName,
            result = _cancelled ? "cancelled" : "completed",
            selected = _totalEntities,
            batches = _totalBatches,
            mergedBlocks = _mergedBlockCount,
            applied = _applied,
            cacheHits = _cacheHits,
            glossaryFastHits = _glossaryFastHits,
            failed = _failed,
            skippedUnsupported = _skippedUnsupported,
            skippedNonTranslatable = _skippedNonTranslatable,
            cancelReason = _cancelReason
        });

        if (TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            try
            {
                _document!.Editor.WriteMessage($"\n{AppVersionInfo.ProductName} {summary}\n");
            }
            catch { }
        }

        // 注意：_cts 的 Dispose 由后台任务延续统一完成，避免取消瞬间提前 Dispose 引发 ObjectDisposedException
        InvokeOnSessionCompletedSafe();
    }

    private void InvokeOnSessionCompletedSafe()
    {
        var cb = Interlocked.Exchange(ref _onSessionCompleted, null);
        if (cb is null || _cancelled) return;
        try
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(cb, DispatcherPriority.ApplicationIdle);
        }
        catch { }
    }

    private async Task<BatchOutcome> TranslateBatchWithFallbackAsync(
        UnitBatch batch,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        // 整段合并块（设计说明或自动合并的断句块）：走结构化逐段翻译通道（零 \P 占位符噪音、支持递归折半兜底）
        if (batch.Units.Count == 1 && batch.Units[0].IsMergedBlock && batch.Units[0].MergedBlock is not null)
        {
            var unit = batch.Units[0];
            var messages = new List<string>();
            try
            {
                var stitched = await TranslateMergedBlockStructuredAsync(unit, settings, messages, cancellationToken).ConfigureAwait(false);
                var preRestored = unit with { PreRestored = true };
                var map = new Dictionary<string, string>(StringComparer.Ordinal) { [preRestored.Id] = stitched };
                return new BatchOutcome(batch.Id, new[] { preRestored }, map, messages, null, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new BatchOutcome(batch.Id, batch.Units, new Dictionary<string, string>(StringComparer.Ordinal), messages, ex.Message, false);
            }
        }

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        var preRestoredIds = new HashSet<string>(StringComparer.Ordinal);
        var uncachedUnits = new List<TranslationUnit>();
        var ctx = _pipelineContext ?? TextPipelineContext.Create(settings, _glossaryMatcher);

        foreach (var unit in batch.Units)
        {
            var prepared = unit.Prepared ?? TextTranslationPipeline.Prepare(
                unit.SourceContent,
                unit.SingleItem?.Snapshot.IsMText ?? false,
                unit.SingleItem?.Snapshot.IsDimension ?? false,
                ctx);

            // 0-3. 统一本地 0ms 快路径：纯配筋 → 人工审定 TM → 精确专业词库 → 普通 TM（在 PlaceholderLock 之前生效）
            if (!unit.IsMergedBlock &&
                TextTranslationPipeline.TryResolveLocalFastPath(prepared, ctx, out var fastRestored, out var hitKind))
            {
                merged[unit.Id] = fastRestored;
                preRestoredIds.Add(unit.Id);
                if (hitKind is "rebar" or "glossary")
                {
                    Interlocked.Add(ref _glossaryFastHits, unit.EntityCount);
                }
                else
                {
                    Interlocked.Add(ref _cacheHits, unit.EntityCount);
                }
                continue;
            }

            if (_sessionCache.TryGetValue(prepared.CacheKey, out var cached) &&
                TextTranslationPipeline.TryRestoreCombinedTokens(cached, unit.Tokens, _glossaryService, out _, out _))
            {
                merged[unit.Id] = cached;
                Interlocked.Add(ref _cacheHits, unit.EntityCount);
                continue;
            }

            uncachedUnits.Add(unit);
        }

        if (uncachedUnits.Count == 0)
        {
            return new BatchOutcome(batch.Id, batch.Units, merged, Array.Empty<string>(), null, false, preRestoredIds);
        }

        var uniqueRepresentatives = new List<TranslationUnit>();
        var duplicateGroups = new Dictionary<string, List<TranslationUnit>>(StringComparer.Ordinal);
        foreach (var unit in uncachedUnits)
        {
            var cacheKey = unit.CacheKey;
            if (!duplicateGroups.TryGetValue(cacheKey, out var list))
            {
                list = new List<TranslationUnit>();
                duplicateGroups[cacheKey] = list;
                uniqueRepresentatives.Add(unit);
            }
            list.Add(unit);
        }

        var deduplicatedBatch = new UnitBatch(batch.Id, uniqueRepresentatives, batch.ContextText);

        try
        {
            var translatedById = await TranslateUnitBatchAsync(deduplicatedBatch, settings, cancellationToken).ConfigureAwait(false);
            DistributeAndCache(uniqueRepresentatives, duplicateGroups, translatedById, merged);
            return new BatchOutcome(batch.Id, batch.Units, merged, Array.Empty<string>(), null, false, preRestoredIds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (uniqueRepresentatives.Count > 1 && !ShouldAvoidSplittingBatch(exception))
        {
            var messages = new List<string> { $"批次失败，已自动拆为单项重试：{exception.Message}" };
            foreach (var rep in uniqueRepresentatives)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var single = new UnitBatch(batch.Id + "-" + rep.Id, new[] { rep }, string.Empty);
                    var singleResult = await TranslateUnitBatchAsync(single, settings, cancellationToken).ConfigureAwait(false);
                    DistributeAndCache(new[] { rep }, duplicateGroups, singleResult, merged);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception singleException)
                {
                    messages.Add($"{rep.DisplayHandle} 降级重试失败：{singleException.Message}");
                }
            }

            return new BatchOutcome(batch.Id, batch.Units, merged, messages, null, false, preRestoredIds);
        }
        catch (Exception exception)
        {
            return new BatchOutcome(batch.Id, batch.Units, merged, Array.Empty<string>(), exception.Message, false, preRestoredIds);
        }
    }

    private async Task<string> TranslateMergedBlockStructuredAsync(
        TranslationUnit unit,
        AppSettings settings,
        List<string> messages,
        CancellationToken cancellationToken)
    {
        var block = unit.MergedBlock!;
        var paragraphs = block.LogicalParagraphs;
        var relHeights = block.ParagraphRelativeHeights;
        var ctx = _pipelineContext ?? TextPipelineContext.Create(settings, _glossaryMatcher);

        var resolvedParagraphs = new string?[paragraphs.Count];
        var toTranslate = new List<PreparedParagraph>();

        for (var i = 0; i < paragraphs.Count; i++)
        {
            var rawPara = paragraphs[i];
            if (!CadTextFilter.NeedsTranslation(rawPara, isMText: true, ctx.SourceLanguage, ctx.SkipNonTranslatableCodes, ctx.Discipline))
            {
                resolvedParagraphs[i] = rawPara;
                continue;
            }

            var prepared = TextTranslationPipeline.Prepare(rawPara, isMText: true, isDimension: false, ctx);
            if (TextTranslationPipeline.TryResolveLocalFastPath(prepared, ctx, out var fastPara, out var hitKind))
            {
                resolvedParagraphs[i] = fastPara;
                if (hitKind is "rebar" or "glossary") Interlocked.Increment(ref _glossaryFastHits);
                else Interlocked.Increment(ref _cacheHits);
                continue;
            }

            var combinedTokens = CombineTokens(prepared.FormatTokens, prepared.TermTokens);
            if (_sessionCache.TryGetValue(prepared.CacheKey, out var cached) &&
                TextTranslationPipeline.TryRestoreCombinedTokens(cached, combinedTokens, _glossaryService, out var cachedRestored, out _) &&
                !string.IsNullOrWhiteSpace(cachedRestored))
            {
                resolvedParagraphs[i] = cachedRestored;
                Interlocked.Increment(ref _cacheHits);
                continue;
            }

            toTranslate.Add(new PreparedParagraph(i, $"{unit.Id}#{i}", rawPara, prepared.FinalProtectedText, prepared.CacheKey, combinedTokens));
        }

        if (toTranslate.Count > 0)
        {
            var chunks = new List<List<PreparedParagraph>>();
            var cur = new List<PreparedParagraph>();
            var curChars = 0;
            foreach (var p in toTranslate)
            {
                if (cur.Count > 0 && (cur.Count >= MergedBlockMaxParagraphsPerRequest || curChars + p.ProtectedText.Length > MergedBlockMaxCharsPerRequest))
                {
                    chunks.Add(cur);
                    cur = new List<PreparedParagraph>();
                    curChars = 0;
                }
                cur.Add(p);
                curChars += p.ProtectedText.Length;
            }
            if (cur.Count > 0) chunks.Add(cur);

            // 复用全局并发上限（若仅 1 片直接就地执行，避免与外层 gate 产生额外并发放大）
            var chunkTasks = chunks.Select(async chunk =>
                await TranslateParagraphChunkRecursiveAsync(unit, chunk, settings, resolvedParagraphs, messages, cancellationToken).ConfigureAwait(false)
            ).ToArray();
            await Task.WhenAll(chunkTasks).ConfigureAwait(false);
        }

        var outputMode = TranslationOutputModes.Normalize(settings.Translation.OutputMode);
        var drawingStandard = DrawingStandards.Normalize(settings.Translation.DrawingStandard);
        var usUppercaseStyle = settings.Translation.UsUppercaseStyle;
        var finalLines = new List<string>(paragraphs.Count);
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var originalRaw = paragraphs[i];
            var translated = resolvedParagraphs[i];
            if (string.IsNullOrWhiteSpace(translated))
            {
                throw new InvalidOperationException($"设计说明第 {i + 1} 段未返回有效译文，已中止整段替换以保护原文。");
            }

            // 若该段为未翻译保留的原样工程代号（与原文一致），则保持原样不改大小写
            var normalizedParagraph = string.Equals(originalRaw, translated, StringComparison.Ordinal)
                ? translated!
                : DrawingStandardFormatter.Format(
                    translated!,
                    settings.Provider.TargetLanguage,
                    drawingStandard,
                    usUppercaseStyle,
                    isMText: true);
            var formatted = CadTextFilter.FormatOutput(originalRaw, normalizedParagraph, supportsMultiLine: true, outputMode);
            // 若该段原字高明显大于正文基准字高（例如首行“结构设计说明”大标题），保留其相对字高倍率
            if (i < relHeights.Count && relHeights[i] > 1.15 && relHeights[i] <= 2.2 &&
                MTextFormatProtector.HasBalancedBraces(formatted))
            {
                var hScale = relHeights[i].ToString("0.##", CultureInfo.InvariantCulture);
                formatted = $@"{{\H{hScale}x;{formatted}}}";
            }
            finalLines.Add(formatted);
        }

        return string.Join(@"\P", finalLines);
    }

    private async Task TranslateParagraphChunkRecursiveAsync(
        TranslationUnit unit,
        List<PreparedParagraph> chunk,
        AppSettings settings,
        string?[] resolvedParagraphs,
        List<string> messages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyDictionary<string, string>? hints = null;
        if (_glossaryMode == GlossaryConstraintModes.PromptHints && _glossaryMatcher is not null && !_glossaryMatcher.IsEmpty)
        {
            hints = _glossaryMatcher.FindRelevantTerms(chunk.Select(x => x.ProtectedText), maxTerms: 40);
        }

        var requests = chunk.Select((p, idx) => new TranslationRequestItem(
            p.RequestId,
            p.ProtectedText,
            null,
            unit.Layer,
            "DesignNoteParagraph",
            idx == 0 && hints is not null && hints.Count > 0 ? hints : null)).ToArray();

        try
        {
            var results = await _provider.TranslateAsync(requests, settings, cancellationToken).ConfigureAwait(false);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in results)
            {
                if (r.Success && !string.IsNullOrWhiteSpace(r.TranslatedText))
                {
                    map[r.Id] = r.TranslatedText!;
                }
            }

            var missing = new List<PreparedParagraph>();
            foreach (var p in chunk)
            {
                if (map.TryGetValue(p.RequestId, out var rawTranslated) &&
                    TextTranslationPipeline.TryRestoreCombinedTokens(rawTranslated, p.Tokens, _glossaryService, out var restored, out _) &&
                    !string.IsNullOrWhiteSpace(restored))
                {
                    _sessionCache[p.CacheKey] = rawTranslated;
                    resolvedParagraphs[p.Index] = restored;
                }
                else
                {
                    missing.Add(p);
                }
            }

            // 若有个别段落漏返或占位符校验未过，单独补译缺失段落
            if (missing.Count > 0 && missing.Count < chunk.Count)
            {
                lock (messages) messages.Add($"整段中有 {missing.Count} 条漏译或格式需补校，已自动补译。");
                foreach (var m in missing)
                {
                    await TranslateParagraphChunkRecursiveAsync(unit, new List<PreparedParagraph> { m }, settings, resolvedParagraphs, messages, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (missing.Count == chunk.Count)
            {
                throw new InvalidOperationException("当前段落分片未返回可恢复的译文。");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (chunk.Count > 1 && !ShouldAvoidSplittingBatch(ex))
        {
            // 折半拆小再译，彻底解决大段触发输出长度上限（finish_reason=length）或 JSON 截断的问题
            var mid = chunk.Count / 2;
            lock (messages) messages.Add($"段落分片（{chunk.Count} 条）遇到异常（{ex.Message}），自动折半为 {mid}+{chunk.Count - mid} 条继续翻译。");
            await TranslateParagraphChunkRecursiveAsync(unit, chunk.GetRange(0, mid), settings, resolvedParagraphs, messages, cancellationToken).ConfigureAwait(false);
            await TranslateParagraphChunkRecursiveAsync(unit, chunk.GetRange(mid, chunk.Count - mid), settings, resolvedParagraphs, messages, cancellationToken).ConfigureAwait(false);
        }
    }

    private void DistributeAndCache(
        IReadOnlyList<TranslationUnit> representatives,
        Dictionary<string, List<TranslationUnit>> duplicateGroups,
        Dictionary<string, string> translatedById,
        Dictionary<string, string> targetMerged)
    {
        foreach (var rep in representatives)
        {
            if (!translatedById.TryGetValue(rep.Id, out var translated) || string.IsNullOrWhiteSpace(translated))
            {
                continue;
            }

            // 先校验格式/术语占位符能否无损恢复，严防坏结果污染 _sessionCache 毒化后续相同图元
            var restoreOk = TextTranslationPipeline.TryRestoreCombinedTokens(translated, rep.Tokens, _glossaryService, out _, out _);
            if (restoreOk)
            {
                _sessionCache[rep.CacheKey] = translated;
            }

            if (duplicateGroups.TryGetValue(rep.CacheKey, out var duplicates))
            {
                for (var i = 0; i < duplicates.Count; i++)
                {
                    targetMerged[duplicates[i].Id] = translated;
                    if (i > 0)
                    {
                        Interlocked.Add(ref _cacheHits, duplicates[i].EntityCount);
                    }
                }
            }
            else
            {
                targetMerged[rep.Id] = translated;
            }
        }
    }

    private async Task<Dictionary<string, string>> TranslateUnitBatchAsync(
        UnitBatch batch,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string>? glossaryHints = null;
        if (_glossaryMode == GlossaryConstraintModes.PromptHints && _glossaryMatcher is not null && !_glossaryMatcher.IsEmpty)
        {
            glossaryHints = _glossaryMatcher.FindRelevantTerms(batch.Units.Select(x => x.ProtectedText), maxTerms: 40);
        }

        var combinedContext = string.IsNullOrWhiteSpace(batch.ContextText)
            ? _sheetContextHint
            : string.IsNullOrWhiteSpace(_sheetContextHint)
                ? batch.ContextText
                : _sheetContextHint + "\n" + batch.ContextText;

        var requests = batch.Units
            .Select((unit, idx) => new TranslationRequestItem(
                unit.Id,
                unit.ProtectedText,
                idx == 0 && !string.IsNullOrWhiteSpace(combinedContext) ? combinedContext : null,
                unit.Layer,
                unit.EntityType,
                idx == 0 && glossaryHints is not null && glossaryHints.Count > 0 ? glossaryHints : null))
            .ToArray();

        var results = await _provider.TranslateAsync(requests, settings, cancellationToken).ConfigureAwait(false);
        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            if (result.Success && !string.IsNullOrWhiteSpace(result.TranslatedText))
            {
                translated[result.Id] = result.TranslatedText!;
            }
        }

        if (translated.Count == 0)
        {
            throw new InvalidOperationException("翻译服务未返回任何可写回的实体译文。");
        }

        return translated;
    }

    private static void TryRegen(Document document)
    {
        try
        {
            if (ReferenceEquals(Application.DocumentManager.MdiActiveDocument, document))
            {
                document.Editor.Regen();
            }
        }
        catch { }
    }

    private bool TryRestore(IReadOnlyDictionary<string, string> tokens, string translatedText, out string? restored, out string? error)
    {
        var formatTokens = tokens
            .Where(x => x.Key.StartsWith(MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value);
        var termTokens = tokens
            .Where(x => !x.Key.StartsWith(MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value);

        if (termTokens.Count > 0 && !_glossaryService.ValidateTokens(translatedText, termTokens))
        {
            restored = null;
            error = "术语占位符缺失或被改写";
            return false;
        }

        var withTerms = _glossaryService.RestoreTerms(translatedText, termTokens);
        return MTextFormatProtector.TryRestore(withTerms, formatTokens, out restored, out error);
    }

    private static List<TranslationTaskItem> Extract(
        Database database,
        IReadOnlyCollection<ObjectId> ids,
        AppSettings settings,
        out List<ObjectId> penetratedBlockRefIds)
    {
        var items = new List<TranslationTaskItem>();
        var seenHandles = new HashSet<string>(StringComparer.Ordinal);

        using var transaction = database.TransactionManager.StartTransaction();
        var snapshots = CadTextAccess.ExtractFromIds(
            transaction,
            ids,
            settings.Translation,
            settings.Layout,
            out penetratedBlockRefIds);

        foreach (var snapshot in snapshots)
        {
            if (string.IsNullOrWhiteSpace(snapshot.SourceContent) || !seenHandles.Add(snapshot.Handle))
            {
                continue;
            }

            // 双语分图层模式下自动跳过原文字备份层（*_SRC）与译文专层（*_EN/*_ZH/*_RU），防止二次框选污染原文层或重复克隆
            var isBilingualLayerOutput = TranslationOutputModes.Normalize(settings.Translation.OutputMode) == TranslationOutputModes.BilingualSeparateLayer;
            if (BilingualLayerNaming.IsSourceTextLayer(snapshot.Layer) ||
                (isBilingualLayerOutput && BilingualLayerNaming.IsTranslatedTextLayer(snapshot.Layer)))
            {
                continue;
            }

            if (CadTextFilter.MatchesProtectedKeywords(snapshot.SourceContent, snapshot.OwnerBlockName, settings.Translation.ProtectedKeywords))
            {
                items.Add(new TranslationTaskItem(
                    snapshot,
                    snapshot.SourceContent,
                    new Dictionary<string, string>(),
                    null,
                    TranslationItemStatus.Skipped,
                    "PROTECTED_KEYWORD",
                    "命中保护关键词/块名白名单，自动跳过。"));
                continue;
            }

            if (snapshot.HasFormatRisk)
            {
                items.Add(new TranslationTaskItem(
                    snapshot,
                    snapshot.SourceContent,
                    new Dictionary<string, string>(),
                    null,
                    TranslationItemStatus.Skipped,
                    "UNSUPPORTED_MTEXT",
                    "检测到字段或堆叠内容，默认安全跳过。"));
                continue;
            }

            if (!CadTextFilter.NeedsTranslation(
                    snapshot.SourceContent,
                    snapshot.IsMText,
                    settings.Provider.SourceLanguage,
                    settings.Translation.SkipNonTranslatableCodes,
                    settings.Translation.Discipline))
            {
                items.Add(new TranslationTaskItem(
                    snapshot,
                    snapshot.SourceContent,
                    new Dictionary<string, string>(),
                    null,
                    TranslationItemStatus.Skipped,
                    "NON_TRANSLATABLE",
                    "不含源语言文字或为纯工程编号，自动跳过。"));
                continue;
            }

            items.Add(new TranslationTaskItem(
                snapshot,
                snapshot.SourceContent,
                new Dictionary<string, string>(),
                null,
                TranslationItemStatus.Pending,
                null,
                null));
        }
        transaction.Commit();
        return items;
    }

    private static bool ShouldAvoidSplittingBatch(Exception exception)
    {
        if (exception is HttpRequestException http)
        {
            var code = RuntimeCompatibility.GetStatusCode(http);
            return code is HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound
                or (HttpStatusCode)402
                or (HttpStatusCode)429;
        }
        return false;
    }

    private sealed record PreparedParagraph(
        int Index,
        string RequestId,
        string RawMText,
        string ProtectedText,
        string CacheKey,
        IReadOnlyDictionary<string, string> Tokens);

    private sealed record UnitBatch(string Id, IReadOnlyList<TranslationUnit> Units, string ContextText);

    private sealed record BatchOutcome(
        string BatchId,
        IReadOnlyList<TranslationUnit> Units,
        IReadOnlyDictionary<string, string> Translations,
        IReadOnlyList<string> Messages,
        string? ErrorMessage,
        bool IsFatal,
        HashSet<string>? PreRestoredIds = null)
    {
        public static BatchOutcome Fatal(string error) => new(
            "fatal",
            Array.Empty<TranslationUnit>(),
            new Dictionary<string, string>(StringComparer.Ordinal),
            Array.Empty<string>(),
            error,
            true);
    }
}

public sealed record TranslationUnit(
    string Id,
    bool IsMergedBlock,
    TranslationTaskItem? SingleItem,
    MergedParagraphBlock<TranslationTaskItem>? MergedBlock,
    string SourceContent,
    string ProtectedText,
    IReadOnlyDictionary<string, string> Tokens,
    string Layer,
    string EntityType,
    bool SupportsMultiLine,
    int EntityCount,
    double BaseTextHeight = 0,
    bool PreRestored = false,
    PreparedTextPayload? Prepared = null)
{
    public string CacheKey => Prepared?.CacheKey ?? ProtectedText;

    public string DisplayHandle => IsMergedBlock
        ? $"整段({EntityCount}行→MText)"
        : SingleItem?.Snapshot.Handle ?? Id;

    public string DisplayType => IsMergedBlock
        ? $"定宽整段({EntityCount}→MText)"
        : EntityType;

    public static TranslationUnit FromSingle(TranslationTaskItem item, PreparedTextPayload? prepared = null) => new(
        item.Snapshot.Handle,
        IsMergedBlock: false,
        SingleItem: item,
        MergedBlock: null,
        SourceContent: item.Snapshot.SourceContent,
        ProtectedText: item.ProtectedText,
        Tokens: item.Tokens,
        Layer: item.Snapshot.Layer,
        EntityType: item.Snapshot.DisplayObjectType,
        SupportsMultiLine: item.Snapshot.SupportsMultiLine,
        EntityCount: 1,
        BaseTextHeight: item.Snapshot.TextHeight,
        PreRestored: false,
        Prepared: prepared);

    public static TranslationUnit FromMergedBlock(MergedParagraphBlock<TranslationTaskItem> block)
    {
        var anchorIdx = Math.Max(0, Math.Min(block.Items.Count - 1, block.BodyAnchorIndex));
        var anchor = block.Items[anchorIdx].Snapshot;
        return new TranslationUnit(
            "BLK-" + anchor.Handle,
            IsMergedBlock: true,
            SingleItem: null,
            MergedBlock: block,
            SourceContent: block.MergedRawMText,
            ProtectedText: block.MergedRawMText,
            Tokens: new Dictionary<string, string>(),
            Layer: anchor.Layer,
            EntityType: "MergedMText",
            SupportsMultiLine: true,
            EntityCount: block.Items.Count,
            BaseTextHeight: anchor.TextHeight);
    }
}

public sealed class PreviewRowItem : INotifyPropertyChanged
{
    private readonly bool _globalHeightLocked;
    private double _targetTextHeight;
    private bool _heightManuallyEdited;
    private bool _textManuallyEdited;
    private bool _selected = true;
    private string _finalText;

    public PreviewRowItem(TranslationUnit unit, string finalText, LayoutSettings? layout = null)
    {
        Unit = unit;
        _finalText = finalText;
        OriginalTextHeight = unit.BaseTextHeight > 0.001 ? Math.Round(unit.BaseTextHeight, 3) : 2.5;
        _targetTextHeight = Math.Round(TextStyleAdjustCalculator.ComputeTargetHeight(OriginalTextHeight, layout), 3);
        _globalHeightLocked = TextStyleAdjustCalculator.HasCustomHeightAdjustment(layout);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TranslationUnit Unit { get; }

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            OnPropertyChanged(nameof(Selected));
        }
    }

    public string Handle => Unit.DisplayHandle;
    public string EntityType => Unit.DisplayType;
    public string Layer => Unit.Layer;
    public string SourcePreview => MTextFormatProtector.StripForAnalysis(Unit.SourceContent, Unit.IsMergedBlock || (Unit.SingleItem?.Snapshot.IsMText ?? false));

    public double OriginalTextHeight { get; }
    public double TargetTextHeight => _targetTextHeight;
    public bool HeightManuallyEdited => _heightManuallyEdited;
    public bool TextManuallyEdited => _textManuallyEdited;

    /// <summary>
    /// 当用户在校对窗口中手动编辑或批量设置了该行字高时返回锁定字高，否则返回 null（沿用全局“字高调节”规则）。
    /// </summary>
    public double? ExplicitHeightOverride => _heightManuallyEdited ? _targetTextHeight : null;

    public string HeightToolTip => _heightManuallyEdited
        ? $"已手动锁定字高 {_targetTextHeight.ToString("0.###", CultureInfo.InvariantCulture)}（原字高 {OriginalTextHeight.ToString("0.###", CultureInfo.InvariantCulture)}，写回时不再自动缩小）"
        : _globalHeightLocked
            ? $"已按「字高调节」锁定字高 {_targetTextHeight.ToString("0.###", CultureInfo.InvariantCulture)}（原字高 {OriginalTextHeight.ToString("0.###", CultureInfo.InvariantCulture)}）；双击可单独覆写"
            : $"当前为防重叠自适应模式（原字高 {OriginalTextHeight.ToString("0.###", CultureInfo.InvariantCulture)}）；双击可单独修改并锁定该行字高（0.05–9999，输入 0 锁定原字高）";

    /// <summary>
    /// 供校对表格显示与双击编辑的字高文本。输入有效数值后自动锁定该行字高，写回时不被防重叠逻辑缩小。
    /// </summary>
    public string EditableHeightText
    {
        get => _targetTextHeight.ToString("0.###", CultureInfo.InvariantCulture);
        set
        {
            if (TextStyleAdjustCalculator.TryParsePreviewHeight(value, out var parsed, out var restoreOriginal))
            {
                _targetTextHeight = restoreOriginal ? OriginalTextHeight : parsed;
                _heightManuallyEdited = true;
            }

            // 无论有效或无效均通知刷新，确保非法输入立即回弹为当前有效字高
            OnPropertyChanged(nameof(EditableHeightText));
            OnPropertyChanged(nameof(TargetTextHeight));
            OnPropertyChanged(nameof(HeightManuallyEdited));
            OnPropertyChanged(nameof(HeightToolTip));
        }
    }

    public void SetManualHeight(double? height, bool restoreOriginal = false)
    {
        if (restoreOriginal)
        {
            _targetTextHeight = OriginalTextHeight;
            _heightManuallyEdited = true;
        }
        else if (height.HasValue &&
                 !double.IsNaN(height.Value) &&
                 !double.IsInfinity(height.Value) &&
                 height.Value >= TextStyleAdjustCalculator.MinPreviewHeight &&
                 height.Value <= TextStyleAdjustCalculator.MaxPreviewHeight)
        {
            _targetTextHeight = Math.Round(height.Value, 3);
            _heightManuallyEdited = true;
        }
        else
        {
            return;
        }

        OnPropertyChanged(nameof(EditableHeightText));
        OnPropertyChanged(nameof(TargetTextHeight));
        OnPropertyChanged(nameof(HeightManuallyEdited));
        OnPropertyChanged(nameof(HeightToolTip));
    }

    public string FinalText
    {
        get => _finalText;
        set
        {
            _finalText = value;
            OnPropertyChanged(nameof(FinalText));
            OnPropertyChanged(nameof(EditablePreviewText));
        }
    }

    /// <summary>
    /// 供预览表格显示和编辑的多行友好文本（将 MText 的 \P 转为真实换行符，编辑后自动转回 \P）。
    /// 单行文字（DBText / 单行块属性）不支持换行：编辑时输入的换行会被替换为空格，避免把字面的 \P 写进图纸。
    /// </summary>
    public string EditablePreviewText
    {
        get => _finalText.Replace(@"\P", "\n");
        set
        {
            var normalized = (value ?? string.Empty).Replace("\r\n", "\n");
            var next = Unit.SupportsMultiLine
                ? normalized.Replace("\n", @"\P")
                : normalized.Replace("\n", " ");
            if (!string.Equals(_finalText, next, StringComparison.Ordinal))
            {
                _textManuallyEdited = true;
            }
            FinalText = next;
        }
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
