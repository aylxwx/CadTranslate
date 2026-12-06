using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 非AI翻译引擎 [灰度]（实现 ITranslationProvider，零外部依赖、零 API 密钥、0ms 词库驱动）：
/// - 仅支持中↔英互译（zh ↔ en），除复用专业工程词库（6,188+ 条）外，额外集成完全物理隔离的独立英文词库（NonAiEnglishDictionary），绝不污染专业词库与 AI 提示词；
/// - 优先级：1. 持久记忆库 TM → 2. 多标准专业词库 → 3. 独立英文词库精确命中（含复数/词尾还原） → 4. 工程短语模板 → 5. 短语级最长词组合（专业词库优先，独立英文词库兜底）；
/// - 明确能力边界：不支持复杂长句/自由散文设计说明翻译，遇到长句或未覆盖实词时安全保留原文并提示切换 AI 接口。
/// </summary>
public sealed class LocalOfflineTranslationProvider : ITranslationProvider
{
    // 保护格式占位符、术语占位符以及 CAD 特殊控制码（如 %%c/%%d/%%p/%%13x），防止英→中词形查表误把 %%c 的 'c' 替换成词典汉字
    private static readonly Regex FormatTokenSplitRegex = new(
        @"(\[\[CAD_FMT_\d{4}\]\]|\[\[[TG]\d+\]\]|%%(?:[cCdDpPoOuUkK]|[0-9]{3}))",
        RegexOptions.Compiled);
    // 保留单字母工程缩写中的斜杠（如 B/W、c/c、C/C、A/C、N/A），避免拆碎欧/美标施工图缩写
    private static readonly Regex DelimiterSplitRegex = new(
        @"(\s*(?:(?<!(?<![A-Za-z])[A-Za-z])/(?![A-Za-z](?![A-Za-z]))|[、,;；:：()（）\[\]【】\+\r\n])+\s*)",
        RegexOptions.Compiled);
    private static readonly Regex EnglishWordTokenRegex = new(@"[A-Za-z]+(?:[-'][A-Za-z]+)*", RegexOptions.Compiled);
    private static readonly Regex EnglishWordCountRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);

    private const int MaxCompositeCjkLength = 22;
    private const int MaxCompositeEnglishWords = 10;

    private readonly GlossaryService _glossaryService;
    private readonly TranslationMemoryService _memoryService;
    private readonly NonAiEnglishDictionary _englishDictionary;

    public LocalOfflineTranslationProvider(
        GlossaryService? glossaryService = null,
        TranslationMemoryService? memoryService = null,
        NonAiEnglishDictionary? englishDictionary = null)
    {
        _glossaryService = glossaryService ?? new GlossaryService();
        _memoryService = memoryService ?? TranslationMemoryService.Default;
        _englishDictionary = englishDictionary ?? NonAiEnglishDictionary.Instance;
    }

    public static bool IsSupportedLanguagePair(string? sourceLang, string? targetLang)
    {
        var s = (sourceLang ?? string.Empty).Trim().ToLowerInvariant();
        var t = (targetLang ?? string.Empty).Trim().ToLowerInvariant();
        return (s == "zh" && t == "en") || (s == "en" && t == "zh");
    }

    public Task<IReadOnlyList<TranslationResultItem>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var srcLang = (settings.Provider.SourceLanguage ?? "zh").Trim().ToLowerInvariant();
        var dstLang = (settings.Provider.TargetLanguage ?? "en").Trim().ToLowerInvariant();
        var drawingStandard = DrawingStandards.Normalize(settings.Translation.DrawingStandard);
        var policy = OfflineUnmatchedPolicies.Normalize(settings.Translation.OfflineUnmatchedPolicy);

        if (!IsSupportedLanguagePair(srcLang, dstLang))
        {
            var unsupportedResults = items
                .Select(item => new TranslationResultItem(
                    item.Id,
                    null,
                    Success: false,
                    ErrorCode: "NON_AI_ENGLISH_ONLY",
                    ErrorMessage: "非AI翻译 [灰度] 目前支持中英互译（独立英文词库），其他语种请切换 AI 接口。"))
                .ToArray();
            return Task.FromResult<IReadOnlyList<TranslationResultItem>>(unsupportedResults);
        }

        var proMatcher = _glossaryService.LoadMatcherCached(
            settings.ResolveGlossaryPath(),
            srcLang,
            dstLang,
            enabled: true,
            settings.Translation.Discipline,
            drawingStandard);
        var enMatcher = _englishDictionary.GetMatcher(srcLang, dstLang);

        var results = new List<TranslationResultItem>(items.Count);
        var usUpper = settings.Translation.UsUppercaseStyle;

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rawText = item.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawText))
            {
                results.Add(new TranslationResultItem(item.Id, rawText, Success: true));
                continue;
            }

            // 优先按图纸标准确定性转换钢筋配筋表达（兼容 TSSD %%130-135、PKPM C12@200 与欧美 Ø12-200 c/c / O.C.）
            var workingText = RebarNotationConverter.Convert(
                rawText,
                srcLang,
                dstLang,
                drawingStandard,
                usUpper,
                isMText: true,
                out var rebarConverted,
                settings.Translation.Discipline);

            if (rebarConverted &&
                !CadTextFilter.NeedsTextTranslationOnly(
                    FormatTokenSplitRegex.Replace(workingText, string.Empty),
                    isMText: false,
                    srcLang,
                    skipCodes: true))
            {
                results.Add(new TranslationResultItem(item.Id, workingText, Success: true));
                continue;
            }

            if (TryTranslateWithFormatTokens(workingText, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, settings.Translation.UseTranslationMemory, out var translated, out var isFullMatch, out var skipReason))
            {
                if (isFullMatch)
                {
                    results.Add(new TranslationResultItem(item.Id, translated, Success: true));
                }
                else if (policy == OfflineUnmatchedPolicies.PreviewDraft && !string.IsNullOrWhiteSpace(translated))
                {
                    results.Add(new TranslationResultItem(item.Id, translated, Success: true, ErrorCode: "NON_AI_PARTIAL", ErrorMessage: "非AI短语部分命中，请校对"));
                }
                else
                {
                    results.Add(new TranslationResultItem(item.Id, null, Success: false, ErrorCode: "NON_AI_UNMATCHED", ErrorMessage: skipReason ?? "非AI翻译仅支持词库与工程短语，长句/未覆盖词已保留原文"));
                }
            }
            else
            {
                results.Add(new TranslationResultItem(item.Id, null, Success: false, ErrorCode: "NON_AI_UNMATCHED", ErrorMessage: skipReason ?? "非AI翻译不支持长句或未收录词句，已安全保留原文"));
            }
        }

        return Task.FromResult<IReadOnlyList<TranslationResultItem>>(results);
    }

    private bool TryTranslateWithFormatTokens(
        string text,
        string srcLang,
        string dstLang,
        string drawingStandard,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        bool useTm,
        out string output,
        out bool isFullMatch,
        out string? reason)
    {
        output = string.Empty;
        isFullMatch = false;
        reason = null;

        if (!FormatTokenSplitRegex.IsMatch(text))
        {
            return TryTranslatePlainUnit(text, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm, out output, out isFullMatch, out reason);
        }

        var parts = FormatTokenSplitRegex.Split(text);
        var sb = new StringBuilder(text.Length * 2);
        var anyTranslatableSpan = false;
        var anyTranslated = false;
        var allComplete = true;

        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part)) continue;

            if (FormatTokenSplitRegex.IsMatch(part))
            {
                sb.Append(part);
                continue;
            }

            if (!CadTextFilter.NeedsTranslation(part, isMText: false, srcLang, skipCodes: true))
            {
                sb.Append(part);
                continue;
            }

            anyTranslatableSpan = true;
            if (TryTranslatePlainUnit(part, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm, out var subOut, out var subFull, out var subReason))
            {
                sb.Append(subOut);
                anyTranslated = true;
                if (!subFull)
                {
                    allComplete = false;
                    reason ??= subReason;
                }
            }
            else
            {
                sb.Append(part);
                allComplete = false;
                reason ??= subReason;
            }
        }

        if (!anyTranslatableSpan)
        {
            output = text;
            isFullMatch = true;
            return true;
        }

        output = sb.ToString();
        isFullMatch = allComplete && anyTranslated;
        return anyTranslated;
    }

    private bool TryTranslatePlainUnit(
        string text,
        string srcLang,
        string dstLang,
        string drawingStandard,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        bool useTm,
        out string output,
        out bool isFullMatch,
        out string? reason)
    {
        output = string.Empty;
        isFullMatch = false;
        reason = null;

        var leadingLen = text.Length - text.TrimStart().Length;
        var trailingLen = text.Length - text.TrimEnd().Length;
        var leading = leadingLen > 0 ? text.Substring(0, leadingLen) : string.Empty;
        var trailing = trailingLen > 0 ? text.Substring(text.Length - trailingLen) : string.Empty;
        var core = text.Trim();

        if (core.Length == 0 || !CadTextFilter.NeedsTranslation(core, isMText: false, srcLang, skipCodes: true))
        {
            output = text;
            isFullMatch = true;
            return true;
        }

        // Level 1：持久翻译记忆库（人工审校词句 0ms 最高优先）
        if (useTm && _memoryService.TryLookup(core, srcLang, dstLang, drawingStandard, out var tmHit, out _))
        {
            output = leading + tmHit + trailing;
            isFullMatch = true;
            return true;
        }

        // Level 2：专业工程词库（6,196+ 条，含国标/美标/欧标分流与高频施工图标准条文）精确命中
        if (proMatcher.TryExactMatch(core, out var exactProHit))
        {
            output = leading + exactProHit + trailing;
            isFullMatch = true;
            return true;
        }

        // Level 2a：带尾冒号/句号的常见短标签（如 "NOTES:"、"说明："）优先匹配专业词库并保留标点
        var stemNoTailPunct = core.TrimEnd(':', '：', '.', '。');
        if (stemNoTailPunct.Length > 0 && stemNoTailPunct.Length < core.Length &&
            proMatcher.TryExactMatch(stemNoTailPunct, out var exactProStemHit))
        {
            var tailPunct = NormalizeDelimiter(core.Substring(stemNoTailPunct.Length), dstLang);
            output = leading + exactProStemHit + tailPunct + trailing;
            isFullMatch = true;
            return true;
        }

        // Level 2b：独立非AI综合英文词库精确命中（绝不污染专业词库，支持中英双向与英文复数/词尾自动还原）
        if (_englishDictionary.TryExactLookup(core, srcLang, dstLang, out var exactEnDictHit))
        {
            output = leading + exactEnDictHit + trailing;
            isFullMatch = true;
            return true;
        }

        // 明确能力边界：非AI翻译不支持自由长句翻译（未在记忆库或条文库精确命中的长句直接安全跳过）
        if (IsLongFreeformSentence(core, srcLang))
        {
            reason = "非AI翻译不支持长句翻译（仅支持词库、记忆库与工程短语），已保留原文；长句请切换 AI 接口";
            return false;
        }

        // Level 3：建筑工程短语参数化模板（楼层图名、距地高度、防火门等级、详图索引、标高、比例、材料牌号等）
        if (EngineeringPatternTranslator.TryTranslate(
                core,
                srcLang,
                dstLang,
                drawingStandard,
                sub => ResolveSubPhraseForPattern(sub, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm),
                out var patternOut))
        {
            output = leading + patternOut + trailing;
            isFullMatch = true;
            return true;
        }

        // Level 4：按分隔符拆分子短语 + 专业词库优先 / 独立英文词库兜底的最长词组合
        if (TryTranslateSegmentedOrComposite(core, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm, out var compOut, out var compFull))
        {
            output = leading + compOut + trailing;
            isFullMatch = compFull;
            if (!compFull)
            {
                reason = "非AI翻译未能完整覆盖该短语中的全部词汇，已按安全策略保留原文";
            }
            return true;
        }

        reason = "专业词库与独立英文词库均未收录该词条，已保留原文（可在词库管理中补充后复用）";
        return false;
    }

    private string? ResolveSubPhraseForPattern(
        string sub,
        string srcLang,
        string dstLang,
        string drawingStandard,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        bool useTm)
    {
        var clean = sub.Trim();
        if (clean.Length == 0) return null;
        if (useTm && _memoryService.TryLookup(clean, srcLang, dstLang, drawingStandard, out var tmHit, out _))
        {
            return tmHit;
        }
        if (proMatcher.TryExactMatch(clean, out var exactPro))
        {
            return exactPro;
        }
        if (_englishDictionary.TryExactLookup(clean, srcLang, dstLang, out var exactEn))
        {
            return exactEn;
        }
        if (TryCompositeTwoTier(clean, srcLang, dstLang, proMatcher, enMatcher, out var comp, out var isFull) && isFull)
        {
            return comp;
        }
        return null;
    }

    private bool TryTranslateSegmentedOrComposite(
        string core,
        string srcLang,
        string dstLang,
        string drawingStandard,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        bool useTm,
        out string translated,
        out bool isFullMatch)
    {
        translated = string.Empty;
        isFullMatch = false;

        if (DelimiterSplitRegex.IsMatch(core))
        {
            var tokens = DelimiterSplitRegex.Split(core);
            var sb = new StringBuilder(core.Length * 2);
            var anyHit = false;
            var allComplete = true;

            foreach (var tok in tokens)
            {
                if (string.IsNullOrEmpty(tok)) continue;

                if (DelimiterSplitRegex.IsMatch(tok))
                {
                    sb.Append(NormalizeDelimiter(tok, dstLang));
                    continue;
                }

                if (!CadTextFilter.NeedsTranslation(tok, isMText: false, srcLang, skipCodes: true))
                {
                    sb.Append(tok);
                    continue;
                }

                if (TryTranslateSingleShortSegment(tok, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm, out var segOut, out var segFull))
                {
                    sb.Append(segOut);
                    anyHit = true;
                    if (!segFull) allComplete = false;
                }
                else
                {
                    sb.Append(tok);
                    allComplete = false;
                }
            }

            if (anyHit)
            {
                translated = CleanupSpacing(sb.ToString(), dstLang);
                isFullMatch = allComplete && !DrawingQaAnalyzer.HasResidualSourceLanguage(translated, false, srcLang, dstLang, TranslationOutputModes.Replace);
                return true;
            }
            return false;
        }

        return TryCompositeTwoTier(core, srcLang, dstLang, proMatcher, enMatcher, out translated, out isFullMatch);
    }

    private bool TryTranslateSingleShortSegment(
        string seg,
        string srcLang,
        string dstLang,
        string drawingStandard,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        bool useTm,
        out string output,
        out bool isFullMatch)
    {
        output = string.Empty;
        isFullMatch = false;
        var trimmed = seg.Trim();

        if (useTm && _memoryService.TryLookup(trimmed, srcLang, dstLang, drawingStandard, out var tmHit, out _))
        {
            output = tmHit;
            isFullMatch = true;
            return true;
        }

        if (proMatcher.TryExactMatch(trimmed, out var exactPro))
        {
            output = exactPro;
            isFullMatch = true;
            return true;
        }

        if (_englishDictionary.TryExactLookup(trimmed, srcLang, dstLang, out var exactEn))
        {
            output = exactEn;
            isFullMatch = true;
            return true;
        }

        if (EngineeringPatternTranslator.TryTranslate(
                trimmed,
                srcLang,
                dstLang,
                drawingStandard,
                sub => ResolveSubPhraseForPattern(sub, srcLang, dstLang, drawingStandard, proMatcher, enMatcher, useTm),
                out var pat))
        {
            output = pat;
            isFullMatch = true;
            return true;
        }

        return TryCompositeTwoTier(trimmed, srcLang, dstLang, proMatcher, enMatcher, out output, out isFullMatch);
    }

    /// <summary>
    /// 两级隔离组合翻译：优先使用专业词库匹配（保证工程术语 100% 权威），未命中的剩余片段再由独立英文词库兜底。
    /// </summary>
    private bool TryCompositeTwoTier(
        string phrase,
        string srcLang,
        string dstLang,
        GlossaryService.GlossaryMatcher proMatcher,
        GlossaryService.GlossaryMatcher enMatcher,
        out string output,
        out bool isFullMatch)
    {
        output = string.Empty;
        isFullMatch = false;

        var proMatches = proMatcher.FindOfflineMatches(phrase, allowSingleCharCjk: false);
        var sb = new StringBuilder(phrase.Length * 2);
        var cursor = 0;
        var anyTranslated = false;
        var isTargetEnglish = dstLang == "en";

        foreach (var (start, length, term) in proMatches)
        {
            if (start > cursor)
            {
                var gap = phrase.Substring(cursor, start - cursor);
                var gapTranslated = TranslateGapWithIsolatedEnglishDict(gap, srcLang, dstLang, enMatcher, out var gapHit);
                if (gapHit) anyTranslated = true;
                AppendWithSpacing(sb, gapTranslated, isTargetEnglish);
            }

            AppendWithSpacing(sb, term.Target, isTargetEnglish);
            anyTranslated = true;
            cursor = start + length;
        }

        if (cursor < phrase.Length)
        {
            var tail = phrase.Substring(cursor);
            var tailTranslated = TranslateGapWithIsolatedEnglishDict(tail, srcLang, dstLang, enMatcher, out var tailHit);
            if (tailHit) anyTranslated = true;
            AppendWithSpacing(sb, tailTranslated, isTargetEnglish);
        }

        if (!anyTranslated)
        {
            return false;
        }

        output = CleanupSpacing(sb.ToString(), dstLang);
        isFullMatch = !DrawingQaAnalyzer.HasResidualSourceLanguage(output, false, srcLang, dstLang, TranslationOutputModes.Replace);
        return !string.Equals(output.Trim(), phrase.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private string TranslateGapWithIsolatedEnglishDict(
        string gap,
        string srcLang,
        string dstLang,
        GlossaryService.GlossaryMatcher enMatcher,
        out bool anyHit)
    {
        anyHit = false;
        if (string.IsNullOrWhiteSpace(gap) || !CadTextFilter.NeedsTranslation(gap, isMText: false, srcLang, skipCodes: true))
        {
            return gap;
        }

        // 1. 英文 -> 中文：先匹配独立词库中的多词英文短语（如 Conference Room / Parking Garage / Main Entrance），再对剩余单词查词形还原
        if (srcLang == "en" && dstLang == "zh")
        {
            var phraseMatches = enMatcher.FindOfflineMatches(gap, allowSingleCharCjk: false);
            var sb = new StringBuilder(gap.Length * 2);
            var pos = 0;
            var hitAny = false;

            foreach (var (s, len, term) in phraseMatches)
            {
                if (s > pos)
                {
                    var subGap = gap.Substring(pos, s - pos);
                    var subOut = ReplaceEnglishWordsWithMorphology(subGap, out var subHit);
                    if (subHit) hitAny = true;
                    sb.Append(subOut);
                }
                sb.Append(term.Target);
                hitAny = true;
                pos = s + len;
            }

            if (pos < gap.Length)
            {
                var tailGap = gap.Substring(pos);
                var tailOut = ReplaceEnglishWordsWithMorphology(tailGap, out var tailHit);
                if (tailHit) hitAny = true;
                sb.Append(tailOut);
            }

            anyHit = hitAny;
            if (!hitAny) return gap;
            return Regex.Replace(sb.ToString(), @"(?<=[\u4E00-\u9FFF])\s+(?=[\u4E00-\u9FFF])", string.Empty);
        }

        // 2. 中文 -> 英文：在未命中专业词库的剩余短片段中，使用独立英文词库执行最长词优先补齐（含方位单字等）
        if (srcLang == "zh" && dstLang == "en")
        {
            var matches = enMatcher.FindOfflineMatches(gap, allowSingleCharCjk: true);
            if (matches.Count == 0)
            {
                return gap;
            }

            var sb = new StringBuilder(gap.Length * 2);
            var pos = 0;
            foreach (var (s, len, term) in matches)
            {
                if (s > pos)
                {
                    AppendWithSpacing(sb, gap.Substring(pos, s - pos), isTargetEnglish: true);
                }
                AppendWithSpacing(sb, term.Target, isTargetEnglish: true);
                pos = s + len;
            }
            if (pos < gap.Length)
            {
                AppendWithSpacing(sb, gap.Substring(pos), isTargetEnglish: true);
            }

            anyHit = true;
            return sb.ToString();
        }

        return gap;
    }

    /// <summary>
    /// 判定文本是否属于“自由长句/设计说明段落”（非AI翻译明确不支持长句，直接拦截跳过）。
    /// </summary>
    public static bool IsLongFreeformSentence(string text, string sourceLang)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (sourceLang == "zh")
        {
            var cjkCount = 0;
            foreach (var ch in text)
            {
                if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                {
                    cjkCount++;
                }
            }

            if (cjkCount > MaxCompositeCjkLength)
            {
                return true;
            }

            if (cjkCount >= 12 &&
                (text.IndexOf('。') >= 0 || text.IndexOf('，') >= 0 ||
                 RuntimeCompatibility.Contains(text, "应当", StringComparison.Ordinal) ||
                 RuntimeCompatibility.Contains(text, "必须", StringComparison.Ordinal) ||
                 RuntimeCompatibility.Contains(text, "不得", StringComparison.Ordinal)))
            {
                return true;
            }

            return false;
        }

        if (sourceLang == "en")
        {
            var wordCount = EnglishWordCountRegex.Matches(text).Count;
            if (wordCount > MaxCompositeEnglishWords)
            {
                return true;
            }
            if (wordCount >= 7 && (text.IndexOf('.') >= 0 || text.IndexOf(',') >= 0))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendWithSpacing(StringBuilder sb, string piece, bool isTargetEnglish)
    {
        if (string.IsNullOrEmpty(piece)) return;
        if (isTargetEnglish && sb.Length > 0 && NeedsSpaceBetween(sb[sb.Length - 1], piece[0]))
        {
            sb.Append(' ');
        }
        sb.Append(piece);
    }

    private static string NormalizeDelimiter(string delimiter, string dstLang)
    {
        if (dstLang == "zh")
        {
            return delimiter.Replace("(", "（").Replace(")", "）");
        }

        return delimiter
            .Replace("、", ", ")
            .Replace("，", ", ")
            .Replace("；", "; ")
            .Replace("：", ": ")
            .Replace("（", " (")
            .Replace("）", ")");
    }

    private string ReplaceEnglishWordsWithMorphology(string text, out bool hitAny)
    {
        var hit = false;
        var replaced = EnglishWordTokenRegex.Replace(text, m =>
        {
            if (_englishDictionary.TryLookupEnglishWordWithMorphology(m.Value, out var zh))
            {
                hit = true;
                return zh;
            }
            return m.Value;
        });
        hitAny = hit;
        return replaced;
    }

    private static bool NeedsSpaceBetween(char left, char right)
    {
        if (char.IsWhiteSpace(left) || char.IsWhiteSpace(right)) return false;
        if (left is '(' or '[' or '/' or '-' or ':' or '（' or '【') return false;
        if (right is ')' or ']' or '/' or '-' or ',' or '.' or ';' or ':' or '）' or '】') return false;
        if (left is ')' or ']' && char.IsLetterOrDigit(right)) return true;
        return char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right);
    }

    private static string CleanupSpacing(string raw, string dstLang)
    {
        var cleaned = MultiSpaceRegex.Replace(raw, " ").Trim();
        if (dstLang == "en")
        {
            cleaned = cleaned.Replace(" )", ")").Replace("( ", "(").Replace(" ,", ",").Replace(" :", ":");
        }
        else if (dstLang == "zh")
        {
            cleaned = Regex.Replace(cleaned, @"(?<=[\u4E00-\u9FFF])\s+(?=[\u4E00-\u9FFF])", string.Empty);
            cleaned = DeduplicateChineseCompounds(cleaned);
        }
        return cleaned;
    }

    private static string DeduplicateChineseCompounds(string zh)
    {
        var s = zh;
        s = s.Replace("室房间", "室")
             .Replace("间房间", "间")
             .Replace("隔墙墙体", "隔墙")
             .Replace("隔墙墙", "隔墙")
             .Replace("墙体墙", "墙体")
             .Replace("停车车库", "停车库")
             .Replace("栏杆扶手", "扶手")
             .Replace("平面图平面图", "平面图")
             .Replace("立面图立面图", "立面图");
        return s;
    }
}
