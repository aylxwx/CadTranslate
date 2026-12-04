using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadTranslate;

/// <summary>
/// 原生 AutoCAD TABLE 的安全翻译协调器（V0.8.1）：
/// - 合并单元格只处理左上角主单元格，杜绝重复翻译与写入冲突
/// - 自动跳过公式、字段、DataLink 及只读锁定单元格，智能过滤纯数字/编号单元格
/// - 内置 0ms 精确词库本地快译、缓存词库加载、DispatcherTimer + Idle 双驱动写回与结束单次 Regen
/// - 按行记录原始高度后仅应用一次最大行高倍率，彻底杜绝行高异常膨胀
/// </summary>
public sealed class TableTranslationCoordinator : ICancellableTranslationSession
{
    private readonly ITranslationProvider _provider;
    private readonly GlossaryService _glossary = new();
    private readonly AuditLogger _logger = new();
    private readonly ConcurrentQueue<TableOutcome> _completed = new();
    private readonly ConcurrentDictionary<string, string> _sessionCache = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();

    private GlossaryService.GlossaryMatcher? _glossaryMatcher;
    private string _glossaryMode = GlossaryConstraintModes.PromptHints;
    private TranslationProgressWindow? _progressWindow;
    private DispatcherTimer? _flushTimer;

    private Document? _document;
    private AppSettings? _settings;
    private string _requestId = string.Empty;
    private int _totalTables;
    private int _processedTables;
    private int _applied;
    private int _cacheHits;
    private int _skipped;
    private int _failed;
    private bool _hasUnrenderedChanges;
    private bool _flushing;
    private volatile bool _workerCompleted;
    private volatile bool _ended;
    private volatile bool _cancelled;
    private string? _cancelReason;

    public string SessionId => _requestId;
    public Document? Document => _document;

    private TableTranslationCoordinator(ITranslationProvider provider) => _provider = provider;

    public static void Run(Document document, IReadOnlyCollection<ObjectId> ids)
    {
        var settings = AppSettings.Load();
        var coordinator = new TableTranslationCoordinator(TranslationProviderFactory.Create(settings));
        coordinator.Start(document, ids, settings);
    }

    public void Cancel(string reason)
    {
        if (_ended) return;
        _cancelled = true;
        _cancelReason ??= reason;
        try { _cts.Cancel(); } catch { }
    }

    private void Start(Document document, IReadOnlyCollection<ObjectId> ids, AppSettings settings)
    {
        try
        {
            ProviderValidation.ValidateAndGetApiKey(settings);
        }
        catch (Exception ex)
        {
            document.Editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{ex.Message}\n");
            return;
        }

        var tables = Extract(document.Database, ids, settings);
        if (tables.Count == 0)
        {
            document.Editor.WriteMessage("\n未找到包含待译内容的 AutoCAD 原生 TABLE。线框+文字表格、块表格及 OLE 表格可用“普通文字翻译”处理。\n");
            return;
        }

        _glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        _glossaryMatcher = _glossary.LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            _glossaryMode != GlossaryConstraintModes.Off,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard);

        _document = document;
        _settings = settings;
        _requestId = Guid.NewGuid().ToString("N");
        _totalTables = tables.Count;

