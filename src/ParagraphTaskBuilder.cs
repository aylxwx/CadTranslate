namespace CadTranslate;

/// <summary>
/// 将框选的独立文字实体按图面阅读顺序、旋转坐标系与水平列距聚合为段落/栏目。
/// V0.8.3：
/// - 同行碎片仅在间距不超过约 2.5~3 倍字高时才视为同一行（防止双栏说明同基线被拼接）；
/// - 非同行候选必须与当前栏在水平方向重叠或仅有小幅缩进；
/// - 聚类完成后再做栏检测：若各行的水平覆盖区间之间存在贯通的空白栏沟，则按栏拆分（跨栏大标题单独成簇）。
/// </summary>
public sealed class ParagraphTaskBuilder
{
    private const int MaxSourceCharactersPerRequest = 2000;
    private const int MaxParagraphContextCharacters = 3200;

    public IReadOnlyList<SpatialCluster<T>> BuildClusters<T>(
        IReadOnlyList<T> items,
        Func<T, TextSpatialInfo> selector,
        TranslationMode mode = TranslationMode.NormalText)
    {
        var projected = items
            .Select(item =>
            {
                var info = selector(item);
                var (minU, maxU, minV, maxV) = ParagraphMerger.GetLocalBounds(info);
                return new ProjectedNode<T>(item, info, minU, minV, maxV, Math.Max(0.01, maxU - minU));
            })
            .OrderByDescending(x => x.V)
            .ThenBy(x => x.U)
            .ToList();

        var clusters = new List<SpatialCluster<T>>();
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        var ordinal = 1;

        foreach (var seed in projected)
        {
            if (!consumed.Add(seed.Info.Handle))
            {
                continue;
            }

            // 以 seed.Info.Rotation 为本簇统一参考坐标系，彻底消除大坐标图纸（如测绘/总图）绕原点旋转导致的漂移
            var refRot = seed.Info.Rotation;
            var seedInRef = ReprojectNode(seed, refRot);
            var paragraph = new List<ProjectedNode<T>> { seedInRef };
            var anchor = seed.Info;
            var h = Math.Max(0.001, anchor.TextHeight);
            // 取消硬编码毫米下限（1.5），兼容米制图纸（如 h=0.25m）与紧密行距
            var lineTolerance = Math.Max(1e-4, h * 0.65);
            // 设计说明模式容忍 1~2 个段间空行；普通模式保持紧凑
            var paragraphGap = mode == TranslationMode.DesignNote
                ? Math.Max(lineTolerance * 4.0, h * 6.0)
                : Math.Max(lineTolerance * 2.6, h * 4.5);
            var sameLineMaxGap = mode == TranslationMode.DesignNote ? h * 3.0 : h * 2.5;
            var stackedMaxGap = h * 1.5;

            // 完整追踪簇的 [clusterMinV, clusterMaxV]（包含多行 MText 底边 MinV），防止多行 MText 下方紧邻文字断链
            var clusterMinV = seedInRef.MinV;
            var clusterMaxV = seedInRef.V;
            var minU = seedInRef.U;
            var maxU = seedInRef.U + seedInRef.EstimatedWidth;

            var expanded = true;
            while (expanded)
            {
                expanded = false;
                foreach (var rawCandidate in projected)
                {
                    if (consumed.Contains(rawCandidate.Info.Handle) || !IsCompatible(anchor, rawCandidate.Info, mode))
                    {
                        continue;
                    }

                    var candidate = ReprojectNode(rawCandidate, refRot);

                    // 1. 完整垂直区间距检查（支持多行 MText 跨越多行高度）
                    var verticalGap = candidate.V < clusterMinV
                        ? clusterMinV - candidate.V
                        : candidate.MinV > clusterMaxV ? candidate.MinV - clusterMaxV : 0;
                    if (verticalGap > paragraphGap)
                    {
                        continue;
                    }

                    // 2. 水平间距检查：同行碎片只看与同行邻居的距离；非同行必须水平重叠或仅小幅缩进
                    var candidateStartU = candidate.U;
                    var candidateEndU = candidate.U + candidate.EstimatedWidth;
                    var sameLineNeighbors = paragraph.Where(x => Math.Abs(x.V - candidate.V) <= lineTolerance).ToList();

                    if (sameLineNeighbors.Count > 0)
                    {
                        var nearestGap = sameLineNeighbors.Min(x => HorizontalGap(x.U, x.U + x.EstimatedWidth, candidateStartU, candidateEndU));
                        if (nearestGap > sameLineMaxGap)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        var gapToBlock = HorizontalGap(minU, maxU, candidateStartU, candidateEndU);
                        if (gapToBlock > stackedMaxGap)
                        {
                            continue;
                        }
                    }

                    paragraph.Add(candidate);
                    consumed.Add(candidate.Info.Handle);
                    clusterMinV = Math.Min(clusterMinV, candidate.MinV);
                    clusterMaxV = Math.Max(clusterMaxV, candidate.V);
                    minU = Math.Min(minU, candidateStartU);
                    maxU = Math.Max(maxU, candidateEndU);
                    expanded = true;
                }
            }

            // 按本簇中位字高计算分栏与同行排序容差，避免大字标题拉大容差导致正文两行被压成一行
            var medianH = ComputeMedianHeight(paragraph, h);
            var orderLineTol = Math.Max(1e-4, medianH * 0.65);

            foreach (var column in SplitByColumns(paragraph, medianH))
            {
                var ordered = OrderByReadingLines(column, orderLineTol);
                var context = LimitContext(string.Join("\n", ordered.Select(x => x.Info.ProtectedText)));
                clusters.Add(new SpatialCluster<T>(
                    $"C{ordinal++:D4}",
                    ordered.Select(x => x.Item).ToList(),
                    context));
            }
        }

        return clusters;
    }

