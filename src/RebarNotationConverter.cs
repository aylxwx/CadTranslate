using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 结构配筋标注多标准确定性双向转换引擎（零 AutoCAD 依赖，全模式通用：AI / 非AI / 表格 / 批量 / Excel / 质检）：
/// 1. 全面识别国内 TSSD/探索者（%%130–%%135）、22G101/PKPM 字母代号（A/B/C/D/E）及直径符号（%%c/Φ/φ/Ø/ø）配筋标注；
/// 2. 按所选图纸标准执行规范化输出（统一采用 AutoCAD 全字体通用直径符 %%c，杜绝国外缺 tssdeng.shx 时变成问号，且国外出图绝不残留“@”间距）：
///    - 美标（US / ACI 315 / NCS）：%%c12-200 O.C.、%%c8-100/200 O.C. (2-LEG)、4-%%c22、4-%%c12 (SIDE)
///    - 欧标（EU / Eurocode 2 / BS 8666 / ISO 3766）：%%c12-200 c/c、%%c8-100/200 c/c (2-leg)、4-%%c22、4-%%c12 (Side)
///    - 国标英文（GB）：%%c12-200 c/c、%%c8-100/200 c/c (2-leg)、4-%%c22
///    - 俄标（RU / GOST 21.501）：%%c12 ш.200、%%c8 ш.100/200 (2-ветв.)、4-%%c22
/// 3. 支持外图汉化（en → zh）反向转换：将 Ø12-200 c/c、%%c12-200 O.C.、H12-150 c/c、R8-100/200 c/c (2-leg)、4-Ø22、#4 @ 8" O.C. 还原为国内规范 @ 表达（严守红线，不换算 #4/英寸）；
/// 4. 严格消歧：绝不误改混凝土强度等级（C30、C30/37）、钢材牌号（HRB400）、管径（DN150、%%c100）、轴号（A1、B2）或构件号（KL1(2)）。
/// </summary>
public static class RebarNotationConverter
{
    private const string ValidDia = @"(?:40|36|32|28|25|22|20|18|16|14|12|11|10|9|8|7|6\.5|6|5)";
    private const string CountDia = @"(?:40|36|32|28|25|22|20|18|16|14|12|10|8|6\.5|6)";

    // MText 控制码与占位符跳过器：刻意放行 %%130–%%135 与 %%c/%%C 以便配筋正则在可见段中完整匹配
    private static readonly Regex MTextSkipRegex = new(
        @"\[\[CAD_FMT_\d{4}\]\]|\[\[T\d{4}\]\]|\\\\|\\\{|\\\}|\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|\\(?:[AaCcFfHhQqTtWw]|p)[^;{}]*;|\\[PNLlOoKk~]|%%(?:[dDpPoOuUkK]|(?!13[0-5])[0-9]{3})|<>|[{}]",
        RegexOptions.Compiled);

    private static readonly Regex PlainTextSkipRegex = new(
        @"\[\[CAD_FMT_\d{4}\]\]|\[\[T\d{4}\]\]|\\[Uu]\+[0-9A-Fa-f]{4}|\\[Mm]\+[1-5][0-9A-Fa-f]{4}|%%(?:[dDpPoOuUkK]|(?!13[0-5])[0-9]{3})",
        RegexOptions.Compiled);

    // 残留 TSSD 钢筋控制码检测（用于出图质检雷达）
    private static readonly Regex TssdRebarCodeRegex = new(
        @"%%13[0-5]" + ValidDia + @"(?![0-9])",
        RegexOptions.Compiled);

    // ==================== 中 → 外（zh → en / ru）配筋模式 ====================

