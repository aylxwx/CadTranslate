using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 不可变翻译管线上下文（彻底消除各协调器隐式读取未初始化 _settings 的风险）。
/// </summary>
public sealed record TextPipelineContext(
    string SourceLanguage,
    string TargetLanguage,
    string DrawingStandard,
    string Discipline,
    bool UsUppercaseStyle,
    bool SkipNonTranslatableCodes,
    bool UseTranslationMemory,
    bool UseExactGlossaryFastPath,
    string GlossaryMode,
    bool IsLocalOffline,
    GlossaryService.GlossaryMatcher? GlossaryMatcher,
    TranslationMemoryService? MemoryService = null)
{
    public bool UsePlaceholderLock =>
        !IsLocalOffline &&
        GlossaryMode == GlossaryConstraintModes.PlaceholderLock &&
        GlossaryMatcher is not null &&
        !GlossaryMatcher.IsEmpty;

    public bool AllowExactGlossaryFastPath =>
        UseExactGlossaryFastPath &&
        GlossaryMode != GlossaryConstraintModes.Off &&
        GlossaryMatcher is not null &&
        !GlossaryMatcher.IsEmpty;

    public static TextPipelineContext Create(
        AppSettings settings,
        GlossaryService.GlossaryMatcher? glossaryMatcher,
        TranslationMemoryService? memoryService = null)
    {
        var glossaryMode = GlossaryConstraintModes.Normalize(settings.Translation.GlossaryMode, settings.Translation.UseGlossaryConstraints);
        return new TextPipelineContext(
            SourceLanguage: (settings.Provider.SourceLanguage ?? "zh").Trim().ToLowerInvariant(),
            TargetLanguage: (settings.Provider.TargetLanguage ?? "en").Trim().ToLowerInvariant(),
            DrawingStandard: DrawingStandards.Normalize(settings.Translation.DrawingStandard),
            Discipline: EngineeringDisciplines.Normalize(settings.Translation.Discipline),
            UsUppercaseStyle: settings.Translation.UsUppercaseStyle,
            SkipNonTranslatableCodes: settings.Translation.SkipNonTranslatableCodes,
            UseTranslationMemory: settings.Translation.UseTranslationMemory,
            UseExactGlossaryFastPath: settings.Translation.UseExactGlossaryFastPath,
            GlossaryMode: glossaryMode,
            IsLocalOffline: ProviderTypes.IsLocalOffline(settings.Provider.Type),
            GlossaryMatcher: glossaryMatcher,
            MemoryService: memoryService ?? TranslationMemoryService.Default);
    }
}

public sealed record PreparedTextPayload(
    string RawSource,
    string RebarNormalizedSource,
    string FormatProtectedText,
    string FinalProtectedText,
    IReadOnlyDictionary<string, string> FormatTokens,
    IReadOnlyDictionary<string, string> TermTokens,
    string CacheKey,
    bool IsMText,
    bool IsDimension,
    bool IsPureRebarResolved,
    string? PureRebarResult);

/// <summary>
/// 全插件统一文本翻译管线内核（零 AutoCAD 依赖，被单实体/合并段/原生表格/多图批处理/Excel 往返五条通道共同复用）：
/// 1. 显式传入不可变 TextPipelineContext，根治 _settings==null 回退与多通道口径漂移；
/// 2. 严格执行统一优先级：纯配筋 0ms → 人工审定记忆库（Verified TM）→ 精确专业词库 0ms → 普通记忆库 → PlaceholderLock 保护 → 远端/离线翻译；
/// 3. 缓存键同时绑定 ProtectedText + TokenSignature + 实体类型，彻底杜绝不同格式码串台；
/// 4. 严格分离并按序校验还原 TermTokens（[[T0]]/[[G0]]）与 FormatTokens（[[CAD_FMT_0000]]），绝不把原始占位符写进 DWG。
/// </summary>
public static class TextTranslationPipeline
{
    private static readonly Regex AnyPlaceholderRegex = new(
        @"\[\[CAD_FMT_\d{4}\]\]|\[\[[TG]\d+\]\]",
        RegexOptions.Compiled);