    private static ProjectedNode<T> ReprojectNode<T>(ProjectedNode<T> node, double referenceRotation)
    {
        if (Math.Abs(node.Info.Rotation - referenceRotation) < 1e-9)
        {
            return node;
        }
        var (minU, maxU, minV, maxV) = ParagraphMerger.GetLocalBoundsInFrame(node.Info, referenceRotation);
        return new ProjectedNode<T>(node.Item, node.Info, minU, minV, maxV, Math.Max(0.01, maxU - minU));
    }

    private static double ComputeMedianHeight<T>(List<ProjectedNode<T>> nodes, double fallback)
    {
        var heights = nodes.Select(n => n.Info.TextHeight).Where(x => x > 1e-4).OrderBy(x => x).ToList();
        return heights.Count == 0 ? fallback : heights[heights.Count / 2];
    }

    public IReadOnlyList<ParagraphBatch<T>> Build<T>(
        IReadOnlyList<T> items,
        Func<T, TextSpatialInfo> selector,
        int maxEntitiesPerRequest = 12,
        TranslationMode mode = TranslationMode.NormalText)
    {
        var effectiveMaxEntities = Math.Max(1, Math.Min(30, maxEntitiesPerRequest));
        var clusters = BuildClusters(items, selector, mode);
        var tasks = new List<ParagraphBatch<T>>();
        var ordinal = 1;

        foreach (var cluster in clusters)
        {
            var nodes = cluster.Items.Select(item => (Item: item, Info: selector(item))).ToList();
            foreach (var requestItems in SplitForReliableRequest(nodes, effectiveMaxEntities))
            {
                var context = requestItems.Count > 1 || cluster.Items.Count > requestItems.Count
                    ? cluster.ContextText
                    : string.Empty;
                tasks.Add(new ParagraphBatch<T>(
                    $"P{ordinal++:D4}",
                    requestItems.Select(x => x.Item).ToList(),
                    context));
            }
        }

        return tasks;
    }