    // 1. 带 @ 间距的配筋：%%13212@200、%%1308@100/200(2)、%%13210@100(4)/200(2)、%%13212/14@200、C12@200、A8@100/200(2)、Φ10@150、%%c12@200
    //    说明：对于字母前缀 [A-E]，要求后面必须紧跟有效钢筋直径 + @间距，且间距后不跟字母或小数点（避免误命中邮箱）
    private static readonly Regex ZhSpacingRebarRegex = new(
        @"(?:(?<sym>%%13[0-5]|%%[cC]|[ΦφØø∅])|(?<![A-Za-z0-9])(?<sym>[ABCDE])|(?<=[XY&:;；，,/\s(\[])(?<sym>[ABCDE]))" +
        @"(?<dia>" + ValidDia + @"(?:/" + ValidDia + @")?)" +
        @"\s*@\s*" +
        @"(?<sp1>\d{2,3})(?:\s*[（(](?<leg1>\d{1,2})[）)])?" +
        @"(?:\s*/\s*(?<sp2>\d{2,3})(?:\s*[（(](?<leg2>\d{1,2})[）)])?)?" +
        @"(?:\s*mm)?" +
        @"(?:\s*[（(](?<legTail>\d{1,2})[）)])?" +
        @"(?![A-Za-z0-9\.])",
        RegexOptions.Compiled);

    // 2. 梁腰筋/抗扭筋（22G101）：G4%%13212、N4%%13214、G4C12、N6C14、G4Φ12
    private static readonly Regex ZhWaistRebarRegex = new(
        @"(?<![A-Za-z0-9])(?<kind>[GN])\s*(?<cnt>[1-9]\d?)" +
        @"(?<sym>%%13[0-5]|%%[cC]|[ΦφØø∅]|[ABCDE])" +
        @"(?<dia>" + CountDia + @")" +
        @"(?![A-Za-z0-9@])",
        RegexOptions.Compiled);

    // 3. 根数 + 钢筋直径：4%%13222、2%%13225+2%%13222、4C22、2C25+2C22、4Φ22、2%%c25
    //    说明：对于裸字母 [ABCDE]（不含 %%13x/Φ/%%c），限制根数 >= 2 且在非结构专业停用，防止误伤电气断路器 1C16 / 3C32
    private static readonly Regex ZhCountRebarRegex = new(
        @"(?<![A-Za-z0-9\.])(?<cnt>[1-9]|[12]\d|30)" +
        @"(?<sym>%%13[0-5]|%%[cC]|[ΦφØø∅]|[ABCDE])" +
        @"(?<dia>" + CountDia + @")" +
        @"(?![A-Za-z0-9@])",
        RegexOptions.Compiled);

    // 4. 独立 TSSD 钢筋规格（无间距、无根数，如 %%13214、%%1308）：必须把 TSSD 私有码转为通用 %%c，避免国外电脑无 tssdeng.shx 变问号
    private static readonly Regex ZhStandaloneTssdRegex = new(
        @"%%13[0-5](?<dia>" + ValidDia + @"(?:/" + ValidDia + @")?)(?![0-9])",
        RegexOptions.Compiled);

    private static readonly HashSet<string> CommonMcbAmps = new(StringComparer.Ordinal) { "6", "10", "16", "20", "25", "32", "40" };
    private static readonly HashSet<string> LampTubeDiameters = new(StringComparer.Ordinal) { "5", "8", "12" };
    private static readonly HashSet<string> CommonRValues = new(StringComparer.Ordinal) { "10", "12", "14", "16", "18", "20", "22", "25", "28", "30", "32", "36", "40" };

    // ==================== 外 → 中（en → zh）配筋模式 ====================

