using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 面向建筑/工程设计图纸的智能文本过滤、视觉宽度估算与双语输出排版工具。
/// </summary>
public static class CadTextFilter
{
    // 纯数值/标高/比例/尺寸与物理单位（不含任何实词或施工图缩写，例如 300x600mm、±0.000、12'-6"、4,000 psi、2.0 kN/m²）
    private static readonly Regex PureMeasurementRegex = new(
        @"^[\s\+\-±×xX\*\/\\:;,.()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]+" +
        @"(?:(?:\s*(?:mm|cm|m|km|m2|m²|m3|m³|in|ft|sf|sq\.?\s*ft|kW|W|kVA|kVar|V|A|Hz|Pa|kPa|MPa|GPa|kN|N|bar|psi|ksi|psf|pcf|CFM|GPM|BTU/h|L/s|m3/h|m³/h|kg|lb|lbs|t|℃|°C|°F|dB|dBA|%|‰|h|min|s))?" +
        @"[\s\+\-±×xX\*\/\\:;,.()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*)*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 纯工程构件编号/管径/钢筋/材料牌号（每段含字母的代号必须紧贴数字，如 DN150、C30/37、HRB400、B500B、KL1(2)、KZ-3、W12x26、#4；
    // 绝不匹配纯英文单词或美/欧施工图缩写如 BATHROOM、STAIRS、TYP.、VIF、UNO、UON、FFL、SSL、DPC、GWB、CMU、WC、DB、O.C.、C/C）
    private static readonly Regex PureMemberCodeRegex = new(
        @"^[\s\+\-±()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*" +
        @"(?:(?:[A-Za-z]{1,4}[-_]?\d+[A-Za-z0-9\-_/.()×xX*@+=]*|#\d+|\d+[A-Za-z]{1,2}\d*(?:@[0-9]+)?)" +
        @"(?:[\s/×xX,\-+@]+(?:[A-Za-z]{1,4}[-_]?\d+[A-Za-z0-9\-_/.()×xX*@+=]*|\d+(?:\.\d+)?(?:\s*(?:mm|cm|m|kPa|MPa|kN|psi|ksi))?|#\d+))*)" +
        @"[\s\+\-±()（）\[\]{}<>@#%&°′″'" + "\"" + @"0-9._~]*$",
        RegexOptions.Compiled);

    // 显式必须翻译的含数字工程短语/序数楼层/耐火极限标记（避免被构件代号误吞）
    private static readonly Regex TranslatableNumberedPhraseRegex = new(
        @"\b(?:\d+(?:st|nd|rd|th)|\d+\s*hr|ei\s*\d+|rei\s*\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EnglishWordRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);

    /// <summary>
    /// 判断 CAD 实体文字是否需要提交翻译。
    /// 在中译英模式下自动跳过不含汉字的标高、轴号、尺寸、钢筋编号、管径及纯英文代号；
    /// 在英译中模式下精准放行英文单词与美/欧图纸缩写（如 BATHROOM、TYP.、VIF、FFL、SSL、DPC、GWB、O.C.、C/C、1ST FLOOR、EI 60），
    /// 仅跳过纯数字、纯单位表达与纯构件编号（如 DN150、C30/37、HRB400、KL1(2)、300x600mm、12'-6"）。
    /// </summary>
    public static bool NeedsTranslation(string rawContent, bool isMText, string sourceLanguage, bool skipCodes)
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
            // 单字母或纯数字符号（含美标缩写带点如 O.C. / E.W. / C/C 时先检测是否含字母缩写模式）
            var hasLetterWord = EnglishWordRegex.IsMatch(trimmed) ||
                                Regex.IsMatch(trimmed, @"\b(?:[A-Za-z]\.){2,}|\b[A-Za-z][\/&][A-Za-z]\b");
            if (!hasLetterWord)
            {
                return false;
            }

            if (TranslatableNumberedPhraseRegex.IsMatch(trimmed))
            {
                return true;
            }

            if (PureMeasurementRegex.IsMatch(trimmed))
            {
                return false;
            }

            if (PureMemberCodeRegex.IsMatch(trimmed))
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