    /// <summary>
    /// 栏检测：
    /// 1. 识别“通栏标题/页脚”：位于簇顶行或底行、且独占一行、宽度超过总宽 60% 的实体；
    /// 2. 其余实体按水平覆盖区间求并集，若存在大于 3.5 倍字高的贯通空白，则按空白拆分为独立栏，通栏标题单独成组；
    /// 3. 若只有一栏，但通栏标题比正文宽 1.8 倍以上（典型的跨双栏总标题），也把标题单独拆出。
    /// </summary>
    private static List<List<ProjectedNode<T>>> SplitByColumns<T>(List<ProjectedNode<T>> nodes, double textHeight)
    {
        var single = new List<List<ProjectedNode<T>>> { nodes };
        if (nodes.Count < 2)
        {
            return single;
        }

        var totalMinU = nodes.Min(n => n.U);
        var totalMaxU = nodes.Max(n => n.U + n.EstimatedWidth);
        var totalWidth = Math.Max(0.01, totalMaxU - totalMinU);
        var gutterMin = textHeight * 3.5;
        var rowTolerance = Math.Max(1e-4, textHeight * 0.65);

        var topV = nodes.Max(n => n.V);
        var bottomV = nodes.Min(n => n.V);
        bool AloneInRow(ProjectedNode<T> node) =>
            nodes.Count(o => Math.Abs(o.V - node.V) <= rowTolerance) == 1;

        // 严格区分顶行通栏大标题与底行通栏页脚，绝不把顶底两行混并成一个跨全页巨型块
        var topHeaders = nodes
            .Where(n => n.EstimatedWidth > totalWidth * 0.6 &&
                        Math.Abs(n.V - topV) <= rowTolerance &&
                        AloneInRow(n))
            .ToList();
        var bottomFooters = nodes
            .Where(n => !topHeaders.Contains(n) &&
                        n.EstimatedWidth > totalWidth * 0.6 &&
                        Math.Abs(n.V - bottomV) <= rowTolerance &&
                        AloneInRow(n))
            .ToList();
        var rest = nodes.Where(n => !topHeaders.Contains(n) && !bottomFooters.Contains(n)).ToList();
        if (rest.Count == 0)
        {
            return single;
        }

        var sorted = rest.OrderBy(n => n.U).ToList();
        var groups = new List<List<ProjectedNode<T>>>();
        var current = new List<ProjectedNode<T>> { sorted[0] };
        var currentEnd = sorted[0].U + sorted[0].EstimatedWidth;

        for (var i = 1; i < sorted.Count; i++)
        {
            var node = sorted[i];
            if (node.U - currentEnd > gutterMin)
            {
                groups.Add(current);
                current = new List<ProjectedNode<T>>();
            }
            current.Add(node);
            currentEnd = Math.Max(currentEnd, node.U + node.EstimatedWidth);
        }
        groups.Add(current);

        if (groups.Count > 1)
        {
            if (topHeaders.Count > 0) groups.Insert(0, topHeaders);
            if (bottomFooters.Count > 0) groups.Add(bottomFooters);
            return groups;
        }

        var hasWideBanner = false;
        var restWidth = rest.Max(n => n.U + n.EstimatedWidth) - rest.Min(n => n.U);
        if ((topHeaders.Count > 0 && topHeaders.Max(h => h.EstimatedWidth) > restWidth * 1.8) ||
            (bottomFooters.Count > 0 && bottomFooters.Max(h => h.EstimatedWidth) > restWidth * 1.8))
        {
            hasWideBanner = true;
        }

        if (hasWideBanner)
        {
            var res = new List<List<ProjectedNode<T>>>();
            if (topHeaders.Count > 0) res.Add(topHeaders);
            res.Add(rest);
            if (bottomFooters.Count > 0) res.Add(bottomFooters);
            return res;
        }

        return single;
    }

    private static double HorizontalGap(double aStart, double aEnd, double bStart, double bEnd)
    {
        if (bEnd < aStart) return aStart - bEnd;
        if (bStart > aEnd) return bStart - aEnd;
        return 0;
    }

    private static List<ProjectedNode<T>> OrderByReadingLines<T>(List<ProjectedNode<T>> nodes, double lineTolerance)
    {
        var sortedByV = nodes.OrderByDescending(x => x.V).ThenBy(x => x.U).ToList();
        var lines = new List<List<ProjectedNode<T>>>();

        foreach (var node in sortedByV)
        {
            var matchedLine = lines.FirstOrDefault(line => Math.Abs(line[0].V - node.V) <= lineTolerance);
            if (matchedLine is not null)
            {
                matchedLine.Add(node);
            }
            else
            {
                lines.Add(new List<ProjectedNode<T>> { node });
            }
        }

        var ordered = new List<ProjectedNode<T>>(nodes.Count);
        foreach (var line in lines)
        {
            line.Sort((a, b) => a.U.CompareTo(b.U));
            ordered.AddRange(line);
        }

        return ordered;
    }