    public static PreparedTextPayload Prepare(
        string rawSource,
        bool isMText,
        bool isDimension,
        TextPipelineContext ctx)
    {
        var source = rawSource ?? string.Empty;
        var rebarNormalized = RebarNotationConverter.Convert(
            source,
            ctx.SourceLanguage,
            ctx.TargetLanguage,
            ctx.DrawingStandard,
            ctx.UsUppercaseStyle,
            isMText,
            out var rebarConverted,
            ctx.Discipline);

        var isPureRebar = rebarConverted &&
                          !CadTextFilter.NeedsTextTranslationOnly(rebarNormalized, isMText, ctx.SourceLanguage, skipCodes: true);

        var (formatProtected, formatTokens) = MTextFormatProtector.Protect(rebarNormalized, isMText, isDimension);

        string finalProtected = formatProtected;
        IReadOnlyDictionary<string, string> termTokens = EmptyTokens;
        if (!isPureRebar && ctx.UsePlaceholderLock && ctx.GlossaryMatcher is not null)
        {
            var (termProtected, lockedTerms) = ctx.GlossaryMatcher.ProtectTerms(formatProtected);
            finalProtected = termProtected;
            termTokens = lockedTerms;
        }

        var cacheKey = BuildCacheKey(finalProtected, formatTokens, termTokens, isMText, isDimension);

        return new PreparedTextPayload(
            RawSource: source,
            RebarNormalizedSource: rebarNormalized,
            FormatProtectedText: formatProtected,
            FinalProtectedText: finalProtected,
            FormatTokens: formatTokens,
            TermTokens: termTokens,
            CacheKey: cacheKey,
            IsMText: isMText,
            IsDimension: isDimension,
            IsPureRebarResolved: isPureRebar,
            PureRebarResult: isPureRebar ? rebarNormalized : null);
    }

    /// <summary>
    /// 统一 0ms 本地确定性快路径（在 PlaceholderLock 生效前对 formatProtected 查 TM 与精确词库，杜绝 PlaceholderLock 屏蔽 0ms 秒译）：
    /// 顺序：1. 纯配筋直译 → 2. 人工审定记忆库（Verified TM）→ 3. 精确专业词库 → 4. 普通记忆库。
    /// 返回的 resolvedRestoredText 为已还原格式码（可直接进入 DrawingStandardFormatter）的最终文本。
    /// </summary>
    public static bool TryResolveLocalFastPath(
        PreparedTextPayload prepared,
        TextPipelineContext ctx,
        out string resolvedRestoredText,
        out string hitSource)
    {
        resolvedRestoredText = string.Empty;
        hitSource = string.Empty;

        // 1. 纯配筋 0ms 标准直译
        if (prepared.IsPureRebarResolved && !string.IsNullOrEmpty(prepared.PureRebarResult))
        {
            resolvedRestoredText = prepared.PureRebarResult!;
            hitSource = "rebar";
            return true;
        }

        var tm = ctx.MemoryService;
        var hasFormatTokens = prepared.FormatTokens.Count > 0;

        // 2. 人工审定记忆库（最高权威，仅对无格式占位符的纯文本匹配）
        if (ctx.UseTranslationMemory && tm is not null && !hasFormatTokens &&
            tm.TryLookup(prepared.FormatProtectedText, ctx.SourceLanguage, ctx.TargetLanguage, ctx.DrawingStandard, out var tmVerified, out var isVerified) &&
            isVerified)
        {
            resolvedRestoredText = tmVerified;
            hitSource = "tm-verified";
            return true;
        }

        // 3. 精确专业词库 0ms 直译（使用 formatProtected，不会被 PlaceholderLock 的 [[T0]] 干扰）
        if (ctx.AllowExactGlossaryFastPath && !hasFormatTokens &&
            ctx.GlossaryMatcher!.TryExactMatch(prepared.FormatProtectedText, out var glossaryHit))
        {
            resolvedRestoredText = glossaryHit;
            hitSource = "glossary";
            return true;
        }

        // 4. 普通跨图纸翻译记忆库
        if (ctx.UseTranslationMemory && tm is not null && !hasFormatTokens &&
            tm.TryLookup(prepared.FormatProtectedText, ctx.SourceLanguage, ctx.TargetLanguage, ctx.DrawingStandard, out var tmAuto, out _))
        {
            resolvedRestoredText = tmAuto;
            hitSource = "tm-auto";
            return true;
        }

        return false;
    }

