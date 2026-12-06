using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 面向建筑/工程设计图纸的智能文本过滤、视觉宽度估算与双语输出排版工具。
/// </summary>
public static class CadTextFilter
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(150);

    // 线性 O(N) 单位白名单（彻底替代易触发指数回溯 ReDoS 的嵌套量词正则）
    private static readonly HashSet<string> MeasurementUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "cm", "m", "km", "m2", "m²", "m3", "m³", "in", "ft", "sf", "sqft", "sq",
        "kW", "W", "kVA", "kVar", "V", "A", "Hz", "Pa", "kPa", "MPa", "GPa", "kN", "N",
        "bar", "psi", "ksi", "psf", "pcf", "CFM", "GPM", "BTU/h", "L/s", "m3/h", "m³/h",
        "kg", "lb", "lbs", "t", "℃", "°C", "°F", "dB", "dBA", "%", "‰", "h", "min", "s"
    };

    private static readonly Regex MeasurementTokenRegex = new(
        @"^[\+\-±×xX\*\/\\:;,.()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*?(?:(mm|cm|m|km|m2|m²|m3|m³|in|ft|sf|sq\.?|kW|W|kVA|kVar|V|A|Hz|Pa|kPa|MPa|GPa|kN|N|bar|psi|ksi|psf|pcf|CFM|GPM|BTU/h|L/s|m3/h|m³/h|kg|lb|lbs|t|℃|°C|°F|dB|dBA|%|‰|h|min|s))?[\+\-±×xX\*\/\\:;,.()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    // 单个构件/管径/钢筋/材料牌号词元（严格线性无重叠量词，先切词再逐词校验）
    private static readonly Regex SingleMemberCodeTokenRegex = new(
        @"^[\+\-±()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*" +
        @"(?:[A-Za-z]{1,4}[-_]?\d+[A-Za-z0-9\-_/.()×xX*@+=]*|#\d+|\d+[A-Za-z]{1,2}\d*(?:@[0-9]+)?|\d+(?:\.\d+)?(?:mm|cm|m|kPa|MPa|kN|psi|ksi)?)" +
        @"[\+\-±()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*$",
        RegexOptions.Compiled,
        RegexTimeout);

    // 显式必须翻译的含数字工程短语/序数楼层/耐火极限标记（避免被构件代号误吞）
    private static readonly Regex TranslatableNumberedPhraseRegex = new(
        @"\b(?:\d+(?:st|nd|rd|th)|\d+\s*hr|ei\s*\d+|rei\s*\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex EnglishWordRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex ShortAbbrevRegex = new(@"\b(?:[A-Za-z]\.){2,}|\b[A-Za-z][\/&][A-Za-z]\b", RegexOptions.Compiled, RegexTimeout);

    private static bool IsPureMeasurementLinear(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return true;
        var hasDigit = false;
        foreach (var ch in text)
        {
            if (char.IsDigit(ch)) { hasDigit = true; break; }
        }
        if (!hasDigit) return false;

        foreach (var tok in tokens)
        {
            // 支持复合单位（如 kN/m²、kg/m³、N/mm²、W/mK）按 '/' 拆段后线性校验
            var subParts = tok.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (subParts.Length == 0) continue;
            foreach (var part in subParts)
            {
                if (MeasurementUnits.Contains(part.TrimEnd('.', ',', ';', ':'))) continue;
                try
                {
                    if (!MeasurementTokenRegex.IsMatch(part)) return false;
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsPureMemberCodeLinear(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var tokens = text.Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        var hasCodeWithDigit = false;
        foreach (var tok in tokens)
        {
            // 纯字母单词（无数字）如 BATHROOM / TYP. / VIF / O.C. 绝非纯构件代号
            var tokHasLetter = false;
            var tokHasDigit = false;
            foreach (var ch in tok)
            {
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')) tokHasLetter = true;
                else if (ch >= '0' && ch <= '9') tokHasDigit = true;
            }
            if (tokHasLetter && !tokHasDigit)
            {
                if (!MeasurementUnits.Contains(tok.TrimEnd('.', ';', ':')))
                {
                    return false;
                }
                continue;
            }

            if (tokHasDigit) hasCodeWithDigit = true;

            try
            {
                if (!SingleMemberCodeTokenRegex.IsMatch(tok)) return false;
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        return hasCodeWithDigit;
    }

    /// <summary>
    /// 判断 CAD 实体文字是否需要提交翻译。
    /// 在中译英模式下放行含汉字文本与可按目标标准转换的配筋标注（如 %%13212@200、%%1308@100/200(2)、C12@200、4%%13222），自动跳过标高、轴号、尺寸、管径及纯英文代号；
    /// 在英译中模式下精准放行英文单词、美/欧图纸缩写与外文配筋标注（如 Ø12-200 c/c、%%c12-200 O.C.、4-Ø22、#4 @ 8" O.C.），
    /// 仅跳过纯数字、纯单位表达与纯构件编号（如 DN150、C30/37、HRB400、KL1(2)、300x600mm、12'-6"）。
    /// </summary>
    public static bool NeedsTranslation(string rawContent, bool isMText, string sourceLanguage, bool skipCodes, string? discipline = null)
    {
        if (NeedsTextTranslationOnly(rawContent, isMText, sourceLanguage, skipCodes))
        {
            return true;
        }

        return RebarNotationConverter.ContainsRebarNotation(rawContent, isMText, sourceLanguage, discipline);
    }

    /// <summary>
    /// 仅检测常规自然语言/工程短语是否需要翻译（不含纯配筋触发条件），用于判断配筋预转换后是否已无需再调用大模型或词库。
    /// </summary>
    public static bool NeedsTextTranslationOnly(string rawContent, bool isMText, string sourceLanguage, bool skipCodes)
    {
        var stripped = MTextFormatProtector.StripForAnalysis(rawContent, isMText);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return false;
        }

        if (!skipCodes)
        {
            return true;
        }

        if (string.Equals(sourceLanguage, "zh", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsCjk(stripped);
        }

        if (string.Equals(sourceLanguage, "ru", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsCyrillic(stripped);
        }

        if (string.Equals(sourceLanguage, "en", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = stripped.Trim();
            bool hasLetterWord;
            try
            {
                hasLetterWord = EnglishWordRegex.IsMatch(trimmed) || ShortAbbrevRegex.IsMatch(trimmed);
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }

            if (!hasLetterWord)
            {
                return false;
            }

            try
            {
                if (TranslatableNumberedPhraseRegex.IsMatch(trimmed))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }

            if (IsPureMeasurementLinear(trimmed))
            {
                return false;
            }

            if (IsPureMemberCodeLinear(trimmed))
            {
                return false;
            }

            return true;
        }

        return true;
    }

    public static bool MatchesProtectedKeywords(string rawContent, string? ownerBlockName, string? protectedKeywords)
    {
        if (string.IsNullOrWhiteSpace(protectedKeywords))
        {
            return false;
        }

        var keywords = protectedKeywords!
            .Split(new[] { ',', '，', ';', '；', '\r', '\n', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToArray();
        if (keywords.Length == 0)
        {
            return false;
        }

        var visible = MTextFormatProtector.StripForAnalysis(rawContent, isMText: true);
        foreach (var kw in keywords)
        {
            if ((!string.IsNullOrWhiteSpace(ownerBlockName) &&
                 RuntimeCompatibility.Contains(ownerBlockName!, kw, StringComparison.OrdinalIgnoreCase)) ||
                RuntimeCompatibility.Contains(visible, kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if ((ch >= '\u4E00' && ch <= '\u9FFF') ||
                (ch >= '\u3400' && ch <= '\u4DBF') ||
                (ch >= '\uF900' && ch <= '\uFAFF'))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ContainsCyrillic(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= '\u0400' && ch <= '\u04FF')
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 按中西文字形宽比估算文本最大单行视觉宽度（汉字/全角≈1.85，大写/数字≈1.05，小写≈0.92，窄字符≈0.55）。
    /// 用于避免按字符数粗暴计算导致中译英 DBText 缩放过度或被错误拒绝。
    /// </summary>
    public static double EstimateVisualWidth(string rawContent, bool isMText = true)
    {
        var stripped = MTextFormatProtector.StripForAnalysis(rawContent, isMText);
        if (string.IsNullOrEmpty(stripped))
        {
            return 1.0;
        }

        var lines = stripped.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return 1.0;
        }

        double maxLineWidth = 1.0;
        foreach (var line in lines)
        {
            double width = 0;
            foreach (var ch in line)
            {
                width += GetCharacterVisualWeight(ch);
            }
            if (width > maxLineWidth)
            {
                maxLineWidth = width;
            }
        }

        return maxLineWidth;
    }

    public static double EstimateTotalVisualUnits(string rawContent, bool isMText = true)
    {
        var stripped = MTextFormatProtector.StripForAnalysis(rawContent, isMText);
        if (string.IsNullOrEmpty(stripped))
        {
            return 1.0;
        }

        double total = 0;
        foreach (var ch in stripped)
        {
            if (ch is '\r' or '\n') continue;
            total += GetCharacterVisualWeight(ch);
        }
        return Math.Max(1.0, total);
    }

    private static double GetCharacterVisualWeight(char ch)
    {
        if (ch >= '\u2E80') return 1.85; // CJK 汉字与全角标点
        if (ch is ' ' or '.' or ',' or ':' or ';' or '!' or '\'' or '|' or 'i' or 'l' or 'I' or '-' or '/') return 0.55;
        if (char.IsUpper(ch) || char.IsDigit(ch)) return 1.05;
        if (char.IsLower(ch)) return 0.92;
        return 1.0;
    }

    /// <summary>
    /// 按输出模式拼装最终写回文本（替换原文 / 双语换行 / 双语同行）。
    /// </summary>
    public static string FormatOutput(
        string originalRaw,
        string translatedRestored,
        bool supportsMultiLine,
        string? outputMode)
    {
        var mode = TranslationOutputModes.Normalize(outputMode);
        if (mode == TranslationOutputModes.Replace || mode == TranslationOutputModes.BilingualSeparateLayer)
        {
            return translatedRestored;
        }

        if (string.Equals(originalRaw.Trim(), translatedRestored.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return translatedRestored;
        }

        if (mode == TranslationOutputModes.BilingualNewLine && supportsMultiLine)
        {
            return originalRaw + @"\P" + translatedRestored;
        }

        return originalRaw + " / " + translatedRestored;
    }
}