    private static IReadOnlyList<IReadOnlyList<(T Item, TextSpatialInfo Info)>> SplitForReliableRequest<T>(
        IReadOnlyList<(T Item, TextSpatialInfo Info)> paragraph,
        int maxEntitiesPerRequest)
    {
        var chunks = new List<IReadOnlyList<(T Item, TextSpatialInfo Info)>>();
        var current = new List<(T Item, TextSpatialInfo Info)>();
        var characters = 0;

        foreach (var node in paragraph)
        {
            var itemLength = node.Info.ProtectedText.Length;
            if (current.Count > 0 &&
                (current.Count >= maxEntitiesPerRequest || characters + itemLength > MaxSourceCharactersPerRequest))
            {
                chunks.Add(current);
                current = new List<(T Item, TextSpatialInfo Info)>();
                characters = 0;
            }

            current.Add(node);
            characters += itemLength;
        }

        if (current.Count > 0)
        {
            chunks.Add(current);
        }

        return chunks;
    }

    private static string LimitContext(string context)
    {
        if (context.Length <= MaxParagraphContextCharacters)
        {
            return context;
        }

        var half = MaxParagraphContextCharacters / 2;
        var head = context.Substring(0, half);
        var tail = context.Substring(context.Length - half, half);
        return head + "\n[...paragraph context omitted for request size...]\n" + tail;
    }

    private static bool IsCompatible(TextSpatialInfo anchor, TextSpatialInfo candidate, TranslationMode mode)
    {
        // 不同所属空间/布局/图块定义的对象绝不跨空间聚类合并
        if (!string.Equals(anchor.OwnerKey ?? string.Empty, candidate.OwnerKey ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 线框表格内不同单元格的文字绝不跨格线合并（同一格内断行仍允许合并）
        if ((!string.IsNullOrEmpty(anchor.CellKey) || !string.IsNullOrEmpty(candidate.CellKey)) &&
            !string.Equals(anchor.CellKey ?? string.Empty, candidate.CellKey ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        var anchorPlain = anchor.ObjectType is "DBText" or "MText";
        var candidatePlain = candidate.ObjectType is "DBText" or "MText";
        if (anchorPlain != candidatePlain || (!anchorPlain && !string.Equals(anchor.ObjectType, candidate.ObjectType, StringComparison.Ordinal)))
        {
            return false;
        }

        // 设计说明模式下不因图层不同或样式微差拆断同一栏说明（施工图常把标题与正文放不同图层）
        if (mode != TranslationMode.DesignNote)
        {
            if (!string.Equals(anchor.Layer, candidate.Layer, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(anchor.TextStyle, candidate.TextStyle, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var anchorHeight = Math.Max(0.01, anchor.TextHeight);
        var candidateHeight = Math.Max(0.01, candidate.TextHeight);
        var maxHeightDiff = mode == TranslationMode.DesignNote ? 0.50 : 0.25;
        if (Math.Abs(anchorHeight - candidateHeight) / Math.Max(anchorHeight, candidateHeight) > maxHeightDiff)
        {
            return false;
        }

        return Math.Abs(NormalizeAngleDiff(anchor.Rotation, candidate.Rotation)) <= 0.03;
    }

    private static double NormalizeAngleDiff(double a, double b)
    {
        var diff = (a - b) % (2 * Math.PI);
        if (diff > Math.PI) diff -= 2 * Math.PI;
        if (diff < -Math.PI) diff += 2 * Math.PI;
        return diff;
    }

    private sealed record ProjectedNode<T>(T Item, TextSpatialInfo Info, double U, double MinV, double V, double EstimatedWidth);
}

public sealed record SpatialCluster<T>(
    string Id,
    IReadOnlyList<T> Items,
    string ContextText);

public sealed record ParagraphBatch<T>(
    string Id,
    IReadOnlyList<T> Items,
    string ContextText);
