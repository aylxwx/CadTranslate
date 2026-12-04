using System.Text.RegularExpressions;

namespace CadTranslate;

public sealed record QaFontRiskAnalysis(
    string RiskCode,
    string Severity,
    string Reason,
    string RecommendedTypeFace);

/// <summary>
/// 出图质检纯规则分析器（零 AutoCAD 依赖，支持独立单元测试）：
/// 1. 漏译残留源语言检测（兼容单语替换、双语分图层与同实体双语对照模式，逐行避免“配电盘 (DB)”类已译词误报）；
/// 2. 文字样式 SHX / 大字体 / 西里尔字符集 / 缺失字体导致“???”问号乱码风险诊断与安全字体推荐。
/// </summary>
public static class DrawingQaAnalyzer
{
    private static readonly Regex LatinWordCheckRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);

    private static readonly HashSet<string> CjkCapableTypeFaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft YaHei", "Microsoft YaHei UI", "微软雅黑",
        "SimSun", "NSimSun", "宋体", "新宋体",
        "SimHei", "黑体",
        "FangSong", "FangSong_GB2312", "仿宋", "仿宋_GB2312",
        "KaiTi", "KaiTi_GB2312", "楷体", "楷体_GB2312",
        "DengXian", "等线",
        "Arial Unicode MS", "Malgun Gothic", "MS Gothic", "Yu Gothic", "PMingLiU", "MingLiU"
    };

    private static readonly string[] CjkOnlyShxKeywords =
    {
        "gbcbig", "hztxt", "hzfs", "tssdchn", "chineset", "bigfont", "extfont", "whgtxt", "whgdtxt", "dayuxp"
    };

    private static readonly string[] SingleByteAsciiShxNames =
    {
        "txt", "simplex", "romans", "romand", "romanc", "romant", "italic", "italicc", "italict",
        "monotxt", "complex", "scriptc", "scripts", "gothice", "gothicg", "gothici", "tssdeng"
    };

    /// <summary>
    /// 检测实体或单元格文本中是否仍存在未翻译的源语言残留。
    /// </summary>
    public static bool HasResidualSourceLanguage(
        string? rawContent,
        bool isMText,
        string? sourceLanguage,
        string? targetLanguage,
        string? outputMode = null,
        bool skipNonTranslatableCodes = true,
        string? protectedKeywords = null,
        string? ownerBlockName = null)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return false;
        }

        if (CadTextFilter.MatchesProtectedKeywords(rawContent!, ownerBlockName, protectedKeywords))
        {
            return false;
        }

        var src = (sourceLanguage ?? "zh").Trim().ToLowerInvariant();
        var dst = (targetLanguage ?? "en").Trim().ToLowerInvariant();
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stripped = MTextFormatProtector.StripForAnalysis(rawContent!, isMText);
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return false;
        }

        var normalizedMode = TranslationOutputModes.Normalize(outputMode);
        var isInEntityBilingual = normalizedMode is TranslationOutputModes.BilingualNewLine or TranslationOutputModes.BilingualInline;

        // 源语言为中文（例如中译英、中译俄）
        if (src == "zh")
        {
            if (!CadTextFilter.ContainsCjk(stripped))
            {
                return false;
            }

            if (!isInEntityBilingual)
            {
                return true;
            }

            // 同实体双语模式下，若已同时包含目标语言字符则视为已双语输出，仅当缺失目标语言时判为漏译
            return dst switch
            {
                "ru" => !CadTextFilter.ContainsCyrillic(stripped),
                _ => !LatinWordCheckRegex.IsMatch(stripped)
            };
        }

        // 源语言为俄文（例如俄译中、俄译英）
        if (src == "ru")
        {
            if (!CadTextFilter.ContainsCyrillic(stripped))
            {
                return false;
            }

            if (!isInEntityBilingual)
            {
                return true;
            }

            return dst switch
            {
                "zh" => !CadTextFilter.ContainsCjk(stripped),
                _ => !LatinWordCheckRegex.IsMatch(stripped)
            };
        }

        // 源语言为英文（例如外图汉化 en -> zh，或 en -> ru）
        if (src == "en")
        {
            var lines = stripped.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                // 若该行已经包含目标语言（如“配电盘 (DB)”、“消防控制室 (FCC)”），不误报为漏译
                var lineHasTarget = dst switch
                {
                    "zh" => CadTextFilter.ContainsCjk(line),
                    "ru" => CadTextFilter.ContainsCyrillic(line),
                    _ => false
                };

                if (lineHasTarget)
                {
                    continue;
                }

                if (CadTextFilter.NeedsTranslation(line, isMText: false, "en", skipNonTranslatableCodes))
                {
                    return true;
                }
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// 诊断单个文字样式在当前字符集分布下是否存在显示为“???”问号乱码的风险。
    /// 返回 null 表示该样式安全无乱码隐患。
    /// </summary>
    public static QaFontRiskAnalysis? AnalyzeFontStyleRisk(
        string? fileName,
        string? bigFontFileName,
        string? typeFace,
        bool sampleHasCjk,
        bool sampleHasCyrillic,
        bool primaryFontMissingOnDisk = false,
        bool bigFontMissingOnDisk = false)
    {
        var cleanFile = (fileName ?? string.Empty).Trim();
        var cleanBig = (bigFontFileName ?? string.Empty).Trim();
        var cleanTypeFace = (typeFace ?? string.Empty).Trim();
        var hasTrueType = !string.IsNullOrWhiteSpace(cleanTypeFace) ||
                          cleanFile.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                          cleanFile.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) ||
                          cleanFile.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);

        // 风险 1：引用该样式的文字包含汉字，但使用的是单字节 SHX 且未配置大字体
        if (sampleHasCjk)
        {
            if (!hasTrueType && string.IsNullOrWhiteSpace(cleanBig))
            {
                var displayShx = string.IsNullOrWhiteSpace(cleanFile) ? "txt.shx (默认)" : cleanFile;
                return new QaFontRiskAnalysis(
                    "cjk-singlebyte-shx",
                    "高危",
                    $"文字含中文汉字，但样式使用单字节字体 [{displayShx}] 且未配置大字体（BigFont），汉字将显示为 ??? 问号。",
                    "Microsoft YaHei");
            }

            if (!hasTrueType && bigFontMissingOnDisk)
            {
                return new QaFontRiskAnalysis(
                    "missing-bigfont",
                    "高危",
                    $"文字含中文汉字，但关联大字体 [{cleanBig}] 在本机缺失，打开或打印时将出现 ??? 问号或字体丢失替换。",
                    "Microsoft YaHei");
            }

            if (hasTrueType && !string.IsNullOrWhiteSpace(cleanTypeFace) &&
                !IsLikelyCjkCapableTrueType(cleanTypeFace) &&
                (cleanTypeFace.Equals("RomanS", StringComparison.OrdinalIgnoreCase) ||
                 cleanTypeFace.Equals("Txt", StringComparison.OrdinalIgnoreCase) ||
                 cleanTypeFace.Equals("Simplex", StringComparison.OrdinalIgnoreCase)))
            {
                return new QaFontRiskAnalysis(
                    "cjk-proxy-ttf",
                    "中危",
                    $"文字含中文汉字，但样式绑定西文单线代理字体 [{cleanTypeFace}]，跨机器打印易出现方块或问号。",
                    "Microsoft YaHei");
            }
        }

        // 风险 2：引用该样式的文字包含俄文西里尔字母，但使用了国产中文大字体或纯 ASCII 单字节 SHX
        if (sampleHasCyrillic && !hasTrueType)
        {
            var baseShxName = Path.GetFileNameWithoutExtension(cleanFile);
            var bigShxName = Path.GetFileNameWithoutExtension(cleanBig);
            var usesChineseBigFont = CjkOnlyShxKeywords.Any(k =>
                RuntimeCompatibility.Contains(bigShxName, k, StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(baseShxName, k, StringComparison.OrdinalIgnoreCase));
            var usesAsciiOnlyShx = string.IsNullOrWhiteSpace(baseShxName) ||
                                   SingleByteAsciiShxNames.Any(k => string.Equals(baseShxName, k, StringComparison.OrdinalIgnoreCase));

            if (usesChineseBigFont || usesAsciiOnlyShx)
            {
                var desc = !string.IsNullOrWhiteSpace(cleanBig) ? $"{cleanFile} + {cleanBig}" : (string.IsNullOrWhiteSpace(cleanFile) ? "txt.shx" : cleanFile);
                return new QaFontRiskAnalysis(
                    "cyrillic-shx-mismatch",
                    "高危",
                    $"文字含俄文（西里尔字母），但样式使用 [{desc}]，在非俄文版 AutoCAD 或导图审阅时极易变成 ??? 问号。",
                     sampleHasCjk ? "Microsoft YaHei" : "Arial");
            }
        }

        // 风险 3：主字体或大字体文件在本机 AutoCAD 搜索路径中缺失
        if (!hasTrueType && (primaryFontMissingOnDisk || bigFontMissingOnDisk))
        {
            var missingDesc = primaryFontMissingOnDisk && bigFontMissingOnDisk
                ? $"{cleanFile}, {cleanBig}"
                : primaryFontMissingOnDisk ? cleanFile : cleanBig;
            return new QaFontRiskAnalysis(
                "missing-shx-file",
                "中危",
                $"样式指定的 SHX 字体文件 [{missingDesc}] 在本机未找到，发图或打印存在字体替换变形风险。",
                sampleHasCjk ? "Microsoft YaHei" : "Arial");
        }

        return null;
    }

    private static bool IsLikelyCjkCapableTrueType(string typeFace)
    {
        if (CjkCapableTypeFaces.Contains(typeFace))
        {
            return true;
        }

        return CadTextFilter.ContainsCjk(typeFace);
    }
}
