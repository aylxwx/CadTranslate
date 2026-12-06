namespace CadTranslate;

public readonly record struct LineSegment2D(double X1, double Y1, double X2, double Y2);

public readonly record struct DetectedCellBounds(
    double InnerWidth,
    double InnerHeight,
    double LeftU,
    double RightU,
    double BottomV,
    double TopV)
{
    public double CenterU => 0.5 * (LeftU + RightU);
    public double CenterV => 0.5 * (BottomV + TopV);
}

/// <summary>
/// 线框“假表格”（由 LINE / LWPOLYLINE 绘制的门窗表、材料表、设备表、图签栏）单元格几何边界识别器（零 AutoCAD 依赖）：
/// - 采用二维均匀空间哈希网格索引，在数万条线段的施工图中仍保持 O(1) 邻域查询；
/// - 投影至文字自身旋转坐标系 (u, v)，兼容水平表格与旋转图框；
/// - 要求上、下、左、右四壁同时闭合且符合工程表格宽高比（宽 1.2~42 倍字高，高 0.9~10 倍字高），杜绝把房间墙体误判为表格。
/// </summary>
public sealed class PseudoTableSpatialIndex
{
    private readonly List<LineSegment2D> _segments;
    private readonly Dictionary<long, List<int>> _buckets = new();
    private readonly List<int> _longSegmentIndices = new();
    private readonly double _bucketSize;

    public PseudoTableSpatialIndex(IReadOnlyList<LineSegment2D> segments, double bucketSize = 0)
    {
        _segments = segments as List<LineSegment2D> ?? segments.ToList();
        _bucketSize = bucketSize > 1.0 ? bucketSize : EstimateBucketSize(_segments);

        for (var i = 0; i < _segments.Count; i++)
        {
            var seg = _segments[i];
            var minX = Math.Min(seg.X1, seg.X2);
            var maxX = Math.Max(seg.X1, seg.X2);
            var minY = Math.Min(seg.Y1, seg.Y2);
            var maxY = Math.Max(seg.Y1, seg.Y2);

            var gx0 = ToGridCoord(minX);
            var gx1 = ToGridCoord(maxX);
            var gy0 = ToGridCoord(minY);
            var gy1 = ToGridCoord(maxY);

            // 跨桶极多的长图框/贯通表格线单独收入 _longSegmentIndices，确保绝不因稀疏采样跳过格子边界
            if ((long)(gx1 - gx0 + 1) * (gy1 - gy0 + 1) > 256)
            {
                _longSegmentIndices.Add(i);
                continue;
            }

            for (var gx = gx0; gx <= gx1; gx++)
            {
                for (var gy = gy0; gy <= gy1; gy++)
                {
                    AddToBucket(PackKey(gx, gy), i);
                }
            }
        }
    }

    public int SegmentCount => _segments.Count;

