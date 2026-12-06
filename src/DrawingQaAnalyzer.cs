using System.Text.RegularExpressions;

namespace CadTranslate;

public sealed record QaFontRiskAnalysis(
    string RiskCode,
    string Severity,
    string Reason,
    string RecommendedTypeFace);

public sealed record QaTextBox2D(
    string Handle,
    string SpaceKey,
    string SpaceLabel,
    string? LayoutName,
    string Layer,
    string ObjectType,
    string DisplayPreview,
    double MinX,
    double MinY,
    double MaxX,
    double MaxY,
    double TextHeight,
    bool IsMText,
    double CurrentWidthFactor);

public sealed record QaOverlapFinding(
    string PrimaryHandle,
    string CollidingHandle,
    string SpaceLabel,
    string? LayoutName,
    string Layer,
    string ObjectType,
    string PrimaryPreview,
    string CollidingPreview,
    double OverlapRatio,
    string Severity,
    string Suggestion)
{
    public string OverlapPercentText => $"{Math.Round(OverlapRatio * 100):0}%";
}

/// <summary>
/// 出图质检纯规则分析器（零 AutoCAD 依赖，支持独立单元测试）：
/// 1. 漏译残留源语言检测（兼容单语替换、双语分图层与同实体双语对照模式，排除 mm/DN150/C30/kPa 等工程单位误判）；
/// 2. 文字样式 SHX / 大字体 / 西里尔字符集 / 缺失字体导致“???”问号乱码风险诊断与安全字体推荐；
/// 3. 基于二维空间哈希网格的文字压盖与重叠碰撞检测（O(N) 扫描数千图元）。
/// </summary>
public static class DrawingQaAnalyzer
{
    private static readonly Regex LatinWordCheckRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);

    /// <summary>
    /// 常见工程单位、材料/钢筋牌号、管径代号与标准缩写：
    /// 在同实体双语模式检测“是否已有英文译文”时，这些记号本身不算已翻译出的英文自然语言。
    /// </summary>
    private static readonly HashSet<string> NonTranslationEngineeringTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "cm", "dm", "km", "mg", "kg", "kn", "kpa", "mpa", "gpa", "pa",
        "hz", "khz", "mhz", "kv", "mv", "ma", "kw", "mw", "kva", "kvar", "kwh", "db", "lx", "lm",
        "dn", "pn", "de", "od", "id", "thk", "rc", "ac", "dc", "ip", "ex", "el", "fl", "gl", "cl", "rl",
        "hrb", "hpb", "rrb", "crb", "q235", "q355", "pvc", "upvc", "cpvc", "hdpe", "ldpe", "ppr", "pex", "pe", "abs", "frp", "grp", "ss",
        "cad", "bim", "dwg", "dxf", "pdf", "shx", "ttf", "gb", "iso", "bs", "en", "din", "astm", "aci", "aisc", "asce", "ashrae", "nfpa", "iec", "ieee", "gost", "snip",
        "typ", "min", "max", "ref", "eq", "no", "nc", "ok"
    };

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
            var hasCjk = CadTextFilter.ContainsCjk(stripped);
            var hasResidualTssd = RebarNotationConverter.ContainsResidualTssdRebarCode(rawContent);
            if (!hasCjk && !hasResidualTssd)
            {
                return false;
            }

            if (!isInEntityBilingual)
            {
                return true;
            }

            // 同实体双语模式下，若已同时包含目标语言字符或已转换的通用 %%c 配筋表达则视为已双语输出，仅当缺失目标语言时判为漏译
            if (!hasCjk && hasResidualTssd)
            {
                return !RuntimeCompatibility.Contains(rawContent!, "%%c", StringComparison.OrdinalIgnoreCase);
            }

            return dst switch
            {
                "ru" => !CadTextFilter.ContainsCyrillic(stripped),
                _ => !ContainsMeaningfulEnglishWord(stripped)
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
                _ => !ContainsMeaningfulEnglishWord(stripped)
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

    /// <summary>
    /// 检测同一空间内文字包围盒之间的相互压盖/重叠碰撞（零 AutoCAD 依赖，采用二维空间哈希网格 O(N) 加速）。
    /// </summary>
    public static List<QaOverlapFinding> DetectTextOverlaps(
        IReadOnlyList<QaTextBox2D> boxes,
        double minOverlapRatio = 0.14)
    {
        var findings = new List<QaOverlapFinding>();
        if (boxes is null || boxes.Count < 2)
        {
            return findings;
        }

        var ratioThreshold = Math.Max(0.05, Math.Min(0.95, minOverlapRatio));

        foreach (var spaceGroup in boxes.GroupBy(b => b.SpaceKey, StringComparer.OrdinalIgnoreCase))
        {
            var items = spaceGroup
                .Where(b => b.MaxX > b.MinX + 1e-4 && b.MaxY > b.MinY + 1e-4)
                .ToList();
            if (items.Count < 2) continue;

            // 估算网格桶大小（约 8 倍中位文字高度）
            var heights = items.Select(b => Math.Max(0.01, b.TextHeight > 0.001 ? b.TextHeight : (b.MaxY - b.MinY)))
                .OrderBy(v => v)
                .ToArray();
            var medianH = heights[heights.Length / 2];
            var cellSize = Math.Max(0.5, medianH * 8.0);

            var grid = new Dictionary<long, List<int>>();
            var oversizedIndices = new List<int>();

            for (var i = 0; i < items.Count; i++)
            {
                var b = items[i];
                var gx0 = (int)Math.Floor(b.MinX / cellSize);
                var gx1 = (int)Math.Floor(b.MaxX / cellSize);
                var gy0 = (int)Math.Floor(b.MinY / cellSize);
                var gy1 = (int)Math.Floor(b.MaxY / cellSize);

                if ((long)(gx1 - gx0 + 1) * (gy1 - gy0 + 1) > 128)
                {
                    oversizedIndices.Add(i);
                    continue;
                }

                for (var gx = gx0; gx <= gx1; gx++)
                {
                    for (var gy = gy0; gy <= gy1; gy++)
                    {
                        var key = (((long)gx) << 32) ^ (uint)gy;
                        if (!grid.TryGetValue(key, out var bucket))
                        {
                            bucket = new List<int>(4);
                            grid[key] = bucket;
                        }
                        bucket.Add(i);
                    }
                }
            }

            var seenPairs = new HashSet<long>();
            var candidates = new HashSet<int>();

            for (var i = 0; i < items.Count; i++)
            {
                var a = items[i];
                candidates.Clear();

                var gx0 = (int)Math.Floor(a.MinX / cellSize);
                var gx1 = (int)Math.Floor(a.MaxX / cellSize);
                var gy0 = (int)Math.Floor(a.MinY / cellSize);
                var gy1 = (int)Math.Floor(a.MaxY / cellSize);

                if ((long)(gx1 - gx0 + 1) * (gy1 - gy0 + 1) <= 128)
                {
                    for (var gx = gx0; gx <= gx1; gx++)
                    {
                        for (var gy = gy0; gy <= gy1; gy++)
                        {
                            var key = (((long)gx) << 32) ^ (uint)gy;
                            if (grid.TryGetValue(key, out var bucket))
                            {
                                foreach (var idx in bucket) candidates.Add(idx);
                            }
                        }
                    }
                }
                else
                {
                    for (var idx = 0; idx < items.Count; idx++) candidates.Add(idx);
                }

                foreach (var ovIdx in oversizedIndices) candidates.Add(ovIdx);

                foreach (var j in candidates)
                {
                    if (j <= i) continue;
                    var pairKey = (((long)i) << 32) | (uint)j;
                    if (!seenPairs.Add(pairKey)) continue;

                    var b = items[j];
                    if (string.Equals(a.Handle, b.Handle, StringComparison.OrdinalIgnoreCase)) continue;

                    var interW = Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX);
                    var interH = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
                    if (interW <= 0 || interH <= 0) continue;

                    var minRefH = Math.Max(0.01, Math.Min(
                        a.TextHeight > 0.001 ? a.TextHeight : (a.MaxY - a.MinY),
                        b.TextHeight > 0.001 ? b.TextHeight : (b.MaxY - b.MinY)));

                    // 排除仅边线轻微擦碰的正常紧密排布（要求双向侵入深度均超过 15% 字高）
                    if (interW < minRefH * 0.15 || interH < minRefH * 0.15) continue;

                    var areaA = (a.MaxX - a.MinX) * (a.MaxY - a.MinY);
                    var areaB = (b.MaxX - b.MinX) * (b.MaxY - b.MinY);
                    var smallerArea = Math.Min(areaA, areaB);
                    if (smallerArea <= 1e-6) continue;

                    var overlapRatio = (interW * interH) / smallerArea;
                    if (overlapRatio < ratioThreshold) continue;

                    // 以宽度更大/更可能因译文变长溢出的一方作为主调整对象
                    var primary = (a.MaxX - a.MinX) >= (b.MaxX - b.MinX) ? a : b;
                    var other = ReferenceEquals(primary, a) ? b : a;
                    var severity = overlapRatio >= 0.35 ? "严重压盖" : "轻度重叠";
                    var suggestion = !primary.IsMText && primary.CurrentWidthFactor > 0.56
                        ? "建议一键缩窄单行宽度因子（WidthFactor）避让"
                        : primary.IsMText
                            ? "建议缩小多行字高或收缩排布宽度自动换行避让"
                            : "建议微调字高或拖动位置避让";

                    findings.Add(new QaOverlapFinding(
                        primary.Handle,
                        other.Handle,
                        primary.SpaceLabel,
                        primary.LayoutName,
                        primary.Layer,
                        primary.ObjectType,
                        primary.DisplayPreview,
                        other.DisplayPreview,
                        Math.Min(1.0, overlapRatio),
                        severity,
                        suggestion));
                }
            }
        }

        return findings
            .OrderByDescending(f => f.OverlapRatio)
            .ThenBy(f => f.SpaceLabel, StringComparer.Ordinal)
            .ToList();
    }

    private static bool ContainsMeaningfulEnglishWord(string text)
    {
        foreach (Match m in LatinWordCheckRegex.Matches(text))
        {
            var token = m.Value;
            if (NonTranslationEngineeringTokens.Contains(token))
            {
                continue;
            }

            // 若紧跟数字组成纯编号/标号（如 C30、B12、K100），跳过
            var endIdx = m.Index + m.Length;
            if (token.Length <= 3 && endIdx < text.Length && char.IsDigit(text[endIdx]))
            {
                continue;
            }

            return true;
        }
        return false;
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
