using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 图纸标准确定性排版后处理器（零 AutoCAD 依赖，全量可单元测试）：
/// 1. 严格保护所有 AutoCAD MText/DBText 控制码（\f;\H;\W;\C;\P;\L;%%c;%%p;\U+XXXX;&lt;&gt; 等）绝不被改写；
/// 2. 目标为美标英文且开启全大写（ALL CAPS）时，安全转换英文为全大写并严格保护 SI 与工程单位法定大小写（mm、kPa、MPa、kN、m²、kW、pH、psi、f'c 等）；
/// 3. 目标为英文时清理残留全角中文标点（，。；：（）【】、）为规范半角 ASCII 标点；
/// 4. 目标为中文时规范中文语境下的标点为全角，并严格保护数字小数点、比例（1:100）、构件号（KL1(2)）与规范号（GB 50016-2014）。
/// </summary>
public static class DrawingStandardFormatter
{
    // 匹配 AutoCAD MText 完整控制码（严格区分带分号参数码 \A\C\F\H\p\Q\S\T\W 与无分号开关码 \P\N\L\l\O\o\K\k\~，防止美标全大写把 \h0.8x; 或 \o/\k 改坏）
    private static readonly Regex MTextControlCodeRegex = new(
        @"\\\\|\\\{|\\\}|\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|\\(?:[AaCcFfHhQqSsTtWw]|p)[^;{}]*;|\\[PNLlOoKk~]|%%(?:[cCdDpPoOuUkK]|[0-9]{3})|<>|[{}]",
        RegexOptions.Compiled);

    // 单行 DBText / 属性仅保护 %% 符号与 \U+/\M+ 编码，不把普通花括号或字面反斜杠当作 MText 控制码
    private static readonly Regex PlainControlCodeRegex = new(
        @"\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|%%(?:[cCdDpPoOuUkK]|[0-9]{3})",
        RegexOptions.Compiled);

    // 匹配需要严格保护法定大小写的 SI 与工程单位/力学符号（美标 ALL CAPS 绝不能把 mm 变成 MM 或把 kN/m² 变成 KN/M²；
    // 允许行首或冒号后出现明确 SI 单位如 "UNIT:kPa"、"\Pmm"）
    private static readonly Regex ProtectedUnitTokenRegex = new(
        @"(?<=^|[\d\s/×xX\-\(\):])(?:m[²³23]/h|m[²³23]/s|m[²³23]|kN/m[²³23]|N/mm[²2]|kN·m|kN\.m|L/s|L/min|kg/m[²³23]|mm|cm|km|kPa|MPa|GPa|kN|kVA|kVar|kWh|kW|MHz|kHz|Hz|dBA|dB|kg|mg|psi|ksi|psf|pcf|ppm|rpm|c/c)(?![A-Za-z])|" +
        @"(?<=\d\s*)(?:Pa|bar|min|sec|ft|in|lb|lbs|m|s|h|g|t)(?![A-Za-z0-9])|" +
        @"\b(?:pH|f'c|f'y|fck|fyk|fy|fc|ftk|dBA|dB|c/c)\b",
        RegexOptions.Compiled);

    private static readonly Regex CjkCharRegex = new(@"[\u4E00-\u9FFF\u3400-\u4DBF]", RegexOptions.Compiled);
    private static readonly Regex CjkParenRegex = new(@"\(([^()]*[\u4E00-\u9FFF][^()]*)\)", RegexOptions.Compiled);
    private static readonly Regex CjkCommaRegex = new(@"(?<=[\u4E00-\u9FFF）\u3001])\s*,\s*", RegexOptions.Compiled);
    private static readonly Regex CjkSemicolonRegex = new(@"(?<=[\u4E00-\u9FFF）])\s*;\s*", RegexOptions.Compiled);
    private static readonly Regex CjkColonRegex = new(@"(?<=[\u4E00-\u9FFF）])\s*:\s*", RegexOptions.Compiled);

