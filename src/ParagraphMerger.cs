using System.Text;
using System.Text.RegularExpressions;

namespace CadTranslate;

/// <summary>
/// 工程文字语义段落重建与定宽多行（MText）排版分析器（V0.8.2）：
/// 1. 将框选的同一栏/同一段落内拆散的多行 DBText 或同行碎片重组为完整连贯的语义段落列表，
///    消除“逐行/逐字割裂翻译”的问题；
/// 2. 区分编号条文/独立标题（独立逻辑段）与被硬回车截断的同一长句（无缝拼接为完整整句送译），
///    并向翻译器暴露结构化 LogicalParagraphs（无需用 [[CAD_FMT_xxxx]] 包裹 \P，大幅提速且兼容思考模型）；
/// 3. 精确计算原段落的物理总宽度、中位正文基准字高、左上/顶部居中定位点与行距倍率，供定宽 MText 重排使用。
/// </summary>
public static class ParagraphMerger
{
    private static readonly Regex ListOrHeadingStartRegex = new(
        @"^(?:" +
        @"\d{1,3}(?:\.\d{1,2})*\s*[\.、\)）\]]|" +
        @"[\(（\[]\s*\d{1,3}\s*[\)）\]]|" +
        @"[一二三四五六七八九十百]+[、\.]|" +
        @"[\(（][一二三四五六七八九十]+[\)）]|" +
        @"第[一二三四五六七八九十百\d]+[条款项节章]|" +
        @"[①②③④⑤⑥⑦⑧⑨⑩⑪⑫⑬⑭⑮⑯⑰⑱⑲⑳]|" +
        @"[a-zA-Z]\s*[\.\)）]\s+|" +
        @"[•·●◆▪★※\-—–]\s*|" +
        @"(?:注|附注|说明|备注|设计说明|总说明|施工说明|构造要求|材料要求|Notes?|Remarks?|General\s+Notes?)\s*[:：]?" +
        @")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly char[] StrongParagraphEndChars = { '。', '；', ';', '：', ':', '！', '!', '？', '?' };

    public static MergedParagraphBlock<T>? TryBuildMergedBlock<T>(
        IReadOnlyList<T> clusterItems,
        Func<T, TextSpatialInfo> selector,
        TranslationMode mode,
        bool mergeBrokenLinesInNormalMode = true)
    {
        if (clusterItems.Count == 0)
        {
            return null;
        }

        var firstInfo = selector(clusterItems[0]);
        var referenceRotation = firstInfo.Rotation;
        var nodes = clusterItems
            .Select(item => ProjectNode(item, selector(item), referenceRotation))
            .ToList();

        // 仅对纯文字实体（DBText / MText）做 MText 合并；多重引线、块属性、标注附注保留独立实体。
        var allPlain = nodes.All(n => n.Info.ObjectType is "DBText" or "MText");
        if (!allPlain)
        {
            return null;
        }

        var allDbText = nodes.All(n => n.Info.ObjectType == "DBText");
        var bodyHeight = ComputeMedianPositive(nodes.Select(n => n.Info.TextHeight));
        if (bodyHeight < 0.001) bodyHeight = Math.Max(0.001, nodes.Average(n => Math.Max(0.001, n.Info.TextHeight)));

        // 取消硬编码 1.0mm 下限，兼容米制图纸（h=0.25m）
        var rowTolerance = Math.Max(1e-4, bodyHeight * 0.65);
        var rows = GroupIntoVisualRows(nodes, rowTolerance);

        // 防御：同一视觉行内出现大于 4 倍字高的空白，说明是并排的两组无关文字（如双栏），不做整段合并
        if (rows.Any(r => MaxInternalGap(r) > bodyHeight * 4.0))
        {
            return null;
        }

        if (mode == TranslationMode.DesignNote)
        {
            // 设计说明模式：
            // - 任意 >= 2 个文字实体（多行 DBText 或 标题+正文 或 混合 MText/DBText）：始终整合为单个定宽 MText 段落块；
            // - 单个 DBText 且内容不是极短标签：也升级为定宽 MText，确保按原列宽自动换行不冲出图框。
            if (nodes.Count == 1)
            {
                var only = nodes[0];
                if (only.Info.IsMText)
                {
                    return null; // 单个 MText 直接在原对象上设定固定 Width 即可。
                }

                var visualWidth = CadTextFilter.EstimateVisualWidth(only.Info.SourceContent, isMText: false);
                if (visualWidth < 8.0)
                {
                    return null;
                }
            }
        }
        else
        {
            if (!mergeBrokenLinesInNormalMode || nodes.Count < 2 || !allDbText)
            {
                return null;
            }

            if (!ShouldMergeInNormalMode(rows, bodyHeight))
            {
                return null;
            }
        }

        return BuildMergedBlockCore(nodes, rows, bodyHeight);
    }

    public static string MergeLineTexts(IReadOnlyList<string> lines, IReadOnlyList<double>? rowGaps = null, double textHeight = 3.0)
    {
        var paragraphs = MergeLineTextsToParagraphs(lines, rowGaps, textHeight);
        return string.Join(@"\P", paragraphs);
    }

    public static IReadOnlyList<string> MergeLineTextsToParagraphs(IReadOnlyList<string> lines, IReadOnlyList<double>? rowGaps = null, double textHeight = 3.0)
    {
        if (lines.Count == 0)
        {
            return Array.Empty<string>();
        }

        var cleaned = lines
            .Select(x => (x ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .ToList();

        if (cleaned.Count == 0)
        {
            return Array.Empty<string>();
        }

        var medianGap = ComputeMedianPositive(rowGaps);
        var paragraphs = new List<string> { cleaned[0] };

        for (var i = 1; i < cleaned.Count; i++)
        {
            var prev = paragraphs[paragraphs.Count - 1];
            var curr = cleaned[i];
            var gap = rowGaps is not null && i - 1 < rowGaps.Count ? rowGaps[i - 1] : 0;

            if (StartsNewLogicalParagraph(prev, curr, gap, medianGap, textHeight, isIndented: false))
            {
                paragraphs.Add(curr);
            }
            else
            {
                paragraphs[paragraphs.Count - 1] = JoinContinuationText(prev, curr);
            }
        }

        return paragraphs;
    }

    private static bool ShouldMergeInNormalMode<T>(List<VisualRow<T>> rows, double textHeight)
    {
        // 同一行内被拆碎的紧邻片段（间距不超过 1.5 倍字高，例如“卫生”+“间”）
        var hasTightSameLineFragments = rows.Any(r =>
        {
            if (r.Nodes.Count < 2) return false;
            for (var i = 1; i < r.Nodes.Count; i++)
            {
                var hGap = r.Nodes[i].MinU - r.Nodes[i - 1].MaxU;
                if (hGap <= textHeight * 1.5)
                {
                    return true;
                }
            }
            return false;
        });

        if (rows.Count == 1)
        {
            return hasTightSameLineFragments;
        }

        var maxRowGap = 0.0;
        for (var i = 1; i < rows.Count; i++)
        {
            var gap = rows[i - 1].CenterV - rows[i].CenterV;
            if (gap > maxRowGap) maxRowGap = gap;
        }

        if (maxRowGap > textHeight * 2.55)
        {
            return false;
        }

        var minLeft = rows.Min(r => r.MinU);
        var maxLeft = rows.Max(r => r.MinU);
        var leftAligned = (maxLeft - minLeft) <= textHeight * 2.2;

        var minCenter = rows.Min(r => (r.MinU + r.MaxU) * 0.5);
        var maxCenter = rows.Max(r => (r.MinU + r.MaxU) * 0.5);
        var centerAligned = (maxCenter - minCenter) <= textHeight * 1.6;

        if (!leftAligned && !centerAligned)
        {
            return false;
        }

        if (hasTightSameLineFragments)
        {
            return true;
        }

        var rowTexts = rows.Select(BuildPlainRowText).ToList();
        var widestRow = rows.Max(r => r.MaxU - r.MinU);
        var hasBrokenSentence = false;
        var listLikeCount = 0;

        for (var i = 0; i < rowTexts.Count; i++)
        {
            var t = rowTexts[i];
            if (ListOrHeadingStartRegex.IsMatch(t))
            {
                listLikeCount++;
            }

            // 只有“写满一行后被折断”的长句才算断句：非末行、无句末标点、字数足够、且行宽接近最宽行。
            // 图面上的短标签（房间名、设备名）几乎都不带标点，必须排除，避免把相邻标签拼成一句。
            if (i < rowTexts.Count - 1 &&
                !EndsWithStrongPunctuation(t) &&
                CountContentCharacters(t) >= MinBrokenLineCharacters &&
                (rows[i].MaxU - rows[i].MinU) >= widestRow * 0.70)
            {
                hasBrokenSentence = true;
            }
        }

        return hasBrokenSentence || listLikeCount >= 2;
    }

    private const int MinBrokenLineCharacters = 8;

    private static int CountContentCharacters(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) count++;
        }
        return count;
    }

    private static double MaxInternalGap<T>(VisualRow<T> row)
    {
        var max = 0.0;
        for (var i = 1; i < row.Nodes.Count; i++)
        {
            var gap = row.Nodes[i].MinU - row.Nodes[i - 1].MaxU;
            if (gap > max) max = gap;
        }
        return max;
    }

    /// <summary>
    /// 返回实体在其阅读坐标系（按旋转角投影）下的包围盒；无实测包围盒时按插入点与字高估算。
    /// </summary>
    public static (double MinU, double MaxU, double MinV, double MaxV) GetLocalBounds(TextSpatialInfo info)
    {
        if (info.HasBounds && info.MaxU > info.MinU)
        {
            var maxV = info.MaxV > info.MinV ? info.MaxV : info.MinV + Math.Max(0.1, info.TextHeight);
            return (info.MinU, info.MaxU, info.MinV, maxV);
        }

        var cos = Math.Cos(info.Rotation);
        var sin = Math.Sin(info.Rotation);
        var u = (info.X * cos) + (info.Y * sin);
        var v = (-info.X * sin) + (info.Y * cos);
        var estimatedWidth = info.MeasuredWidth > 0
            ? info.MeasuredWidth
            : info.LayoutWidth > 0
                ? info.LayoutWidth
                : Math.Max(info.TextHeight, CadTextFilter.EstimateVisualWidth(info.SourceContent, info.IsMText) * info.TextHeight * 0.62 * Math.Max(0.4, info.WidthFactor));
        var estimatedHeight = info.MeasuredHeight > 0 ? info.MeasuredHeight : Math.Max(0.1, info.TextHeight);
        var minVFallback = info.IsMText ? v - estimatedHeight : v;
        var maxVFallback = info.IsMText ? v : v + estimatedHeight;
        return (u, u + estimatedWidth, minVFallback, maxVFallback);
    }

    /// <summary>
    /// 将实体包围盒精确投影到指定的统一参考旋转角（referenceRotation）坐标系中：
    /// 先以实体自身角度反旋回精确 WCS，再按统一 referenceRotation 投影，彻底消除大坐标（如测绘/总图）绕原点旋转漂移。
    /// </summary>
    public static (double MinU, double MaxU, double MinV, double MaxV) GetLocalBoundsInFrame(
        TextSpatialInfo info,
        double referenceRotation)
    {
        var (minU, maxU, minV, maxV) = GetLocalBounds(info);
        var delta = info.Rotation - referenceRotation;
        if (Math.Abs(delta) < 1e-9)
        {
            return (minU, maxU, minV, maxV);
        }

        var cos = Math.Cos(delta);
        var sin = Math.Sin(delta);
        var u1 = minU * cos - minV * sin;
        var v1 = minU * sin + minV * cos;
        var u2 = maxU * cos - minV * sin;
        var v2 = maxU * sin + minV * cos;
        var u3 = minU * cos - maxV * sin;
        var v3 = minU * sin + maxV * cos;
        var u4 = maxU * cos - maxV * sin;
        var v4 = maxU * sin + maxV * cos;

        return (
            Math.Min(Math.Min(u1, u2), Math.Min(u3, u4)),
            Math.Max(Math.Max(u1, u2), Math.Max(u3, u4)),
            Math.Min(Math.Min(v1, v2), Math.Min(v3, v4)),
            Math.Max(Math.Max(v1, v2), Math.Max(v3, v4)));
    }

    private static MergedParagraphBlock<T> BuildMergedBlockCore<T>(
        List<Projected<T>> allNodes,
        List<VisualRow<T>> rows,
        double bodyHeight)
    {
        var minU = allNodes.Min(n => n.MinU);
        var maxU = allNodes.Max(n => n.MaxU);
        var minV = allNodes.Min(n => n.MinV);
        var maxV = allNodes.Max(n => n.MaxV);

        var rawColumnWidth = Math.Max(0.1, maxU - minU);
        var blockHeight = Math.Max(bodyHeight, maxV - minV);

        // 锁定整体段落总宽度：与原所选多行文字的最宽外包轮廓一致（留 2% 容差避免末词误断）
        var minSafeColumnWidth = Math.Max(bodyHeight * 6.0, rawColumnWidth);
        var columnWidth = Math.Max(minSafeColumnWidth, rawColumnWidth * 1.02);

        var leftSpread = rows.Count > 1 ? rows.Max(r => r.MinU) - rows.Min(r => r.MinU) : 0;
        var centerSpread = rows.Count > 1
            ? rows.Max(r => (r.MinU + r.MaxU) * 0.5) - rows.Min(r => (r.MinU + r.MaxU) * 0.5)
            : 0;
        var anyCenteredFlag = allNodes.All(n => n.Info.IsCentered);
        var useCenterAlignment = anyCenteredFlag ||
                                 (rows.Count >= 2 && centerSpread < bodyHeight * 0.9 && leftSpread > centerSpread * 1.8 && leftSpread > bodyHeight * 1.2);

        var rowGaps = new List<double>();
        for (var i = 1; i < rows.Count; i++)
        {
            var pitch = rows[i - 1].CenterV - rows[i].CenterV;
            if (pitch > bodyHeight * 0.5)
            {
                rowGaps.Add(pitch);
            }
        }

        var medianPitch = ComputeMedianPositive(rowGaps);
        var lineSpacingFactor = medianPitch > 0
            ? Math.Max(0.85, Math.Min(1.85, medianPitch / (bodyHeight * 1.6667)))
            : 1.0;

        // 逐行合并为结构化逻辑段列表（段内被硬断行的句子无缝拼接，逻辑段之间独立成项）
        var rowMTextStrings = rows.Select(BuildMTextRowString).ToList();
        var rowPlainStrings = rows.Select(BuildPlainRowText).ToList();
        var rowHeights = rows.Select(r => r.Nodes.Average(n => Math.Max(0.1, n.Info.TextHeight))).ToList();

        var mergedParagraphs = new List<string> { rowMTextStrings[0] };
        var paragraphRelativeHeights = new List<double> { rowHeights[0] / bodyHeight };
        var prevPlain = rowPlainStrings[0];

        for (var i = 1; i < rows.Count; i++)
        {
            var currMText = rowMTextStrings[i];
            var currPlain = rowPlainStrings[i];
            var gap = rows[i - 1].CenterV - rows[i].CenterV;
            var isIndented = !useCenterAlignment && (rows[i].MinU - minU) >= bodyHeight * 1.4;
            var heightJump = Math.Abs(rowHeights[i] - rowHeights[i - 1]) / Math.Max(rowHeights[i], rowHeights[i - 1]) > 0.15;

            if (heightJump || StartsNewLogicalParagraph(prevPlain, currPlain, gap, medianPitch, bodyHeight, isIndented))
            {
                mergedParagraphs.Add(currMText);
                paragraphRelativeHeights.Add(rowHeights[i] / bodyHeight);
            }
            else
            {
                mergedParagraphs[mergedParagraphs.Count - 1] = JoinContinuationText(
                    mergedParagraphs[mergedParagraphs.Count - 1],
                    currMText);
            }

            prevPlain = currPlain;
        }

        // 若单段本身是带有 \P 的原有 MText，仅在花括号深度 0 处切分，避免把 {\C1;第一行\P第二行} 切成非法未闭合分组
        var flattenedParagraphs = new List<string>();
        var flattenedRelHeights = new List<double>();
        for (var i = 0; i < mergedParagraphs.Count; i++)
        {
            var relH = paragraphRelativeHeights[i];
            var parts = SplitTopLevelParagraphBreaks(mergedParagraphs[i]);
            foreach (var part in parts)
            {
                if (!string.IsNullOrWhiteSpace(part))
                {
                    flattenedParagraphs.Add(part.Trim());
                    flattenedRelHeights.Add(relH);
                }
            }
        }

        if (flattenedParagraphs.Count == 0)
        {
            flattenedParagraphs.Add(string.Join(" ", rowMTextStrings));
            flattenedRelHeights.Add(1.0);
        }

        var mergedRawMText = string.Join(@"\P", flattenedParagraphs);
        var anchorU = useCenterAlignment ? (minU + maxU) * 0.5 : minU;
        var anchorV = maxV;

        var orderedNodes = rows.SelectMany(r => r.Nodes).ToList();
        var orderedItems = orderedNodes.Select(n => n.Item).ToList();
        // 选取最接近中位正文高度的实体索引作为样式/字高锚点，避免首行大字标题放大全部正文
        var bodyAnchorIndex = 0;
        var bestDiff = double.PositiveInfinity;
        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var diff = Math.Abs(orderedNodes[i].Info.TextHeight - bodyHeight);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bodyAnchorIndex = i;
            }
        }