    /// <summary>
    /// 统一校验并还原术语占位符（[[T0]]/[[G0]]）与格式占位符（[[CAD_FMT_0000]]）。
    /// 保证任何缺失、损坏或残留占位符都不会静默写入 DWG。
    /// </summary>
    public static bool TryRestoreAllTokens(
        string rawTranslated,
        IReadOnlyDictionary<string, string> formatTokens,
        IReadOnlyDictionary<string, string> termTokens,
        GlossaryService? glossaryService,
        out string restored,
        out string? error)
    {
        restored = rawTranslated ?? string.Empty;
        error = null;

        if (termTokens.Count > 0)
        {
            var svc = glossaryService ?? new GlossaryService();
            if (!svc.ValidateTokens(restored, termTokens))
            {
                error = "术语占位符缺失或被破坏。";
                return false;
            }
            restored = svc.RestoreTerms(restored, termTokens);
        }

        if (!MTextFormatProtector.TryRestore(restored, formatTokens, out var formatRestored, out error))
        {
            return false;
        }

        if (AnyPlaceholderRegex.IsMatch(formatRestored))
        {
            error = "译文中仍残留未还原的内部占位符标记。";
            return false;
        }

        restored = formatRestored;
        return true;
    }

    /// <summary>
    /// 兼容已合并 format+term 字典的旧调用点：自动拆分为 formatTokens 与 termTokens 后严格校验还原。
    /// </summary>
    public static bool TryRestoreCombinedTokens(
        string rawTranslated,
        IReadOnlyDictionary<string, string> combinedTokens,
        GlossaryService? glossaryService,
        out string restored,
        out string? error)
    {
        if (combinedTokens.Count == 0)
        {
            return TryRestoreAllTokens(rawTranslated, EmptyTokens, EmptyTokens, glossaryService, out restored, out error);
        }

        var fmt = new Dictionary<string, string>(StringComparer.Ordinal);
        var terms = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in combinedTokens)
        {
            if (pair.Key.StartsWith(MTextFormatProtector.TokenPrefix, StringComparison.Ordinal))
            {
                fmt[pair.Key] = pair.Value;
            }
            else
            {
                terms[pair.Key] = pair.Value;
            }
        }

        return TryRestoreAllTokens(rawTranslated, fmt, terms, glossaryService, out restored, out error);
    }

    public static string StripAllPlaceholders(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : AnyPlaceholderRegex.Replace(text, string.Empty);

    public static string BuildCacheKey(
        string protectedText,
        IReadOnlyDictionary<string, string> formatTokens,
        IReadOnlyDictionary<string, string> termTokens,
        bool isMText,
        bool isDimension)
    {
        if (formatTokens.Count == 0 && termTokens.Count == 0)
        {
            return $"{(isMText ? 'M' : 'D')}{(isDimension ? '1' : '0')}|{protectedText}";
        }

        var sb = new StringBuilder(protectedText.Length + (formatTokens.Count + termTokens.Count) * 16);
        sb.Append(isMText ? 'M' : 'D').Append(isDimension ? '1' : '0').Append('|').Append(protectedText);
        foreach (var pair in formatTokens.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append('\u001F').Append(pair.Key).Append('=').Append(pair.Value);
        }
        foreach (var pair in termTokens.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append('\u001E').Append(pair.Key).Append('=').Append(pair.Value);
        }
        return sb.ToString();
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyTokens =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