    public bool TryDetectCell(
        double centerX,
        double centerY,
        double rotation,
        double textHeight,
        double textMinU,
        double textMaxU,
        double textMinV,
        double textMaxV,
        out DetectedCellBounds bounds)
    {
        bounds = default;
        if (_segments.Count < 4 || textHeight <= 0.001)
        {
            return false;
        }

        // 检索半径覆盖 42h 最大单元格宽，并合并长贯通线候选
        var maxHalfWidth = textHeight * 43.0;
        var maxHalfHeight = textHeight * 10.5;
        var radius = Math.Sqrt((maxHalfWidth * maxHalfWidth) + (maxHalfHeight * maxHalfHeight));

        var gx0 = ToGridCoord(centerX - radius);
        var gx1 = ToGridCoord(centerX + radius);
        var gy0 = ToGridCoord(centerY - radius);
        var gy1 = ToGridCoord(centerY + radius);

        var candidateIndices = new HashSet<int>();
        for (var gx = gx0; gx <= gx1; gx++)
        {
            for (var gy = gy0; gy <= gy1; gy++)
            {
                if (_buckets.TryGetValue(PackKey(gx, gy), out var list))
                {
                    foreach (var idx in list)
                    {
                        candidateIndices.Add(idx);
                    }
                }
            }
        }
        foreach (var longIdx in _longSegmentIndices)
        {
            var ls = _segments[longIdx];
            if (Math.Max(ls.X1, ls.X2) >= centerX - radius && Math.Min(ls.X1, ls.X2) <= centerX + radius &&
                Math.Max(ls.Y1, ls.Y2) >= centerY - radius && Math.Min(ls.Y1, ls.Y2) <= centerY + radius)
            {
                candidateIndices.Add(longIdx);
            }
        }

        if (candidateIndices.Count < 4)
        {
            return false;
        }

        var cos = Math.Cos(rotation);
        var sin = Math.Sin(rotation);
        var centerU = 0.5 * (textMinU + textMaxU);
        var centerV = 0.5 * (textMinV + textMaxV);
        var orthoTol = Math.Max(0.02, textHeight * 0.12);
        var edgeSlack = textHeight * 0.35;

        var verticalWalls = new List<(double U, double MinV, double MaxV)>();
        var horizontalWalls = new List<(double V, double MinU, double MaxU)>();

        foreach (var idx in candidateIndices)
        {
            var s = _segments[idx];
            var u1 = (s.X1 * cos) + (s.Y1 * sin);
            var v1 = (-s.X1 * sin) + (s.Y1 * cos);
            var u2 = (s.X2 * cos) + (s.Y2 * sin);
            var v2 = (-s.X2 * sin) + (s.Y2 * cos);

            var du = Math.Abs(u2 - u1);
            var dv = Math.Abs(v2 - v1);

            // 长贯通表格线按角度容差（tan <= 0.02 ≈ 1.1°）+ 绝对容差综合判定，避免 10m 长表线因 0.05° 微偏被拒
            if ((du <= orthoTol || (dv > 1e-4 && du / dv <= 0.02)) && dv >= textHeight * 0.85)
            {
                var u = 0.5 * (u1 + u2);
                var minV = Math.Min(v1, v2);
                var maxV = Math.Max(v1, v2);
                if (centerV >= minV - edgeSlack && centerV <= maxV + edgeSlack)
                {
                    verticalWalls.Add((u, minV, maxV));
                }
            }
            else if ((dv <= orthoTol || (du > 1e-4 && dv / du <= 0.02)) && du >= textHeight * 1.1)
            {
                var v = 0.5 * (v1 + v2);
                var minU = Math.Min(u1, u2);
                var maxU = Math.Max(u1, u2);
                if (centerU >= minU - edgeSlack && centerU <= maxU + edgeSlack)
                {
                    horizontalWalls.Add((v, minU, maxU));
                }
            }
        }

        if (verticalWalls.Count < 2 || horizontalWalls.Count < 2)
        {
            return false;
        }

        // 查找紧邻文字两侧的左、右竖线
        double? leftU = null;
        double? rightU = null;
        foreach (var wall in verticalWalls)
        {
            if (wall.U <= textMinU + edgeSlack && wall.U < centerU)
            {
                if (!leftU.HasValue || wall.U > leftU.Value)
                {
                    leftU = wall.U;
                }
            }
            else if (wall.U >= textMaxU - edgeSlack && wall.U > centerU)
            {
                if (!rightU.HasValue || wall.U < rightU.Value)
                {
                    rightU = wall.U;
                }
            }
        }

        if (!leftU.HasValue || !rightU.HasValue)
        {
            return false;
        }

        var cellWidth = rightU.Value - leftU.Value;
        if (cellWidth < textHeight * 1.2 || cellWidth > textHeight * 42.0)
        {
            return false;
        }

        // 查找覆盖当前格宽主要区域的上、下横线
        double? bottomV = null;
        double? topV = null;
        foreach (var h in horizontalWalls)
        {
            var overlapMin = Math.Max(leftU.Value - edgeSlack, h.MinU);
            var overlapMax = Math.Min(rightU.Value + edgeSlack, h.MaxU);
            if (overlapMax - overlapMin < cellWidth * 0.55)
            {
                continue;
            }

            if (h.V <= textMinV + edgeSlack && h.V < centerV)
            {
                if (!bottomV.HasValue || h.V > bottomV.Value)
                {
                    bottomV = h.V;
                }
            }
            else if (h.V >= textMaxV - edgeSlack && h.V > centerV)
            {
                if (!topV.HasValue || h.V < topV.Value)
                {
                    topV = h.V;
                }
            }
        }

        if (!bottomV.HasValue || !topV.HasValue)
        {
            return false;
        }

        var cellHeight = topV.Value - bottomV.Value;
        if (cellHeight < textHeight * 0.88 || cellHeight > textHeight * 10.0)
        {
            return false;
        }

        bounds = new DetectedCellBounds(
            InnerWidth: cellWidth,
            InnerHeight: cellHeight,
            LeftU: leftU.Value,
            RightU: rightU.Value,
            BottomV: bottomV.Value,
            TopV: topV.Value);
        return true;
    }

    private void AddToBucket(long key, int segIndex)
    {
        if (!_buckets.TryGetValue(key, out var list))
        {
            list = new List<int>(4);
            _buckets[key] = list;
        }
        if (list.Count == 0 || list[list.Count - 1] != segIndex)
        {
            list.Add(segIndex);
        }
    }

    private int ToGridCoord(double v) => (int)Math.Floor(v / _bucketSize);

    private static long PackKey(int gx, int gy) => ((long)gx << 32) | (uint)gy;

    private static double EstimateBucketSize(IReadOnlyList<LineSegment2D> segments)
    {
        if (segments.Count == 0) return 100.0;
        var sampleCount = Math.Min(256, segments.Count);
        var lengths = new List<double>(sampleCount);
        var step = Math.Max(1, segments.Count / sampleCount);
        for (var i = 0; i < segments.Count && lengths.Count < sampleCount; i += step)
        {
            var s = segments[i];
            var dx = s.X2 - s.X1;
            var dy = s.Y2 - s.Y1;
            var len = Math.Sqrt((dx * dx) + (dy * dy));
            if (len > 0.5) lengths.Add(len);
        }

        if (lengths.Count == 0) return 100.0;
        lengths.Sort();
        var median = lengths[lengths.Count / 2];
        return Math.Max(10.0, Math.Min(5000.0, median * 1.2));
    }
}