        TranslationSessionRegistry.Register(this);
        Application.Idle += OnIdle;
        try
        {
            _flushTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(80),
                DispatcherPriority.Background,
                (_, _) => DrainCompleted(),
                Dispatcher.CurrentDispatcher);
            _flushTimer.Start();
        }
        catch
        {
            _flushTimer = null;
        }

        var totalCells = tables.Sum(t => t.Cells.Count(c => !c.IsUnsafe && !c.IsNonTranslatable));
        var langLabel = LanguagePairs.FormatShort(settings.Provider.SourceLanguage, settings.Provider.TargetLanguage);
        if (settings.Translation.ShowProgressWindow)
        {
            _progressWindow = TranslationProgressWindow.ShowForSession(
                $"表格翻译（{langLabel}） · {EngineeringDisciplines.GetDisplayName(settings.Translation.Discipline)}",
                $"共 {_totalTables} 个原生表格 / {totalCells} 个待译单元格",
                _totalTables,
                () => Cancel("用户手动中止了表格翻译任务。"));
        }

        document.Editor.WriteMessage(
            $"\nTABLE 翻译（{langLabel}）：已识别 {_totalTables} 个原生表格（待译 {totalCells} 个单元格，合并单元格已自动去重）。" +
            $"将按“自动换行 → 视觉宽度微调字号 → 按行安全增高”适配。（输入 CADTRANSLATECANCEL 可中止）\n");

        _ = Task.Run(() => TranslateWorkerAsync(tables, settings, _cts.Token));
    }

    private static List<TableSnapshot> Extract(Database database, IReadOnlyCollection<ObjectId> ids, AppSettings settings)
    {
        var result = new List<TableSnapshot>();
        using var transaction = database.TransactionManager.StartTransaction();
        foreach (var id in ids)
        {
            if (!id.IsValid || id.IsErased) continue;
            if (transaction.GetObject(id, OpenMode.ForRead, false) is not Table table) continue;

            var cells = new List<TableCellSnapshot>();
            var visitedMergedAnchors = new HashSet<string>(StringComparer.Ordinal);
            var layer = table.Layer ?? string.Empty;

            for (var row = 0; row < table.Rows.Count; row++)
            {
                for (var column = 0; column < table.Columns.Count; column++)
                {
                    var cell = table.Cells[row, column];

                    if (cell.IsMerged == true)
                    {
                        var mergeRange = cell.GetMergeRange();
                        if (mergeRange is not null)
                        {
                            var anchorKey = $"{mergeRange.TopRow}:{mergeRange.LeftColumn}";
                            if (mergeRange.TopRow != row || mergeRange.LeftColumn != column || !visitedMergedAnchors.Add(anchorKey))
                            {
                                continue;
                            }
                        }
                    }

                    var text = cell.TextString ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    var unsafeReason = DetectUnsafeCellReason(cell, text);
                    var isUnsafe = unsafeReason is not null;
                    var isNonTranslatable = !isUnsafe && !CadTextFilter.NeedsTranslation(
                        text,
                        isMText: true,
                        settings.Provider.SourceLanguage,
                        settings.Translation.SkipNonTranslatableCodes);

                    cells.Add(new TableCellSnapshot(
                        row,
                        column,
                        text,
                        cell.TextHeight ?? 2.5,
                        isUnsafe,
                        isNonTranslatable,
                        unsafeReason));
                }
            }

            if (cells.Count > 0)
            {
                var hash = ComputeTableHash(cells);
                result.Add(new TableSnapshot(id, id.Handle.ToString(), layer, hash, cells));
            }
        }
        transaction.Commit();
        return result;
    }

    private static string? DetectUnsafeCellReason(Cell cell, string text)
    {
        if (cell.IsContentEditable == false) return "只读/锁定单元格";
        if (cell.IsLinked == true || !cell.DataLink.IsNull) return "外部数据链接（DataLink）";
        if (!cell.FieldId.IsNull || RuntimeCompatibility.Contains(text, "%<", StringComparison.Ordinal)) return "动态字段";
        if (cell.Contents is not null)
        {
            foreach (var content in cell.Contents)
            {
                if (content.HasFormula) return "公式单元格";
            }
        }
        if (MTextFormatProtector.HasUnsupportedSyntax(text)) return "字段/堆叠格式";
        return null;
    }

    private static string ComputeTableHash(IReadOnlyList<TableCellSnapshot> cells) =>
        AuditLogger.Hash(string.Join("|", cells.Select(x => $"{x.Row},{x.Column}={x.Source}")));

    private async Task TranslateWorkerAsync(IReadOnlyList<TableSnapshot> tables, AppSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var maxConcurrency = Math.Max(1, Math.Min(8, settings.Translation.MaxConcurrentRequests));
            using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            var tasks = tables.Select(async table =>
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
                    _completed.Enqueue(await TranslateTableAsync(table, settings, cancellationToken).ConfigureAwait(false));
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    _completed.Enqueue(TableOutcome.Failure(table, exception.Message));
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            _workerCompleted = true;
        }
    }

    private async Task<TableOutcome> TranslateTableAsync(TableSnapshot table, AppSettings settings, CancellationToken cancellationToken)
    {
        var usePlaceholderLock = _glossaryMode == GlossaryConstraintModes.PlaceholderLock && _glossaryMatcher is not null && !_glossaryMatcher.IsEmpty;
        var allowExactFastPath = settings.Translation.UseExactGlossaryFastPath &&
                                 _glossaryMode != GlossaryConstraintModes.Off &&
                                 _glossaryMatcher is not null && !_glossaryMatcher.IsEmpty;
        var pendingCells = new List<PreparedCell>();
        var skipped = new List<string>();
        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        var failedCount = 0;

        foreach (var cell in table.Cells)
        {
            var id = $"{cell.Row}:{cell.Column}";
            if (cell.IsUnsafe)
            {
                skipped.Add($"{id}：{cell.UnsafeReason}已跳过");
                continue;
            }
            if (cell.IsNonTranslatable)
            {
                skipped.Add($"{id}：纯数字/编号无需翻译");
                continue;
            }

            var (formatted, formatTokens) = MTextFormatProtector.Protect(cell.Source, isMText: true);
            string protectedText;
            IReadOnlyDictionary<string, string> allTokens;
            if (usePlaceholderLock)
            {
                var (termProtected, termTokens) = _glossaryMatcher!.ProtectTerms(formatted);
                protectedText = termProtected;
                allTokens = formatTokens.Concat(termTokens).ToDictionary(x => x.Key, x => x.Value);
            }
            else
            {
                protectedText = formatted;
                allTokens = formatTokens;
            }

            if (_sessionCache.TryGetValue(protectedText, out var cachedRaw))
            {
                Interlocked.Increment(ref _cacheHits);
                if (TryRestoreCell(cachedRaw, allTokens, out var restored))
                {
                    translated[id] = restored!;
                    continue;
                }
            }
            else if (settings.Translation.UseTranslationMemory && formatTokens.Count == 0 &&
                     TranslationMemoryService.Default.TryLookup(
                         protectedText,
                         settings.Provider.SourceLanguage,
                         settings.Provider.TargetLanguage,
                         settings.Translation.DrawingStandard,
                         out var tmVerifiedHit,
                         out var isTmVerified) && isTmVerified)
            {
                _sessionCache[protectedText] = tmVerifiedHit;
                Interlocked.Increment(ref _cacheHits);
                translated[id] = tmVerifiedHit;
                continue;
            }
            else if (allowExactFastPath && _glossaryMatcher!.TryExactMatch(protectedText, out var exactHit))
            {
                _sessionCache[protectedText] = exactHit;
                Interlocked.Increment(ref _cacheHits);
                translated[id] = exactHit;
                continue;
            }
            else if (settings.Translation.UseTranslationMemory && formatTokens.Count == 0 &&
                     TranslationMemoryService.Default.TryLookup(
                         protectedText,
                         settings.Provider.SourceLanguage,
                         settings.Provider.TargetLanguage,
                         settings.Translation.DrawingStandard,
                         out var tmAutoHit,
                         out _))
            {
                _sessionCache[protectedText] = tmAutoHit;
                Interlocked.Increment(ref _cacheHits);
                translated[id] = tmAutoHit;
                continue;
            }

            pendingCells.Add(new PreparedCell(id, cell, protectedText, allTokens));
        }

        if (pendingCells.Count == 0)
        {
            return new TableOutcome(table, translated, skipped, failedCount, null);
        }

        var batchSize = Math.Max(1, Math.Min(20, settings.Translation.BatchSize));
        for (var offset = 0; offset < pendingCells.Count; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchCells = pendingCells.Skip(offset).Take(batchSize).ToList();

            try
            {
                failedCount += await TranslateCellBatchAsync(table, batchCells, settings, translated, skipped, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception batchEx) when (batchCells.Count > 1 && !IsAuthError(batchEx))
            {
                foreach (var singleCell in batchCells)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        failedCount += await TranslateCellBatchAsync(table, new[] { singleCell }, settings, translated, skipped, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception singleEx)
                    {
                        failedCount++;
                        skipped.Add($"{singleCell.Id} 翻译失败：{singleEx.Message}");
                    }
                }
            }
            catch (Exception batchEx)
            {
                failedCount += batchCells.Count;
                skipped.Add($"批次失败：{batchEx.Message}");
                if (IsAuthError(batchEx))
                {
                    return new TableOutcome(table, translated, skipped, failedCount, batchEx.Message);
                }
            }
        }

        return new TableOutcome(table, translated, skipped, failedCount, null);
    }

    private async Task<int> TranslateCellBatchAsync(
        TableSnapshot table,
        IReadOnlyList<PreparedCell> batchCells,
        AppSettings settings,
        Dictionary<string, string> translated,
        List<string> skipped,
        CancellationToken cancellationToken)
    {
        var batchFailed = 0;
        var uniqueCells = new List<PreparedCell>();
        var groups = new Dictionary<string, List<PreparedCell>>(StringComparer.Ordinal);
        foreach (var cell in batchCells)
        {
            if (!groups.TryGetValue(cell.ProtectedText, out var list))
            {
                list = new List<PreparedCell>();
                groups[cell.ProtectedText] = list;
                uniqueCells.Add(cell);
            }
            list.Add(cell);
        }

        IReadOnlyDictionary<string, string>? hints = null;
        if (_glossaryMode == GlossaryConstraintModes.PromptHints && _glossaryMatcher is not null && !_glossaryMatcher.IsEmpty)
        {
            hints = _glossaryMatcher.FindRelevantTerms(uniqueCells.Select(x => x.ProtectedText), maxTerms: 35);
        }

        var requests = uniqueCells.Select((cell, idx) => new TranslationRequestItem(
            cell.Id,
            cell.ProtectedText,
            idx == 0 ? "Native AutoCAD engineering schedule/BOM table cells. Keep translations concise and suitable for compact table columns." : null,
            table.Layer,
            "TableCell",
            idx == 0 && hints is not null && hints.Count > 0 ? hints : null)).ToArray();

        var response = await _provider.TranslateAsync(requests, settings, cancellationToken).ConfigureAwait(false);
        var resultMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in response)
        {
            if (item.Success && !string.IsNullOrWhiteSpace(item.TranslatedText))
            {
                resultMap[item.Id] = item.TranslatedText!;
            }
        }

        foreach (var rep in uniqueCells)
        {
            if (!resultMap.TryGetValue(rep.Id, out var rawTranslated))
            {
                batchFailed += groups[rep.ProtectedText].Count;
                continue;
            }

            _sessionCache[rep.ProtectedText] = rawTranslated;
            var duplicates = groups[rep.ProtectedText];
            for (var i = 0; i < duplicates.Count; i++)
            {
                var targetCell = duplicates[i];
                if (i > 0) Interlocked.Increment(ref _cacheHits);

                if (TryRestoreCell(rawTranslated, targetCell.Tokens, out var restored))
                {
                    translated[targetCell.Id] = restored!;
                }
                else
                {
                    batchFailed++;
                    skipped.Add($"{targetCell.Id}：占位符或格式标记恢复失败");
                }
            }
        }

        return batchFailed;
    }

    private bool TryRestoreCell(string rawTranslated, IReadOnlyDictionary<string, string> savedTokens, out string? restored)
    {
        var format = savedTokens
            .Where(x => x.Key.StartsWith(MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value);
        var termsOnly = savedTokens
            .Where(x => !x.Key.StartsWith(MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
            .ToDictionary(x => x.Key, x => x.Value);

        if (termsOnly.Count > 0 && !_glossary.ValidateTokens(rawTranslated, termsOnly))
        {
            restored = null;
            return false;
        }

        var restoredTerms = _glossary.RestoreTerms(rawTranslated, termsOnly);
        return MTextFormatProtector.TryRestore(restoredTerms, format, out restored, out _);
    }

    private void OnIdle(object? sender, EventArgs args) => DrainCompleted();

    private void DrainCompleted()
    {
        if (_flushing) return;
        _flushing = true;
        try
        {
            if (_ended) { End(); return; }
            if (!TranslationSessionRegistry.IsDocumentAlive(_document))
            {
                Cancel("目标图纸已关闭，表格翻译已中止。");
                End();
                return;
            }
            if (_cancelled) { End(); return; }

            // 用户正在执行其他命令时不写库，等待下一次空闲
            if (!TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
            {
                return;
            }

            while (_completed.TryDequeue(out var outcome))
            {
                ApplyOnCadThread(outcome);
            }

            if (_workerCompleted && _completed.IsEmpty)
            {
                End();
            }
        }
        finally
        {
            _flushing = false;
        }
    }

    private void ApplyOnCadThread(TableOutcome outcome)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(_document)) return;
        var document = _document!;
        _processedTables++;

        if (outcome.Error is not null && outcome.Translations.Count == 0)
        {
            _failed += Math.Max(1, outcome.FailedCount);
            document.Editor.WriteMessage($"\nTABLE {outcome.Table.Handle} 翻译失败：{outcome.Error}");
            _progressWindow?.UpdateProgress(_processedTables, _totalTables, _applied, _cacheHits, _skipped, _failed, $"TABLE {outcome.Table.Handle} 失败：{outcome.Error}");
            return;
        }

        var applied = 0;
        var skipped = outcome.Messages.Count;
        _failed += outcome.FailedCount;
        var layout = _settings?.Layout ?? new LayoutSettings();
        var outputMode = TranslationOutputModes.Normalize(_settings?.Translation.OutputMode);
        var drawingStandard = DrawingStandards.Normalize(_settings?.Translation.DrawingStandard);
        var usUppercaseStyle = _settings?.Translation.UsUppercaseStyle ?? true;
        var srcLang = _settings?.Provider.SourceLanguage ?? "zh";
        var dstLang = _settings?.Provider.TargetLanguage ?? "en";
        var committedHistory = new List<TranslationHistoryEntry>();
        var now = DateTimeOffset.Now;

        try
        {
            using (document.LockDocument())
            using (var transaction = document.Database.TransactionManager.StartTransaction())
            {
                if (outcome.Table.ObjectId.IsErased ||
                    transaction.GetObject(outcome.Table.ObjectId, OpenMode.ForWrite, false) is not Table sourceTable)
                {
                    document.Editor.WriteMessage($"\nTABLE {outcome.Table.Handle} 已被删除或不可写，已跳过。");
                    return;
                }

                var isSeparateLayer = outputMode == TranslationOutputModes.BilingualSeparateLayer;
                var table = sourceTable;
                var targetTableHandle = outcome.Table.Handle;
                var targetTableLayer = outcome.Table.Layer;
                var originalTableLayer = sourceTable.Layer ?? outcome.Table.Layer;

                if (isSeparateLayer && sourceTable.OwnerId.IsValid &&
                    transaction.GetObject(sourceTable.OwnerId, OpenMode.ForWrite, false) is BlockTableRecord ownerBtr)
                {
                    var (srcLayer, dstLayer) = BilingualLayerNaming.BuildLayerPair(originalTableLayer, dstLang);
                    BilingualLayerService.EnsureDerivedLayer(transaction, document.Database, originalTableLayer, srcLayer, 0);
                    BilingualLayerService.EnsureDerivedLayer(transaction, document.Database, originalTableLayer, dstLayer, layout.BilingualTranslatedLayerColorIndex);

                    sourceTable.Layer = srcLayer;
                    sourceTable.RecordGraphicsModified(true);

                    var clonedTable = (Table)sourceTable.Clone();
                    clonedTable.Layer = dstLayer;
                    if (layout.OffsetTranslatedLayerVertically)
                    {
                        try
                        {
                            var tableHeight = Math.Max(10.0, sourceTable.Height);
                            clonedTable.TransformBy(Autodesk.AutoCAD.Geometry.Matrix3d.Displacement(
                                new Autodesk.AutoCAD.Geometry.Vector3d(0, -tableHeight * 1.08, 0)));
                        }
                        catch { }
                    }

                    ownerBtr.AppendEntity(clonedTable);
                    transaction.AddNewlyCreatedDBObject(clonedTable, true);
                    table = clonedTable;
                    targetTableHandle = clonedTable.Handle.ToString();
                    targetTableLayer = dstLayer;
                }

                var cellLookup = outcome.Table.Cells.ToDictionary(x => $"{x.Row}:{x.Column}", StringComparer.Ordinal);
                var originalRowHeights = new Dictionary<int, double>();
                var rowExpansionRatio = new Dictionary<int, double>();

                for (var r = 0; r < table.Rows.Count; r++)
                {
                    originalRowHeights[r] = table.Rows[r].Height;
                }

                foreach (var pair in outcome.Translations)
                {
                    if (!cellLookup.TryGetValue(pair.Key, out var original)) continue;
                    var row = original.Row;
                    var column = original.Column;
                    if (row >= table.Rows.Count || column >= table.Columns.Count)
                    {
                        skipped++;
                        continue;
                    }

                    var liveCell = table.Cells[row, column];
                    if (!string.Equals(liveCell.TextString ?? string.Empty, original.Source, StringComparison.Ordinal))
                    {
                        skipped++;
                        continue;
                    }

                    var normalizedCellValue = DrawingStandardFormatter.Format(
                        pair.Value,
                        dstLang,
                        drawingStandard,
                        usUppercaseStyle,
                        isMText: true);
                    var finalValue = CadTextFilter.FormatOutput(original.Source, normalizedCellValue, supportsMultiLine: true, outputMode);
                    var sourceVisual = CadTextFilter.EstimateTotalVisualUnits(original.Source, isMText: true);
                    var targetVisual = CadTextFilter.EstimateTotalVisualUnits(finalValue, isMText: true);
                    var visualRatio = sourceVisual / Math.Max(1.0, targetVisual);
                    var minScale = Math.Max(0.45, Math.Min(1.0, layout.TableMinimumTextScale));
                    var textScale = Math.Max(minScale, Math.Min(1.0, visualRatio));

                    liveCell.TextString = finalValue;
                    var lockHeight = TextStyleAdjustCalculator.HasCustomHeightAdjustment(layout);
                    var baseCellHeight = original.TextHeight > 0
                        ? TextStyleAdjustCalculator.ResolveFinalHeight(original.TextHeight, layout, null, out lockHeight)
                        : (TextHeightModes.Normalize(layout.TranslatedHeightMode) == TextHeightModes.Fixed &&
                           TextStyleAdjustCalculator.ClampFixedHeight(layout.TranslatedFixedHeight) > 0
                            ? TextStyleAdjustCalculator.ClampFixedHeight(layout.TranslatedFixedHeight)
                            : 0);
                    if (baseCellHeight > 0)
                    {
                        if (lockHeight)
                        {
                            // 用户选用了“缩放比例”或“文字高度”锁定模式，严格按设定字高写回，不再触发防重叠缩小
                            liveCell.TextHeight = baseCellHeight;
                        }
                        else if (textScale < 0.96)
                        {
                            liveCell.TextHeight = baseCellHeight * textScale;
                        }
                    }

                    if (layout.TableAllowExpansion && targetVisual > sourceVisual * 1.15)
                    {
                        var effectiveWidthFactor = lockHeight ? 1.0 : Math.Max(minScale, textScale);
                        var estimatedLinesFactor = (targetVisual * effectiveWidthFactor) / Math.Max(1.0, sourceVisual);
                        var maxRowRatio = Math.Max(1.0, layout.TableMaxRowExpansionRatio);
                        var desiredRatio = Math.Min(maxRowRatio, Math.Max(1.0, estimatedLinesFactor));
                        if (!rowExpansionRatio.TryGetValue(row, out var existing) || desiredRatio > existing)
                        {
                            rowExpansionRatio[row] = desiredRatio;
                        }
                    }

                    var actualCellText = liveCell.TextString ?? finalValue;
                    if (!isSeparateLayer)
                    {
                        committedHistory.Add(new TranslationHistoryEntry
                        {
                            Timestamp = now,
                            Command = "CADTRANSLATETABLE",
                            SourceLanguage = srcLang,
                            TargetLanguage = dstLang,
                            OutputMode = outputMode,
                            Kind = HistoryEntryKinds.TableCell,
                            EntityType = $"TABLE [R{row + 1},C{column + 1}]",
                            Layer = targetTableLayer,
                            TargetHandle = targetTableHandle,
                            TableRow = row,
                            TableColumn = column,
                            SourceContent = original.Source,
                            InitialTranslatedContent = actualCellText,
                            CurrentTranslatedContent = actualCellText,
                            SupportsMultiLine = true,
                            IsMText = true,
                            IsDimension = false,
                            OriginalHeight = original.TextHeight,
                            Status = HistoryEntryStatuses.Applied
                        });
                    }

                    applied++;
                }

                if (isSeparateLayer && applied > 0)
                {
                    committedHistory.Add(new TranslationHistoryEntry
                    {
                        Timestamp = now,
                        Command = "CADTRANSLATETABLE",
                        SourceLanguage = srcLang,
                        TargetLanguage = dstLang,
                        OutputMode = outputMode,
                        Kind = HistoryEntryKinds.BilingualClonedTable,
                        EntityType = $"TABLE 整表译文层({applied}格)",
                        Layer = targetTableLayer,
                        OriginalLayer = originalTableLayer,
                        TargetHandle = targetTableHandle,
                        SourceEntityHandle = outcome.Table.Handle,
                        SourceContent = $"原生表格 {outcome.Table.Handle}（共 {applied} 个单元格）",
                        InitialTranslatedContent = $"译文层表格 {targetTableHandle}（图层 {targetTableLayer}）",
                        CurrentTranslatedContent = $"译文层表格 {targetTableHandle}（图层 {targetTableLayer}）",
                        SupportsMultiLine = true,
                        IsMText = true,
                        Status = HistoryEntryStatuses.Applied
                    });
                }

                if (layout.TableAllowExpansion)
                {
                    foreach (var rowPair in rowExpansionRatio)
                    {
                        if (rowPair.Value > 1.02 && originalRowHeights.TryGetValue(rowPair.Key, out var origHeight) && origHeight > 0)
                        {
                            table.Rows[rowPair.Key].Height = origHeight * rowPair.Value;
                        }
                    }
                }

                table.GenerateLayout();
                table.RecordGraphicsModified(true);
                transaction.Commit();
            }

            _applied += applied;
            _skipped += skipped;
            if (applied > 0) _hasUnrenderedChanges = true;

            if (committedHistory.Count > 0)
            {
                try
                {
                    var identity = TranslationHistoryApplier.ResolveIdentity(document);
                    TranslationHistoryService.Default.AppendEntries(identity, committedHistory);
                }
                catch
                {
                    // 历史落盘异常不应影响已提交的表格翻译结果。
                }
            }

            if (applied > 0 && _settings?.Translation.UseTranslationMemory != false &&
                outputMode is TranslationOutputModes.Replace or TranslationOutputModes.BilingualSeparateLayer)
            {
                try
                {
                    var tmPairs = new List<(string, string)>();
                    foreach (var p in outcome.Translations)
                    {
                        if (cellLookupLocalTryGet(outcome.Table.Cells, p.Key, out var origCellText))
                        {
                            var formattedVal = DrawingStandardFormatter.Format(p.Value, dstLang, drawingStandard, usUppercaseStyle, isMText: true);
                            tmPairs.Add((origCellText, formattedVal));
                        }
                    }
                    if (tmPairs.Count > 0)
                    {
                        TranslationMemoryService.Default.RecordBatch(tmPairs, srcLang, dstLang, drawingStandard, _settings?.Translation.Discipline, isVerified: false);
                    }
                }
                catch { }
            }

            var msg = $"TABLE {outcome.Table.Handle}：已写入 {applied} 格，跳过 {skipped} 格";
            document.Editor.WriteMessage($"\n{msg}。");
            _progressWindow?.UpdateProgress(_processedTables, _totalTables, _applied, _cacheHits, _skipped, _failed, msg);
        }
        catch (Exception ex)
        {
            _failed += Math.Max(1, outcome.Translations.Count);
            document.Editor.WriteMessage($"\nTABLE {outcome.Table.Handle} 写回异常：{TranslationSessionRegistry.DescribeWriteError(ex)}");
            _logger.Write(new { requestId = _requestId, command = "CADTRANSLATETABLE", handle = outcome.Table.Handle, result = "apply-failed", error = ex.Message });
        }
    }

    private void End()
    {
        if (_ended) return;
        _ended = true;

        try { _flushTimer?.Stop(); _flushTimer = null; } catch { }
        try { Application.Idle -= OnIdle; } catch { }
        TranslationSessionRegistry.Unregister(_requestId);

        if (_hasUnrenderedChanges && TranslationSessionRegistry.IsDocumentReadyForWrite(_document))
        {
            try
            {
                if (ReferenceEquals(Application.DocumentManager.MdiActiveDocument, _document))
                {
                    _document!.Editor.Regen();
                }
            }
            catch { }
        }

        var summary = _cancelled
            ? $"{_cancelReason ?? "表格翻译已中止。"} 已写入 {_applied} 格，复用/快译 {_cacheHits}，跳过 {_skipped}，失败 {_failed}。"
            : $"TABLE 翻译完成：已写入 {_applied} 格，复用/快译 {_cacheHits}，跳过 {_skipped}，失败 {_failed}。可用 UNDO 撤销。";

        _progressWindow?.MarkCompleted(!_cancelled && _failed == 0, summary);
        _logger.Write(new
        {
            requestId = _requestId,
            command = "CADTRANSLATETABLE",
            result = _cancelled ? "cancelled" : "completed",
            applied = _applied,
            cacheHits = _cacheHits,
            skipped = _skipped,
            failed = _failed
        });

        if (TranslationSessionRegistry.IsDocumentAlive(_document))
        {
            try { _document!.Editor.WriteMessage($"\n{summary}\n"); } catch { }
        }

        try { _cts.Dispose(); } catch { }
    }

    private static bool cellLookupLocalTryGet(IReadOnlyList<TableCellSnapshot> cells, string key, out string source)
    {
        foreach (var cell in cells)
        {
            if ($"{cell.Row}:{cell.Column}" == key)
            {
                source = cell.Source;
                return !string.IsNullOrWhiteSpace(source);
            }
        }

        source = string.Empty;
        return false;
    }

    private static bool IsAuthError(Exception ex)
    {
        if (ex is HttpRequestException http)
        {
            var code = RuntimeCompatibility.GetStatusCode(http);
            return code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;
        }
        return false;
    }

    private sealed record PreparedCell(
        string Id,
        TableCellSnapshot Cell,
        string ProtectedText,
        IReadOnlyDictionary<string, string> Tokens);

    private sealed record TableSnapshot(
        ObjectId ObjectId,
        string Handle,
        string Layer,
        string SourceHash,
        IReadOnlyList<TableCellSnapshot> Cells);

    private sealed record TableCellSnapshot(
        int Row,
        int Column,
        string Source,
        double TextHeight,
        bool IsUnsafe,
        bool IsNonTranslatable,
        string? UnsafeReason);

    private sealed record TableOutcome(
        TableSnapshot Table,
        IReadOnlyDictionary<string, string> Translations,
        IReadOnlyList<string> Messages,
        int FailedCount,
        string? Error)
    {
        public static TableOutcome Failure(TableSnapshot table, string error) =>
            new(table, new Dictionary<string, string>(), Array.Empty<string>(), 1, error);
    }
}