        var rotation = allNodes[0].Info.Rotation;

        return new MergedParagraphBlock<T>(
            orderedItems,
            flattenedParagraphs,
            flattenedRelHeights,
            mergedRawMText,
            columnWidth,
            blockHeight,
            anchorU,
            anchorV,
            useCenterAlignment,
            lineSpacingFactor,
            rows.Count,
            rotation,
            bodyAnchorIndex);
    }

    private static bool StartsNewLogicalParagraph(
        string previousPlain,
        string currentPlain,
        double verticalGap,
        double medianGap,
        double textHeight,
        bool isIndented)
    {
        if (string.IsNullOrWhiteSpace(previousPlain) || string.IsNullOrWhiteSpace(currentPlain))
        {
            return true;
        }

        if (ListOrHeadingStartRegex.IsMatch(currentPlain))
        {
            return true;
        }

        if (EndsWithStrongPunctuation(previousPlain))
        {
            return true;
        }

        var trimmedPrev = previousPlain.TrimEnd();
        if (trimmedPrev.EndsWith(".", StringComparison.Ordinal) &&
            (isIndented || (currentPlain.Length > 0 && char.IsUpper(currentPlain[0]))))
        {
            return true;
        }

        if (medianGap > 0 && verticalGap > medianGap * 1.45 && verticalGap > textHeight * 2.1)
        {
            return true;
        }

        if (isIndented)
        {
            return true;
        }

        return false;
    }

    private static bool EndsWithStrongPunctuation(string text)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0) return false;
        var last = trimmed[trimmed.Length - 1];
        return Array.IndexOf(StrongParagraphEndChars, last) >= 0;
    }

    private static string JoinContinuationText(string left, string right)
    {
        var a = left.TrimEnd();
        var b = right.TrimStart();
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;

        var lastChar = a[a.Length - 1];
        var firstChar = b[0];

        if (IsCjkOrFullWidth(lastChar) || IsCjkOrFullWidth(firstChar))
        {
            return a + b;
        }

        if (lastChar == '-')
        {
            return a + b;
        }

        return a + " " + b;
    }

    private static bool IsCjkOrFullWidth(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') ||
        (ch >= '\u3400' && ch <= '\u4DBF') ||
        (ch >= '\u3000' && ch <= '\u303F') ||
        (ch >= '\uFF00' && ch <= '\uFFEF');

    private static string BuildPlainRowText<T>(VisualRow<T> row)
    {
        var current = string.Empty;
        foreach (var node in row.Nodes)
        {
            var part = MTextFormatProtector.StripForAnalysis(node.Info.SourceContent, node.Info.IsMText);
            if (string.IsNullOrWhiteSpace(part)) continue;
            current = current.Length == 0 ? part : JoinContinuationText(current, part);
        }
        return current.Trim();
    }

    private static string BuildMTextRowString<T>(VisualRow<T> row)
    {
        var current = string.Empty;
        foreach (var node in row.Nodes)
        {
            var piece = node.Info.IsMText
                ? node.Info.SourceContent.Trim()
                : MTextFormatProtector.EscapePlainTextForMText(node.Info.SourceContent.Trim());
            if (string.IsNullOrWhiteSpace(piece)) continue;
            current = current.Length == 0 ? piece : JoinContinuationText(current, piece);
        }
        return current;
    }

    private static List<VisualRow<T>> GroupIntoVisualRows<T>(List<Projected<T>> nodes, double rowTolerance)
    {
        var sorted = nodes.OrderByDescending(n => n.CenterV).ThenBy(n => n.MinU).ToList();
        var groups = new List<List<Projected<T>>>();

        foreach (var node in sorted)
        {
            var matched = groups.FirstOrDefault(g => Math.Abs(g[0].CenterV - node.CenterV) <= rowTolerance);
            if (matched is not null)
            {
                matched.Add(node);
            }
            else
            {
                groups.Add(new List<Projected<T>> { node });
            }
        }

        var result = new List<VisualRow<T>>(groups.Count);
        foreach (var g in groups)
        {
            g.Sort((a, b) => a.MinU.CompareTo(b.MinU));
            result.Add(new VisualRow<T>(
                g,
                g.Min(x => x.MinU),
                g.Max(x => x.MaxU),
                g.Min(x => x.MinV),
                g.Max(x => x.MaxV),
                g.Average(x => x.CenterV)));
        }

        return result;
    }

    private static Projected<T> ProjectNode<T>(T item, TextSpatialInfo info, double referenceRotation)
    {
        var (minU, maxU, minV, maxV) = GetLocalBoundsInFrame(info, referenceRotation);
        return new Projected<T>(item, info, minU, maxU, minV, maxV, (minV + maxV) * 0.5);
    }

    internal static List<string> SplitTopLevelParagraphBreaks(string mtext)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(mtext)) return result;

        var depth = 0;
        var segmentStart = 0;
        for (var i = 0; i < mtext.Length; i++)
        {
            var ch = mtext[i];
            if (ch == '\\' && i + 1 < mtext.Length)
            {
                var next = mtext[i + 1];
                if (next == 'P' && depth == 0)
                {
                    result.Add(mtext.Substring(segmentStart, i - segmentStart));
                    segmentStart = i + 2;
                    i++;
                    continue;
                }
                i++; // 跳过转义字符 \\、\{、\} 及控制码首字母
                continue;
            }

            if (ch == '{') depth++;
            else if (ch == '}' && depth > 0) depth--;
        }

        if (segmentStart <= mtext.Length)
        {
            result.Add(mtext.Substring(segmentStart));
        }
        return result;
    }

    private static double ComputeMedianPositive(IEnumerable<double>? values)
    {
        if (values is null) return 0;
        var positive = values.Where(g => g > 0).OrderBy(g => g).ToList();
        if (positive.Count == 0) return 0;
        return positive[positive.Count / 2];
    }

    private sealed record Projected<T>(T Item, TextSpatialInfo Info, double MinU, double MaxU, double MinV, double MaxV, double CenterV);
    private sealed record VisualRow<T>(List<Projected<T>> Nodes, double MinU, double MaxU, double MinV, double MaxV, double CenterV);
}

public sealed record MergedParagraphBlock<T>(
    IReadOnlyList<T> Items,
    IReadOnlyList<string> LogicalParagraphs,
    IReadOnlyList<double> ParagraphRelativeHeights,
    string MergedRawMText,
    double ColumnWidth,
    double BlockHeight,
    double AnchorU,
    double AnchorV,
    bool UseCenterAlignment,
    double LineSpacingFactor,
    int VisualRowCount,
    double Rotation,
    int BodyAnchorIndex = 0);