    // 1. 美标英制钢筋带间距：#4 @ 8" O.C.、#5-12" O.C.、#4 at 200 O.C.（严守安全红线：保留 #4 与 8" 原值，仅转换间距表达）
    private static readonly Regex EnImperialSpacingRebarRegex = new(
        @"(?<bar>#[3-9]|#1[0148])\s*(?:@|-|\bat\b)\s*(?<sp>\d{1,3}(?:\.\d+)?(?:\""|''|in\.?|mm)?(?:/\d{1,3}(?:\""|''|in\.?|mm)?)?)\s*(?:O\.?C\.?|c/c|C/C)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 2. 欧/美公制带间距配筋（含可选双区不同肢数或尾部肢数）：
    //    Ø12-200 c/c、%%c12-200 O.C.、Ø8-100/200 c/c (2-leg)、%%c10-100(4-LEG)/200(2-LEG) O.C.、H12-200 c/c、R8-100/200 c/c (2-leg)、Ø12 at 200 O.C.
    private static readonly Regex EnMetricSpacingRebarRegex = new(
        @"(?:(?<sym>%%[cC]|[ØøΦφ∅])|(?<![A-Za-z0-9])(?<sym>(?-i:[HTRY])))\s*" +
        @"(?<dia>" + ValidDia + @"(?:/" + ValidDia + @")?)" +
        @"(?:\s*(?:-|@|\bat\b)\s*|\s+)" +
        @"(?<sp1>\d{2,3})(?:\s*\((?<leg1>\d{1,2})[-\s]*legs?\))?" +
        @"(?:\s*/\s*(?<sp2>\d{2,3})(?:\s*\((?<leg2>\d{1,2})[-\s]*legs?\))?)?" +
        @"(?:\s*mm)?" +
        @"\s*(?:c/c|C/C|O\.?C\.?)" +
        @"(?:\s*\((?<legTail>\d{1,2})[-\s]*legs?\))?" +
        @"(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 3. 欧/美腰筋/抗扭筋反向还原：4-%%c12 (SIDE) -> G4%%c12、4-Ø14 (TORSION) -> N4%%c14
    private static readonly Regex EnWaistRebarRegex = new(
        @"(?<![A-Za-z0-9\.])(?<cnt>[1-9]|[12]\d|30)\s*[-–]?\s*(?:%%[cC]|[ØøΦφ∅]|[HTRY])\s*(?<dia>" + CountDia + @")\s*\((?<kind>SIDE|TORSION)\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 4. 欧/美根数 + 直径：4-Ø22、4-%%c22、2-Ø25+2-Ø22、4H22、4-H22、4T20
    private static readonly Regex EnCountRebarRegex = new(
        @"(?<![A-Za-z0-9\.])(?<cnt>[1-9]|[12]\d|30)" +
        @"(?:\s*[-–]\s*(?<sym>%%[cC]|[ØøΦφ∅]|[HTRY])|(?<sym>[ØøΦφ∅]|[HTRY]))" +
        @"(?<dia>" + CountDia + @")" +
        @"(?![A-Za-z0-9@])",
        RegexOptions.Compiled);

    /// <summary>
    /// 检测文本中是否包含需要按目标规范转换的钢筋配筋表达（供 CadTextFilter 放行纯配筋标注）。
    /// </summary>
    public static bool ContainsRebarNotation(string? rawContent, bool isMText, string? sourceLanguage, string? discipline = null)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return false;
        }

        var src = (sourceLanguage ?? "zh").Trim().ToLowerInvariant();
        if (src != "zh" && src != "en")
        {
            return false;
        }

        var allowBareLetters = AllowBareLetterRebar(discipline);
        var isExplicitStructural = IsExplicitStructuralDiscipline(discipline);
        var found = false;
        ScanVisibleSegments(rawContent!, isMText, segment =>
        {
            if (found || string.IsNullOrWhiteSpace(segment))
            {
                return segment;
            }

            if (src == "zh")
            {
                if (ZhSpacingRebarRegex.IsMatch(segment) ||
                    ZhStandaloneTssdRegex.IsMatch(segment) ||
                    HasValidZhWaistMatch(segment, allowBareLetters) ||
                    HasValidZhCountMatch(segment, allowBareLetters, isExplicitStructural))
                {
                    found = true;
                }
            }
            else if (src == "en")
            {
                if (EnImperialSpacingRebarRegex.IsMatch(segment) ||
                    EnMetricSpacingRebarRegex.IsMatch(segment) ||
                    EnWaistRebarRegex.IsMatch(segment) ||
                    HasValidEnCountMatch(segment, allowBareLetters, isExplicitStructural))
                {
                    found = true;
                }
            }

            return segment;
        });

        return found;
    }

    /// <summary>
    /// 检测文本中是否仍残留未转换的国产 TSSD 私有钢筋码（%%130–%%135），供出图质检雷达捕获。
    /// </summary>
    public static bool ContainsResidualTssdRebarCode(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return false;
        }

        return TssdRebarCodeRegex.IsMatch(rawContent!);
    }

    /// <summary>
    /// 按所选图纸标准与语言方向，确定性转换文本中的全部配筋表达（严格保护 MText 控制码与格式占位符）。
    /// </summary>
    public static string Convert(
        string rawContent,
        string? sourceLanguage,
        string? targetLanguage,
        string? drawingStandard,
        bool usUppercaseStyle,
        bool isMText,
        out bool converted,
        string? discipline = null)
    {
        converted = false;
        if (string.IsNullOrEmpty(rawContent))
        {
            return rawContent;
        }

        var src = (sourceLanguage ?? "zh").Trim().ToLowerInvariant();
        var dst = (targetLanguage ?? "en").Trim().ToLowerInvariant();
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            return rawContent;
        }

        var std = DrawingStandards.Normalize(drawingStandard);
        var allowBareLetters = AllowBareLetterRebar(discipline);
        var isExplicitStructural = IsExplicitStructuralDiscipline(discipline);
        var anyChanged = false;

        var result = ScanVisibleSegments(rawContent, isMText, segment =>
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                return segment;
            }

            string updated;
            if (src == "zh" && (dst == "en" || dst == "ru"))
            {
                updated = ConvertChineseRebarSegment(segment, dst, std, usUppercaseStyle, allowBareLetters, isExplicitStructural);
            }
            else if (src == "en" && dst == "zh")
            {
                updated = ConvertForeignRebarSegmentToChinese(segment, allowBareLetters, isExplicitStructural);
            }
            else
            {
                return segment;
            }

            if (!string.Equals(updated, segment, StringComparison.Ordinal))
            {
                anyChanged = true;
            }

            return updated;
        });

        converted = anyChanged;
        return result;
    }

    /// <summary>
    /// 纯配筋实体 0ms 离线直译快路径：
    /// 先按所选图纸标准转换全部配筋表达，若转换后已不含剩余待译自然语言文本（例如 %%13212@200、%%1308@100/200(2)、4%%13222、Ø12-200 c/c），
    /// 则直接返回最终结果，跳过 API 请求并 100% 保证规范准确。
    /// </summary>
    public static bool TryTranslatePureRebarFastPath(
        string rawContent,
        bool isMText,
        string? sourceLanguage,
        string? targetLanguage,
        string? drawingStandard,
        bool usUppercaseStyle,
        out string translated,
        string? discipline = null)
    {
        translated = rawContent;
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return false;
        }

        var convertedText = Convert(
            rawContent,
            sourceLanguage,
            targetLanguage,
            drawingStandard,
            usUppercaseStyle,
            isMText,
            out var converted,
            discipline);

        if (!converted)
        {
            return false;
        }

        // 若转换后仍有需要翻译的正文文字（如“板底筋 %%c10-150 O.C. 双层双向”），交回主流程继续翻译剩余文字
        if (CadTextFilter.NeedsTextTranslationOnly(convertedText, isMText, sourceLanguage ?? "zh", skipCodes: true))
        {
            return false;
        }

        translated = convertedText;
        return true;
    }

    private static bool AllowBareLetterRebar(string? discipline)
    {
        var norm = EngineeringDisciplines.Normalize(discipline);
        return norm is EngineeringDisciplines.General or EngineeringDisciplines.Structure;
    }

    private static bool IsExplicitStructuralDiscipline(string? discipline) =>
        EngineeringDisciplines.Normalize(discipline) == EngineeringDisciplines.Structure;

    private static bool IsBareLetterSymbol(string sym) =>
        sym.Length == 1 && sym[0] >= 'A' && sym[0] <= 'Z';

    private static bool IsSafeZhWaistMatch(Match m, bool allowBareLetters)
    {
        var sym = m.Groups["sym"].Value;
        return !IsBareLetterSymbol(sym) || allowBareLetters;
    }

    private static bool IsSafeZhCountMatch(string segment, Match m, bool allowBareLetters, bool isExplicitStructural)
    {
        var sym = m.Groups["sym"].Value;
        if (!IsBareLetterSymbol(sym)) return true;
        if (!allowBareLetters) return false;

        var cnt = m.Groups["cnt"].Value;
        var dia = m.Groups["dia"].Value;
        // 防止通用模式下误伤电气空开/回路编号（如 1C16、2C20、3C32、4C32）与楼层/房间号（1B12、2A10）；
        // 但若位于复合配筋表达式中（如 2C25+2C22、2C20/2C18 或含 @/筋/梁/柱/板 上下文）则正常放行
        if (!isExplicitStructural && !HasRebarCompoundContext(segment))
        {
            if (cnt == "1") return false;
            if (sym == "C" && cnt is "2" or "3" or "4" && CommonMcbAmps.Contains(dia))
            {
                return false;
            }
            if (sym is "A" or "B" && cnt is "1" or "2" && dia is "10" or "12")
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasRebarCompoundContext(string segment)
    {
        if (string.IsNullOrEmpty(segment)) return false;
        if (segment.IndexOf('+') >= 0 ||
            segment.IndexOf('@') >= 0 ||
            RuntimeCompatibility.Contains(segment, "%%13", StringComparison.OrdinalIgnoreCase) ||
            RuntimeCompatibility.Contains(segment, "%%c", StringComparison.OrdinalIgnoreCase) ||
            segment.IndexOf('Φ') >= 0 || segment.IndexOf('φ') >= 0 || segment.IndexOf('Ø') >= 0)
        {
            return true;
        }
        foreach (var ch in segment)
        {
            if (ch is '筋' or '梁' or '柱' or '板' or '箍' or '锚' or '搭')
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSafeEnCountMatch(Match m, bool allowBareLetters, bool isExplicitStructural)
    {
        var sym = m.Groups["sym"].Value;
        if (!IsBareLetterSymbol(sym)) return true;
        if (!allowBareLetters) return false;

        var dia = m.Groups["dia"].Value;
        // 严防误伤荧光灯管（2-T8、4-T8、2T8、2-T12）与保温热阻值（1-R20、2-R30）
        if (sym == "T" && LampTubeDiameters.Contains(dia))
        {
            return false;
        }
        if (sym == "R" && !isExplicitStructural && CommonRValues.Contains(dia))
        {
            return false;
        }
        return true;
    }

    private static bool HasValidZhWaistMatch(string segment, bool allowBareLetters)
    {
        foreach (Match m in ZhWaistRebarRegex.Matches(segment))
        {
            if (IsSafeZhWaistMatch(m, allowBareLetters)) return true;
        }
        return false;
    }

    private static bool HasValidZhCountMatch(string segment, bool allowBareLetters, bool isExplicitStructural)
    {
        foreach (Match m in ZhCountRebarRegex.Matches(segment))
        {
            if (IsSafeZhCountMatch(segment, m, allowBareLetters, isExplicitStructural)) return true;
        }
        return false;
    }

    private static bool HasValidEnCountMatch(string segment, bool allowBareLetters, bool isExplicitStructural)
    {
        foreach (Match m in EnCountRebarRegex.Matches(segment))
        {
            if (IsSafeEnCountMatch(m, allowBareLetters, isExplicitStructural)) return true;
        }
        return false;
    }

    private static string ConvertChineseRebarSegment(
        string segment,
        string dstLang,
        string standard,
        bool usUppercaseStyle,
        bool allowBareLetters,
        bool isExplicitStructural)
    {
        var text = segment;

        // 1. 间距配筋（最高优先级，避免被无间距规则拆散）
        text = ZhSpacingRebarRegex.Replace(text, m =>
        {
            var dia = m.Groups["dia"].Value;
            var sp1 = m.Groups["sp1"].Value;
            var leg1 = m.Groups["leg1"].Value;
            var sp2 = m.Groups["sp2"].Value;
            var leg2 = m.Groups["leg2"].Value;
            var legTail = m.Groups["legTail"].Value;

            // 若仅在末尾标注一次肢数（如 @200(2) 或 @100/200(2)），归为统一尾部肢数；
            // 仅当加密区与非加密区分别标注不同肢数时（如 @100(4)/200(2)），才保留逐区肢数。
            if (string.IsNullOrEmpty(sp2) && !string.IsNullOrEmpty(leg1) && string.IsNullOrEmpty(legTail))
            {
                legTail = leg1;
                leg1 = string.Empty;
            }
            else if (!string.IsNullOrEmpty(sp2) && string.IsNullOrEmpty(leg1) && !string.IsNullOrEmpty(leg2) && string.IsNullOrEmpty(legTail))
            {
                legTail = leg2;
                leg2 = string.Empty;
            }

            if (dstLang == "ru")
            {
                var spPartRu = BuildSpacingPart(sp1, leg1, sp2, leg2, "ветв.");
                var tailRu = string.IsNullOrEmpty(legTail) ? string.Empty : $" ({legTail}-ветв.)";
                return $"%%c{dia} ш.{spPartRu}{tailRu}";
            }

            if (standard == DrawingStandards.Us)
            {
                var legUnit = usUppercaseStyle ? "LEG" : "leg";
                var spPartUs = BuildSpacingPart(sp1, leg1, sp2, leg2, legUnit);
                var tailUs = string.IsNullOrEmpty(legTail) ? string.Empty : $" ({legTail}-{legUnit})";
                return $"%%c{dia}-{spPartUs} O.C.{tailUs}";
            }

            // 欧标 EU 与国标英文 GB 均采用 ISO 3766 / Eurocode 2 通用直径符 + 无“@”中心距 c/c
            var spPartEu = BuildSpacingPart(sp1, leg1, sp2, leg2, "leg");
            var tailEu = string.IsNullOrEmpty(legTail) ? string.Empty : $" ({legTail}-leg)";
            return $"%%c{dia}-{spPartEu} c/c{tailEu}";
        });

        // 2. 22G101 梁构造腰筋（G）与抗扭腰筋（N）
        text = ZhWaistRebarRegex.Replace(text, m =>
        {
            if (!IsSafeZhWaistMatch(m, allowBareLetters)) return m.Value;
            var kind = m.Groups["kind"].Value;
            var cnt = m.Groups["cnt"].Value;
            var dia = m.Groups["dia"].Value;

            if (dstLang == "ru")
            {
                var ruTag = kind == "N" ? "круч." : "прод. бок.";
                return $"{cnt}-%%c{dia} ({ruTag})";
            }

            if (standard == DrawingStandards.Us)
            {
                var usTag = kind == "N"
                    ? (usUppercaseStyle ? "TORSION" : "Torsion")
                    : (usUppercaseStyle ? "SIDE" : "Side");
                return $"{cnt}-%%c{dia} ({usTag})";
            }

            var tag = kind == "N" ? "Torsion" : "Side";
            return $"{cnt}-%%c{dia} ({tag})";
        });

        // 3. 根数 + 钢筋直径（4%%13222 -> 4-%%c22、2C25+2C22 -> 2-%%c25+2-%%c22）
        text = ZhCountRebarRegex.Replace(text, m =>
        {
            if (!IsSafeZhCountMatch(segment, m, allowBareLetters, isExplicitStructural)) return m.Value;
            var cnt = m.Groups["cnt"].Value;
            var dia = m.Groups["dia"].Value;
            return $"{cnt}-%%c{dia}";
        });

        // 4. 独立 TSSD 钢筋符号（%%13214 -> %%c14）
        text = ZhStandaloneTssdRegex.Replace(text, m =>
        {
            var dia = m.Groups["dia"].Value;
            return $"%%c{dia}";
        });

        return text;
    }

    private static string ConvertForeignRebarSegmentToChinese(string segment, bool allowBareLetters, bool isExplicitStructural)
    {
        var text = segment;

        // 1. 美标英制钢筋（保留 #4 与 8" 原始规格，仅转换为中文 @ 间距表达）
        text = EnImperialSpacingRebarRegex.Replace(text, m =>
        {
            var bar = m.Groups["bar"].Value;
            var sp = m.Groups["sp"].Value.Trim();
            return $"{bar}@{sp}";
        });

        // 2. 欧/美公制间距配筋 -> %%c12@200、%%c8@100/200(2)、%%c10@100(4)/200(2)
        text = EnMetricSpacingRebarRegex.Replace(text, m =>
        {
            var dia = m.Groups["dia"].Value;
            var sp1 = m.Groups["sp1"].Value;
            var leg1 = m.Groups["leg1"].Value;
            var sp2 = m.Groups["sp2"].Value;
            var leg2 = m.Groups["leg2"].Value;
            var legTail = m.Groups["legTail"].Value;

            var sb = new StringBuilder(24);
            sb.Append("%%c").Append(dia).Append('@').Append(sp1);
            if (!string.IsNullOrEmpty(leg1))
            {
                sb.Append('(').Append(leg1).Append(')');
            }
            if (!string.IsNullOrEmpty(sp2))
            {
                sb.Append('/').Append(sp2);
                if (!string.IsNullOrEmpty(leg2))
                {
                    sb.Append('(').Append(leg2).Append(')');
                }
            }
            if (!string.IsNullOrEmpty(legTail))
            {
                sb.Append('(').Append(legTail).Append(')');
            }
            return sb.ToString();
        });

        // 3. 腰筋/抗扭筋反向还原：4-%%c12 (SIDE) -> G4%%c12、4-Ø14 (TORSION) -> N4%%c14
        text = EnWaistRebarRegex.Replace(text, m =>
        {
            var cnt = m.Groups["cnt"].Value;
            var dia = m.Groups["dia"].Value;
            var kind = m.Groups["kind"].Value.Equals("TORSION", StringComparison.OrdinalIgnoreCase) ? "N" : "G";
            return $"{kind}{cnt}%%c{dia}";
        });

        // 4. 根数 + 直径：4-Ø22 / 4-%%c22 / 4H22 -> 4%%c22（严防误伤灯具 4-T8 与热阻 1-R20）
        text = EnCountRebarRegex.Replace(text, m =>
        {
            if (!IsSafeEnCountMatch(m, allowBareLetters, isExplicitStructural)) return m.Value;
            var cnt = m.Groups["cnt"].Value;
            var dia = m.Groups["dia"].Value;
            return $"{cnt}%%c{dia}";
        });

        return text;
    }

    private static string BuildSpacingPart(string sp1, string leg1, string sp2, string leg2, string legUnit)
    {
        var sb = new StringBuilder(24);
        sb.Append(sp1);
        if (!string.IsNullOrEmpty(leg1))
        {
            sb.Append('(').Append(leg1).Append('-').Append(legUnit).Append(')');
        }
        if (!string.IsNullOrEmpty(sp2))
        {
            sb.Append('/').Append(sp2);
            if (!string.IsNullOrEmpty(leg2))
            {
                sb.Append('(').Append(leg2).Append('-').Append(legUnit).Append(')');
            }
        }
        return sb.ToString();
    }

    private static string ScanVisibleSegments(string rawContent, bool isMText, Func<string, string> transform)
    {
        var skipRegex = isMText ? MTextSkipRegex : PlainTextSkipRegex;
        var matches = skipRegex.Matches(rawContent);
        if (matches.Count == 0)
        {
            return transform(rawContent);
        }

        var sb = new StringBuilder(rawContent.Length + 16);
        var cursor = 0;
        foreach (Match match in matches)
        {
            if (match.Index > cursor)
            {
                var segment = rawContent.Substring(cursor, match.Index - cursor);
                sb.Append(transform(segment));
            }
            sb.Append(match.Value);
            cursor = match.Index + match.Length;
        }

        if (cursor < rawContent.Length)
        {
            sb.Append(transform(rawContent.Substring(cursor)));
        }

        return sb.ToString();
    }
}
