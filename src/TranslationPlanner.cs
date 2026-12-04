namespace CadTranslate;

/// <summary>
/// 翻译编排器（与 AutoCAD 无关，可单元测试）：
/// 负责空间聚类、判定哪些簇整合为定宽 MText、以及设计说明模式下哪些“非源语言”文字允许被吸收进说明块。
/// </summary>
public static class TranslationPlanner
{
    public static TranslationPlan<T> Plan<T>(
        IReadOnlyList<T> candidates,
        Func<T, TextSpatialInfo> selector,
        Func<T, bool> isPending,
        TranslationMode mode,
        bool mergeBrokenLinesInNormalMode)
    {
        var skipped = 0;
        IReadOnlyList<T> clusterInput;
        if (mode == TranslationMode.DesignNote)
        {
            // 设计说明模式：带上非源语言文字一起聚类，以便吸收栏内的“1.”“Notes:”等编号/标题，避免残留孤立单行
            clusterInput = candidates;
        }
        else
        {
            skipped += candidates.Count(x => !isPending(x));
            clusterInput = candidates.Where(isPending).ToList();
        }

        var planned = new List<PlannedCluster<T>>();
        if (clusterInput.Count == 0)
        {
            return new TranslationPlan<T>(planned, skipped);
        }

        var clusters = new ParagraphTaskBuilder().BuildClusters(clusterInput, selector, mode);
        foreach (var cluster in clusters)
        {
            var pending = cluster.Items.Where(isPending).ToList();
            if (pending.Count == 0)
            {
                skipped += cluster.Items.Count;
                continue;
            }

            var mergeCandidates = cluster.Items.ToList();
            if (mode == TranslationMode.DesignNote)
            {
                mergeCandidates = FilterAbsorbable(cluster.Items, pending, selector, isPending);
                skipped += cluster.Items.Count - mergeCandidates.Count;
            }

            var block = ParagraphMerger.TryBuildMergedBlock(mergeCandidates, selector, mode, mergeBrokenLinesInNormalMode);
            if (block is not null)
            {
                planned.Add(new PlannedCluster<T>(block, pending, cluster.ContextText));
                continue;
            }

            // 不整合时只翻译待译项，其余（编号/标高等）保持原样
            if (mode == TranslationMode.DesignNote)
            {
                skipped += mergeCandidates.Count - pending.Count;
            }

            planned.Add(new PlannedCluster<T>(null, pending, cluster.ContextText));
        }

        return new TranslationPlan<T>(planned, skipped);
    }

    /// <summary>
    /// 仅吸收位于说明栏内部的非源语言文字：水平方向落在待译正文的栏宽范围内（左侧允许悬挂编号余量，右侧 1.5 倍字高），
    /// 垂直方向位于正文行之间或紧邻正文上方（允许一个标题行）。栏外的标高、比例、构件编号等保持不动。
    /// </summary>
    private static List<T> FilterAbsorbable<T>(
        IReadOnlyList<T> items,
        IReadOnlyList<T> pending,
        Func<T, TextSpatialInfo> selector,
        Func<T, bool> isPending)
    {
        var pendingBounds = pending.Select(p => ParagraphMerger.GetLocalBounds(selector(p))).ToList();
        var bodyHeight = Median(pending.Select(p => selector(p).TextHeight));
        if (bodyHeight <= 0.01) bodyHeight = 1.0;

        var colMinU = pendingBounds.Min(b => b.MinU);
        var colMaxU = pendingBounds.Max(b => b.MaxU);
        var colMinV = pendingBounds.Min(b => b.MinV);
        var colMaxV = pendingBounds.Max(b => b.MaxV);
        var tolerance = bodyHeight * 1.5;
        // 悬挂编号（如“10.”“(3)”）位于正文左侧，左侧允许约 4 个字高的余量
        var leftTolerance = bodyHeight * 4.0;

        var result = new List<T>(items.Count);
        foreach (var item in items)
        {
            if (isPending(item))
            {
                result.Add(item);
                continue;
            }

            var b = ParagraphMerger.GetLocalBounds(selector(item));
            var insideHorizontally = b.MinU >= colMinU - leftTolerance && b.MaxU <= colMaxU + tolerance;
            var insideVertically = b.MinV >= colMinV - tolerance && b.MaxV <= colMaxV + bodyHeight * 2.5;
            if (insideHorizontally && insideVertically)
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static double Median(IEnumerable<double> values)
    {
        var list = values.Where(v => v > 0).OrderBy(v => v).ToList();
        return list.Count == 0 ? 0 : list[list.Count / 2];
    }
}

public sealed record PlannedCluster<T>(
    MergedParagraphBlock<T>? MergedBlock,
    IReadOnlyList<T> PendingItems,
    string ContextText);

public sealed record TranslationPlan<T>(
    IReadOnlyList<PlannedCluster<T>> Clusters,
    int SkippedCount);