    public static string Format(
        string text,
        string targetLanguage,
        string? drawingStandard,
        bool usUppercaseStyle = true,
        bool isMText = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var dst = (targetLanguage ?? string.Empty).Trim().ToLowerInvariant();
        var std = DrawingStandards.Normalize(drawingStandard);
        if (dst != "en" && dst != "zh")
        {
            return text;
        }

        // 将控制码切分保护，仅对可见文本段执行排版规范化
        var controlRegex = isMText ? MTextControlCodeRegex : PlainControlCodeRegex;
        var sb = new StringBuilder(text.Length + 16);
        var cursor = 0;
        foreach (Match match in controlRegex.Matches(text))
        {
            if (match.Index > cursor)
            {
                var segment = text.Substring(cursor, match.Index - cursor);
                sb.Append(FormatVisibleSegment(segment, dst, std, usUppercaseStyle));
            }
            sb.Append(match.Value);
            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            var tail = text.Substring(cursor);
            sb.Append(FormatVisibleSegment(tail, dst, std, usUppercaseStyle));
        }

        return sb.ToString();
    }

    private static string FormatVisibleSegment(string segment, string targetLang, string standard, bool usUppercaseStyle)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return segment;
        }

        if (targetLang == "en")
        {
            var normalized = NormalizeEnglishPunctuation(segment);
            if (standard == DrawingStandards.Us && usUppercaseStyle)
            {
                normalized = ToUsBlueprintUppercase(normalized);
            }
            return normalized;
        }

        if (targetLang == "zh")
        {
            return NormalizeChinesePunctuation(segment);
        }

        return segment;
    }

    internal static string NormalizeEnglishPunctuation(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var sb = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            switch (ch)
            {
                case '，':
                case '、':
                    sb.Append(',');
                    if (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '\r' && text[i + 1] != '\n')
                        sb.Append(' ');
                    break;
                case '。':
                    sb.Append('.');
                    if (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '\r' && text[i + 1] != '\n')
                        sb.Append(' ');
                    break;
                case '；':
                    sb.Append(';');
                    if (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '\r' && text[i + 1] != '\n')
                        sb.Append(' ');
                    break;
                case '：':
                    sb.Append(':');
                    if (i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '\r' && text[i + 1] != '\n')
                        sb.Append(' ');
                    break;
                case '（':
                    sb.Append('(');
                    break;
                case '）':
                    sb.Append(')');
                    break;
                case '【':
                    sb.Append('[');
                    break;
                case '】':
                    sb.Append(']');
                    break;
                case '“':
                case '”':
                    sb.Append('"');
                    break;
                case '‘':
                case '’':
                    sb.Append('\'');
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 美标 NCS 全大写转换：将普通英文转为大写，同时严格保留 SI 物理单位与工程力学符号的法定大小写。
    /// </summary>
    internal static string ToUsBlueprintUppercase(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var sb = new StringBuilder(text.Length);
        var cursor = 0;
        foreach (Match unitMatch in ProtectedUnitTokenRegex.Matches(text))
        {
            if (unitMatch.Index > cursor)
            {
                sb.Append(text.Substring(cursor, unitMatch.Index - cursor).ToUpperInvariant());
            }
            sb.Append(unitMatch.Value);
            cursor = unitMatch.Index + unitMatch.Length;
        }

        if (cursor < text.Length)
        {
            sb.Append(text.Substring(cursor).ToUpperInvariant());
        }

        return sb.ToString();
    }

    internal static string NormalizeChinesePunctuation(string text)
    {
        if (string.IsNullOrEmpty(text) || !CjkCharRegex.IsMatch(text))
        {
            return text;
        }

        var result = text;
        // 仅转换包含中文字符的括号，避免误改 KL1(2)、(A1) 等构件/图号括号
        result = CjkParenRegex.Replace(result, "（$1）");
        // 仅转换紧跟在中文字符或中文右括号后的半角逗号/分号/冒号，避免误改 1:100、4,000 psi、±0.000
        result = CjkCommaRegex.Replace(result, "，");
        result = CjkSemicolonRegex.Replace(result, "；");
        result = CjkColonRegex.Replace(result, "：");
        return result;
    }
}
