using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CadTranslate;

public sealed record CadTextSnapshot(
    ObjectId ObjectId,
    ObjectId OwnerId,
    string Handle,
    string ObjectType,
    string SourceContent,
    string SourceHash,
    string Layer,
    string TextStyle,
    bool IsMText,
    bool IsDimension,
    bool SupportsMultiLine,
    bool HasFormatRisk,
    double X,
    double Y,
    double Z,
    double TextHeight,
    double Rotation,
    double LayoutWidth = 0,
    double WidthFactor = 1,
    double OriginalHeight = 0,
    double MeasuredWidth = 0,
    double MeasuredHeight = 0,
    bool HasBounds = false,
    double MinU = 0,
    double MaxU = 0,
    double MinV = 0,
    double MaxV = 0,
    bool IsCentered = false,
    string OwnerBlockName = "",
    double CellInnerWidth = 0,
    double CellInnerHeight = 0,
    string CellKey = "")
{
    public string DisplayObjectType => string.IsNullOrWhiteSpace(OwnerBlockName)
        ? ObjectType
        : $"{ObjectType} [块:{OwnerBlockName}]";

    public TextSpatialInfo ToSpatialInfo(string protectedText) => new(
        Handle,
        ObjectType,
        SourceContent,
        protectedText,
        Layer,
        TextStyle,
        IsMText,
        X,
        Y,
        TextHeight,
        Rotation,
        LayoutWidth,
        WidthFactor,
        MeasuredWidth,
        MeasuredHeight,
        HasBounds,
        MinU,
        MaxU,
        MinV,
        MaxV,
        IsCentered,
        OwnerId.IsValid ? OwnerId.Handle.ToString() : string.Empty,
        CellKey);
}

public sealed record TranslationTaskItem(
    CadTextSnapshot Snapshot,
    string ProtectedText,
    IReadOnlyDictionary<string, string> Tokens,
    string? TranslatedText,
    TranslationItemStatus Status,
    string? ErrorCode,
    string? ErrorMessage);

public static class CadTextAccess
{
    private const int MaxBlockPenetrationDepth = 3;

    /// <summary>
    /// 支持图块定义免炸块穿透与线框假表格净宽感知的增强提取入口：
    /// - 自动跳过外部参照（Xref）、覆盖参照、布局块、匿名块（尺寸/填充/动态块内部几何）与保护白名单块；
    /// - 同一个图块定义无论被选中多少个引用实例，仅穿透提取 1 次；
    /// - 对每个所属容器按需建立一次线框空间索引，自动识别文字四周封闭表格格线净宽。
    /// </summary>
    public static List<CadTextSnapshot> ExtractFromIds(
        Transaction transaction,
        IEnumerable<ObjectId> ids,
        TranslationSettings? settings,
        LayoutSettings? layout,
        out List<ObjectId> penetratedBlockRefIds)
    {
        var results = new List<CadTextSnapshot>();
        var penetratedRefs = new List<ObjectId>();
        var visitedObjects = new HashSet<ObjectId>();
        var visitedBlockDefs = new HashSet<ObjectId>();

        foreach (var id in ids)
        {
            CollectRecursive(
                transaction,
                id,
                settings,
                ownerBlockName: string.Empty,
                depth: 0,
                visitedObjects,
                visitedBlockDefs,
                results,
                penetratedRefs);
        }

        penetratedBlockRefIds = penetratedRefs;

        if (layout?.DetectPseudoTableCells != false && results.Count > 0)
        {
            EnrichPseudoTableCells(transaction, results);
        }

        return results;
    }

    private static void CollectRecursive(
        Transaction transaction,
        ObjectId id,
        TranslationSettings? settings,
        string ownerBlockName,
        int depth,
        HashSet<ObjectId> visitedObjects,
        HashSet<ObjectId> visitedBlockDefs,
        List<CadTextSnapshot> output,
        List<ObjectId> penetratedBlockRefs)
    {
        if (!id.IsValid || id.IsErased || !visitedObjects.Add(id))
        {
            return;
        }

        var includeAttributes = settings?.IncludeBlockAttributes ?? true;
        var penetrateBlocks = settings?.PenetrateBlockDefinitions ?? true;

        var dbObject = transaction.GetObject(id, OpenMode.ForRead, false);
        if (dbObject is Table)
        {
            // Table 继承自 BlockReference，不在此按普通块穿透（由专用表格引擎处理）
            return;
        }

        if (dbObject is BlockReference blockRef)
        {
            if (includeAttributes)
            {
                foreach (ObjectId attId in blockRef.AttributeCollection)
                {
                    if (!attId.IsValid || attId.IsErased || !visitedObjects.Add(attId)) continue;
                    if (transaction.GetObject(attId, OpenMode.ForRead, false) is AttributeReference attRef && !attRef.IsConstant)
                    {
                        var attSnap = CreateFromAttribute(attId, attRef);
                        if (attSnap is not null)
                        {
                            output.Add(string.IsNullOrEmpty(ownerBlockName)
                                ? attSnap
                                : attSnap with { OwnerBlockName = ownerBlockName });
                        }
                    }
                }
            }

            if (penetrateBlocks && depth < MaxBlockPenetrationDepth &&
                blockRef.BlockTableRecord.IsValid && !blockRef.BlockTableRecord.IsErased)
            {
                if (transaction.GetObject(blockRef.BlockTableRecord, OpenMode.ForRead, false) is BlockTableRecord btr &&
                    IsSafePenetrableBlock(btr, settings?.ProtectedKeywords))
                {
                    var effectiveBtr = btr;
                    // 安全局部克隆模式：当块定义存在其他未被选中的实例时，按选定实例克隆派生块定义，绝不误改全图未选图块
                    if (settings?.ClonePenetratedBlocksLocally == true && depth == 0)
                    {
                        effectiveBtr = TryCloneBlockLocallyIfShared(transaction, blockRef, btr) ?? btr;
                    }

                    penetratedBlockRefs.Add(id);
                    if (visitedBlockDefs.Add(effectiveBtr.ObjectId))
                    {
                        var blockLabel = string.IsNullOrEmpty(ownerBlockName)
                            ? (effectiveBtr.Name ?? "Block")
                            : $"{ownerBlockName}/{effectiveBtr.Name}";
                        foreach (ObjectId childId in effectiveBtr)
                        {
                            CollectRecursive(
                                transaction,
                                childId,
                                settings,
                                blockLabel,
                                depth + 1,
                                visitedObjects,
                                visitedBlockDefs,
                                output,
                                penetratedBlockRefs);
                        }
                    }
                }
            }

            return;
        }

        foreach (var snap in ReadMany(transaction, id, settings))
        {
            output.Add(string.IsNullOrEmpty(ownerBlockName)
                ? snap
                : snap with { OwnerBlockName = ownerBlockName });
        }
    }

    private static BlockTableRecord? TryCloneBlockLocallyIfShared(
        Transaction transaction,
        BlockReference selectedBlockRef,
        BlockTableRecord originalBtr)
    {
        try
        {
            var refIds = originalBtr.GetBlockReferenceIds(directOnly: true, forceValidity: true);
            if (refIds is null || refIds.Count <= 1)
            {
                return null; // 全图仅此 1 个实例，直接编辑即可，无需克隆
            }

            var db = originalBtr.Database;
            if (db is null) return null;
            var bt = (BlockTable)transaction.GetObject(db.BlockTableId, OpenMode.ForWrite, false);

            var baseName = string.IsNullOrWhiteSpace(originalBtr.Name) ? "Block" : originalBtr.Name;
            var suffixIdx = 1;
            var newName = $"{baseName}_TR";
            while (bt.Has(newName) && suffixIdx < 999)
            {
                newName = $"{baseName}_TR{suffixIdx++}";
            }
            if (bt.Has(newName)) return null;

            var clonedBtr = new BlockTableRecord
            {
                Name = newName,
                Origin = originalBtr.Origin,
                Units = originalBtr.Units,
                Explodable = originalBtr.Explodable
            };
            var clonedBtrId = bt.Add(clonedBtr);
            transaction.AddNewlyCreatedDBObject(clonedBtr, true);

            var sourceEntIds = new ObjectIdCollection();
            foreach (ObjectId childId in originalBtr)
            {
                if (childId.IsValid && !childId.IsErased)
                {
                    sourceEntIds.Add(childId);
                }
            }

            if (sourceEntIds.Count > 0)
            {
                var idMap = new IdMapping();
                db.DeepCloneObjects(sourceEntIds, clonedBtrId, idMap, false);
            }

            selectedBlockRef.UpgradeOpen();
            selectedBlockRef.BlockTableRecord = clonedBtrId;
            selectedBlockRef.RecordGraphicsModified(true);
            return clonedBtr;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsSafePenetrableBlock(BlockTableRecord btr, string? protectedKeywords = null)
    {
        if (btr.IsLayout || btr.IsFromExternalReference || btr.IsFromOverlayReference || btr.IsDependent || btr.IsAnonymous)
        {
            return false;
        }

        var name = btr.Name ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith("*", StringComparison.Ordinal))
        {
            return false;
        }

        if (CadTextFilter.MatchesProtectedKeywords(string.Empty, name, protectedKeywords))
        {
            return false;
        }

        return true;
    }

    public static void EnrichPseudoTableCells(Transaction transaction, List<CadTextSnapshot> snapshots)
    {
        var indicesByOwner = new Dictionary<ObjectId, PseudoTableSpatialIndex?>();

        for (var i = 0; i < snapshots.Count; i++)
        {
            var snap = snapshots[i];
            if (!snap.HasBounds || snap.IsDimension || snap.TextHeight <= 0.001 || !snap.OwnerId.IsValid)
            {
                continue;
            }

            // 块属性的 OwnerId 是 BlockReference，需追溯父块所在空间容器（如模型空间/布局）才能检测图签边框格子
            var spaceOwnerId = snap.OwnerId;
            if (string.Equals(snap.ObjectType, "Attribute", StringComparison.OrdinalIgnoreCase) &&
                transaction.GetObject(snap.OwnerId, OpenMode.ForRead, false) is BlockReference attParentBlock &&
                attParentBlock.OwnerId.IsValid)
            {
                spaceOwnerId = attParentBlock.OwnerId;
            }

            if (!indicesByOwner.TryGetValue(spaceOwnerId, out var spatialIndex))
            {
                spatialIndex = BuildPseudoTableIndex(transaction, spaceOwnerId);
                indicesByOwner[spaceOwnerId] = spatialIndex;
            }

            if (spatialIndex is null)
            {
                continue;
            }

            // 以文字包围盒中心点（而非左下锚点）作为空间检索中心，确保左对齐宽格子的右竖墙落入检索半径
            var centerU = 0.5 * (snap.MinU + snap.MaxU);
            var centerV = 0.5 * (snap.MinV + snap.MaxV);
            var cos = Math.Cos(snap.Rotation);
            var sin = Math.Sin(snap.Rotation);
            var centerX = (centerU * cos) - (centerV * sin);
            var centerY = (centerU * sin) + (centerV * cos);

            if (spatialIndex.TryDetectCell(
                    centerX,
                    centerY,
                    snap.Rotation,
                    snap.TextHeight,
                    snap.MinU,
                    snap.MaxU,
                    snap.MinV,
                    snap.MaxV,
                    out var cell))
            {
                var cellKey = FormattableString.Invariant($"{cell.LeftU:0.#}:{cell.RightU:0.#}:{cell.BottomV:0.#}:{cell.TopV:0.#}");
                snapshots[i] = snap with
                {
                    CellInnerWidth = cell.InnerWidth,
                    CellInnerHeight = cell.InnerHeight,
                    CellKey = cellKey
                };
            }
        }
    }

    public static PseudoTableSpatialIndex? BuildPseudoTableIndex(
        Transaction transaction,
        ObjectId ownerBlockTableRecordId,
        int maxSegments = 30000)
    {
        try
        {
            if (!ownerBlockTableRecordId.IsValid || ownerBlockTableRecordId.IsErased)
            {
                return null;
            }

            if (transaction.GetObject(ownerBlockTableRecordId, OpenMode.ForRead, false) is not BlockTableRecord btr)
            {
                return null;
            }

            var hiddenLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (btr.Database is not null &&
                transaction.GetObject(btr.Database.LayerTableId, OpenMode.ForRead, false) is LayerTable lt)
            {
                foreach (ObjectId lid in lt)
                {
                    if (!lid.IsValid || lid.IsErased) continue;
                    if (transaction.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord lrec &&
                        (lrec.IsOff || lrec.IsFrozen))
                    {
                        hiddenLayers.Add(lrec.Name ?? string.Empty);
                    }
                }
            }

            var segments = new List<LineSegment2D>(256);
            foreach (ObjectId entId in btr)
            {
                if (segments.Count >= maxSegments) break;
                if (!entId.IsValid || entId.IsErased) continue;

                var obj = transaction.GetObject(entId, OpenMode.ForRead, false);
                if (obj is Entity entBase && hiddenLayers.Contains(entBase.Layer ?? string.Empty))
                {
                    continue;
                }

                if (obj is Line line && line.Visible)
                {
                    segments.Add(new LineSegment2D(line.StartPoint.X, line.StartPoint.Y, line.EndPoint.X, line.EndPoint.Y));
                }
                else if (obj is Polyline poly && poly.Visible && poly.NumberOfVertices >= 2)
                {
                    // 使用 GetPoint3dAt 获取 WCS 真实顶点，避免镜像多段线（Normal=(0,0,-1)）OCS 坐标翻转
                    var count = poly.NumberOfVertices;
                    for (var v = 0; v < count - 1 && segments.Count < maxSegments; v++)
                    {
                        if (Math.Abs(poly.GetBulgeAt(v)) > 0.05) continue;
                        var p1 = poly.GetPoint3dAt(v);
                        var p2 = poly.GetPoint3dAt(v + 1);
                        segments.Add(new LineSegment2D(p1.X, p1.Y, p2.X, p2.Y));
                    }
                    if (poly.Closed && count >= 3 && segments.Count < maxSegments && Math.Abs(poly.GetBulgeAt(count - 1)) <= 0.05)
                    {
                        var pLast = poly.GetPoint3dAt(count - 1);
                        var pFirst = poly.GetPoint3dAt(0);
                        segments.Add(new LineSegment2D(pLast.X, pLast.Y, pFirst.X, pFirst.Y));
                    }
                }
            }

            return segments.Count >= 4 ? new PseudoTableSpatialIndex(segments) : null;
        }
        catch
        {
            return null;
        }
    }

    public static IEnumerable<CadTextSnapshot> ReadMany(
        Transaction transaction,
        ObjectId id,
        TranslationSettings? settings = null)
    {
        if (!id.IsValid || id.IsErased)
        {
            yield break;
        }

        var includeMLeaders = settings?.IncludeMLeaders ?? true;
        var includeAttributes = settings?.IncludeBlockAttributes ?? true;
        var includeDimensions = settings?.IncludeDimensions ?? true;

        var dbObject = transaction.GetObject(id, OpenMode.ForRead, false);
        switch (dbObject)
        {
            case AttributeReference directAtt when !directAtt.IsConstant:
                var directSnapshot = CreateFromAttribute(id, directAtt);
                if (directSnapshot is not null)
                {
                    yield return directSnapshot;
                }
                break;

            case DBText text:
                yield return CreateFromDbText(id, text);
                break;

            case MText mtext:
                yield return CreateFromMText(id, mtext);
                break;

            case MLeader mleader when includeMLeaders:
                var mlSnapshot = CreateFromMLeader(id, mleader);
                if (mlSnapshot is not null)
                {
                    yield return mlSnapshot;
                }
                break;

            case Dimension dim when includeDimensions:
                var dimSnapshot = CreateFromDimension(id, dim);
                if (dimSnapshot is not null)
                {
                    yield return dimSnapshot;
                }
                break;

            case BlockReference blockRef when includeAttributes:
                foreach (ObjectId attId in blockRef.AttributeCollection)
                {
                    if (!attId.IsValid || attId.IsErased) continue;
                    if (transaction.GetObject(attId, OpenMode.ForRead, false) is AttributeReference attRef && !attRef.IsConstant)
                    {
                        var attSnapshot = CreateFromAttribute(attId, attRef);
                        if (attSnapshot is not null)
                        {
                            yield return attSnapshot;
                        }
                    }
                }
                break;
        }
    }

    public static CadTextSnapshot? Read(Transaction transaction, ObjectId id, string? ownerBlockName = null)
    {
        if (!id.IsValid || id.IsErased)
        {
            return null;
        }

        var dbObject = transaction.GetObject(id, OpenMode.ForRead, false);
        var snap = dbObject switch
        {
            AttributeReference attRef => CreateFromAttribute(id, attRef),
            DBText text => CreateFromDbText(id, text),
            MText mtext => CreateFromMText(id, mtext),
            MLeader mleader => CreateFromMLeader(id, mleader),
            Dimension dim => CreateFromDimension(id, dim),
            _ => null
        };

        return snap is not null && !string.IsNullOrWhiteSpace(ownerBlockName)
            ? snap with { OwnerBlockName = ownerBlockName! }
            : snap;
    }

    public static bool HasSourceConflict(Transaction transaction, CadTextSnapshot snapshot)
    {
        var latest = Read(transaction, snapshot.ObjectId);
        return latest is null || !string.Equals(latest.SourceHash, snapshot.SourceHash, StringComparison.Ordinal);
    }

    public static void Write(
        Transaction transaction,
        Database database,
        CadTextSnapshot snapshot,
        string content,
        LayoutSettings? layout = null,
        double? explicitHeightOverride = null)
    {
        var dbObject = transaction.GetObject(snapshot.ObjectId, OpenMode.ForWrite, false);
        var targetHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
            snapshot.TextHeight, layout, explicitHeightOverride, out var lockHeight);
        var useAutoFit = !lockHeight && (layout?.EnableNormalTextAutoFit ?? true);

        switch (dbObject)
        {
            case AttributeReference attRef:
                if (attRef.IsMTextAttribute)
                {
                    using var mt = attRef.MTextAttribute;
                    if (mt is not null)
                    {
                        if (lockHeight)
                        {
                            mt.TextHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
                                mt.TextHeight > 0.001 ? mt.TextHeight : snapshot.TextHeight,
                                layout, explicitHeightOverride, out _);
                        }
                        mt.Contents = content;
                        attRef.MTextAttribute = mt;
                        attRef.UpdateMTextAttribute();
                    }
                }
                else
                {
                    attRef.TextString = content;
                    if (useAutoFit && layout is not null)
                    {
                        DesignNoteLayoutService.FitSingleLineEntity(database, attRef, snapshot, content, layout, out _, explicitHeightOverride);
                    }
                    else if (lockHeight)
                    {
                        DesignNoteLayoutService.ApplyUserSingleLineStyle(database, attRef, snapshot, layout, explicitHeightOverride);
                    }
                    else
                    {
                        DesignNoteLayoutService.AdjustDbTextAlignmentSafe(attRef, database);
                    }
                }
                attRef.RecordGraphicsModified(true);
                break;

            case DBText text:
                text.TextString = content;
                if (useAutoFit && layout is not null)
                {
                    DesignNoteLayoutService.FitSingleLineEntity(database, text, snapshot, content, layout, out _, explicitHeightOverride);
                }
                else if (lockHeight)
                {
                    DesignNoteLayoutService.ApplyUserSingleLineStyle(database, text, snapshot, layout, explicitHeightOverride);
                }
                else
                {
                    DesignNoteLayoutService.AdjustDbTextAlignmentSafe(text, database);
                }
                text.RecordGraphicsModified(true);
                break;

            case MText mtext:
                if (lockHeight)
                {
                    mtext.TextHeight = targetHeight;
                }
                mtext.Contents = content;
                if (useAutoFit && layout is not null)
                {
                    DesignNoteLayoutService.FitNormalMText(mtext, snapshot, content, layout);
                }
                mtext.RecordGraphicsModified(true);
                break;

            case MLeader mleader:
                if (mleader.ContentType != ContentType.MTextContent)
                {
                    throw new InvalidOperationException($"多重引线 {snapshot.Handle} 不包含可写 MText 内容。");
                }
                using (var leaderMText = mleader.MText)
                {
                    if (leaderMText is null)
                    {
                        throw new InvalidOperationException($"多重引线 {snapshot.Handle} 不包含可写 MText 内容。");
                    }
                    if (lockHeight)
                    {
                        leaderMText.TextHeight = targetHeight;
                    }
                    leaderMText.Contents = content;
                    if (useAutoFit && leaderMText.Width <= 0 && snapshot.MeasuredWidth > snapshot.TextHeight * 6.0)
                    {
                        var newWidth = leaderMText.ActualWidth;
                        if (newWidth > snapshot.MeasuredWidth * 1.35 && RuntimeCompatibility.Contains(content, " ", StringComparison.Ordinal))
                        {
                            leaderMText.Width = snapshot.MeasuredWidth * 1.15;
                        }
                    }
                    mleader.MText = leaderMText;
                }
                mleader.RecordGraphicsModified(true);
                break;

            case Dimension dim:
                dim.DimensionText = content;
                if (lockHeight)
                {
                    try { dim.Dimtxt = targetHeight; } catch { }
                }
                dim.RecordGraphicsModified(true);
                break;

            default:
                throw new InvalidOperationException($"对象 {snapshot.Handle} 已不是可写文字对象。");
        }
    }

    /// <summary>
    /// 测量 AutoCAD 实体沿其自身阅读方向（旋转角）的真实物理包围盒。
    /// - MText：使用 GetBoundingPoints 返回的四个真实角点投影，旋转后不再被轴对齐外包框放大；
    /// - DBText / 块属性（有旋转角时）：生成一个绕插入点反向旋转回 0° 的临时副本，测量后换算回阅读坐标系；
    /// - 其余情况或上述方式失败时，回退为 GeometricExtents 四角投影。
    /// </summary>
    internal static bool TryMeasureLocalBounds(
        Entity entity,
        double rotation,
        out double minU,
        out double maxU,
        out double minV,
        out double maxV,
        out double width,
        out double height)
    {
        minU = maxU = minV = maxV = width = height = 0;
        var cos = Math.Cos(rotation);
        var sin = Math.Sin(rotation);

        if (entity is MText mtext)
        {
            try
            {
                var pts = mtext.GetBoundingPoints();
                if (pts is not null && pts.Count >= 4)
                {
                    var corners = new List<(double X, double Y)>(pts.Count);
                    foreach (Point3d p in pts) corners.Add((p.X, p.Y));
                    if (ProjectCorners(corners, cos, sin, out minU, out maxU, out minV, out maxV))
                    {
                        width = maxU - minU;
                        height = maxV - minV;
                        return width > 0.001 || height > 0.001;
                    }
                }
            }
            catch
            {
                // Fall back to GeometricExtents below.
            }
        }
        else if (entity is DBText dbText && Math.Abs(rotation) > 1e-6)
        {
            try
            {
                var pivot = dbText.Position;
                using var copy = (Entity)dbText.GetTransformedCopy(Matrix3d.Rotation(-rotation, Vector3d.ZAxis, pivot));
                var ext = copy.GeometricExtents;
                // 副本绕 P 旋转 -θ：X' = R(-θ)(X - P) + P，而阅读坐标 (u,v) = R(-θ)X，故 (u,v) = X' + R(-θ)P - P
                var offsetU = (pivot.X * cos) + (pivot.Y * sin) - pivot.X;
                var offsetV = (-pivot.X * sin) + (pivot.Y * cos) - pivot.Y;
                minU = ext.MinPoint.X + offsetU;
                maxU = ext.MaxPoint.X + offsetU;
                minV = ext.MinPoint.Y + offsetV;
                maxV = ext.MaxPoint.Y + offsetV;
                width = Math.Max(0, maxU - minU);
                height = Math.Max(0, maxV - minV);
                if (!double.IsNaN(width) && !double.IsInfinity(width) && (width > 0.001 || height > 0.001))
                {
                    return true;
                }
            }
            catch
            {
                // Fall back to GeometricExtents below.
            }
        }

        try
        {
            var ext = entity.GeometricExtents;
            var minPt = ext.MinPoint;
            var maxPt = ext.MaxPoint;
            if (double.IsNaN(minPt.X) || double.IsNaN(maxPt.X) || double.IsInfinity(minPt.X) || double.IsInfinity(maxPt.X))
            {
                return false;
            }

            var corners = new List<(double X, double Y)>
            {
                (minPt.X, minPt.Y),
                (maxPt.X, minPt.Y),
                (minPt.X, maxPt.Y),
                (maxPt.X, maxPt.Y)
            };

            if (!ProjectCorners(corners, cos, sin, out minU, out maxU, out minV, out maxV))
            {
                return false;
            }

            width = Math.Max(0, maxU - minU);
            height = Math.Max(0, maxV - minV);
            return width > 0.001 || height > 0.001;
        }
        catch
        {
            return false;
        }
    }

    private static bool ProjectCorners(
        IReadOnlyList<(double X, double Y)> corners,
        double cos,
        double sin,
        out double minU,
        out double maxU,
        out double minV,
        out double maxV)
    {
        minU = double.PositiveInfinity;
        maxU = double.NegativeInfinity;
        minV = double.PositiveInfinity;
        maxV = double.NegativeInfinity;

        foreach (var (cx, cy) in corners)
        {
            var u = (cx * cos) + (cy * sin);
            var v = (-cx * sin) + (cy * cos);
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        return !double.IsInfinity(minU) && !double.IsNaN(minU);
    }

    private static CadTextSnapshot CreateFromDbText(ObjectId id, DBText text)
    {
        var content = text.TextString ?? string.Empty;
        var hasRisk = text.HasFields || MTextFormatProtector.HasUnsupportedSyntax(content);
        var hasBounds = TryMeasureLocalBounds(text, text.Rotation, out var minU, out var maxU, out var minV, out var maxV, out var measuredW, out var measuredH);
        var isCentered = text.HorizontalMode is TextHorizontalMode.TextCenter or TextHorizontalMode.TextMid or TextHorizontalMode.TextFit;
        var anchorPt = (text.HorizontalMode != TextHorizontalMode.TextLeft || text.VerticalMode != TextVerticalMode.TextBase) &&
                       text.AlignmentPoint != Point3d.Origin
            ? text.AlignmentPoint
            : text.Position;

        return Create(
            id, text.OwnerId, "DBText", content, text.Layer, text.TextStyleName,
            isMText: false, isDimension: false, supportsMultiLine: false, hasFormatRisk: hasRisk,
            anchorPt.X, anchorPt.Y, text.Position.Z, text.Height, text.Rotation,
            layoutWidth: 0, widthFactor: text.WidthFactor, originalHeight: text.Height,
            measuredWidth: measuredW, measuredHeight: measuredH,
            hasBounds: hasBounds, minU: minU, maxU: maxU, minV: minV, maxV: maxV, isCentered: isCentered);
    }

    private static CadTextSnapshot CreateFromMText(ObjectId id, MText mtext)
    {
        var content = mtext.Contents ?? string.Empty;
        var hasRisk = mtext.HasFields || MTextFormatProtector.HasUnsupportedSyntax(content);
        var hasBounds = TryMeasureLocalBounds(mtext, mtext.Rotation, out var minU, out var maxU, out var minV, out var maxV, out var measuredW, out var measuredH);
        var actualWidth = mtext.ActualWidth > 0.001 ? mtext.ActualWidth : measuredW;
        var actualHeight = mtext.ActualHeight > 0.001 ? mtext.ActualHeight : measuredH;
        var isCentered = mtext.Attachment is AttachmentPoint.TopCenter or AttachmentPoint.MiddleCenter or AttachmentPoint.BottomCenter;

        return Create(
            id, mtext.OwnerId, "MText", content, mtext.Layer, mtext.TextStyleName,
            isMText: true, isDimension: false, supportsMultiLine: true, hasFormatRisk: hasRisk,
            mtext.Location.X, mtext.Location.Y, mtext.Location.Z, mtext.TextHeight, mtext.Rotation,
            layoutWidth: mtext.Width, widthFactor: 1, originalHeight: actualHeight,
            measuredWidth: actualWidth, measuredHeight: actualHeight,
            hasBounds: hasBounds, minU: minU, maxU: maxU, minV: minV, maxV: maxV, isCentered: isCentered);
    }

    private static CadTextSnapshot? CreateFromMLeader(ObjectId id, MLeader mleader)
    {
        if (mleader.ContentType != ContentType.MTextContent)
        {
            return null;
        }

        using var mt = mleader.MText;
        if (mt is null)
        {
            return null;
        }

        var content = mt.Contents ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var hasRisk = mleader.HasFields || mt.HasFields || MTextFormatProtector.HasUnsupportedSyntax(content);
        var height = mt.TextHeight > 0 ? mt.TextHeight : mleader.TextHeight;
        return Create(
            id, mleader.OwnerId, "MLeader", content, mleader.Layer, mt.TextStyleName,
            isMText: true, isDimension: false, supportsMultiLine: true, hasFormatRisk: hasRisk,
            mt.Location.X, mt.Location.Y, mt.Location.Z, height, mt.Rotation,
            layoutWidth: mt.Width, widthFactor: 1, originalHeight: mt.ActualHeight,
            measuredWidth: mt.ActualWidth, measuredHeight: mt.ActualHeight,
            hasBounds: false, minU: 0, maxU: 0, minV: 0, maxV: 0, isCentered: false);
    }

    private static CadTextSnapshot? CreateFromDimension(ObjectId id, Dimension dim)
    {
        var content = dim.DimensionText ?? string.Empty;
        // 仅翻译用户自定义了附注/替代文字的标注，纯自动测量标注（DimensionText 为空或仅 "<>"）不改动。
        if (string.IsNullOrWhiteSpace(content) || string.Equals(content.Trim(), "<>", StringComparison.Ordinal))
        {
            return null;
        }

        var hasRisk = dim.HasFields || MTextFormatProtector.HasUnsupportedSyntax(content);
        return Create(
            id, dim.OwnerId, "Dimension", content, dim.Layer, dim.DimensionStyleName ?? string.Empty,
            isMText: true, isDimension: true, supportsMultiLine: true, hasFormatRisk: hasRisk,
            dim.TextPosition.X, dim.TextPosition.Y, dim.TextPosition.Z, dim.Dimtxt > 0 ? dim.Dimtxt : 2.5, dim.TextRotation,
            layoutWidth: 0, widthFactor: 1, originalHeight: dim.Dimtxt,
            measuredWidth: 0, measuredHeight: dim.Dimtxt,
            hasBounds: false, minU: 0, maxU: 0, minV: 0, maxV: 0, isCentered: true);
    }

    private static CadTextSnapshot? CreateFromAttribute(ObjectId id, AttributeReference attRef)
    {
        var isMText = false;
        string content;
        double layoutWidth = 0;
        if (attRef.IsMTextAttribute)
        {
            using var mt = attRef.MTextAttribute;
            if (mt is not null)
            {
                isMText = true;
                content = mt.Contents ?? string.Empty;
                layoutWidth = mt.Width;
            }
            else
            {
                content = attRef.TextString ?? string.Empty;
            }
        }
        else
        {
            content = attRef.TextString ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var hasRisk = attRef.HasFields || MTextFormatProtector.HasUnsupportedSyntax(content);
        var hasBounds = TryMeasureLocalBounds(attRef, attRef.Rotation, out var minU, out var maxU, out var minV, out var maxV, out var measuredW, out var measuredH);
        var isCentered = attRef.HorizontalMode is TextHorizontalMode.TextCenter or TextHorizontalMode.TextMid or TextHorizontalMode.TextFit;
        var anchorPt = (attRef.HorizontalMode != TextHorizontalMode.TextLeft || attRef.VerticalMode != TextVerticalMode.TextBase)
            ? attRef.AlignmentPoint
            : attRef.Position;

        return Create(
            id, attRef.OwnerId, "Attribute", content, attRef.Layer, attRef.TextStyleName,
            isMText: isMText, isDimension: false, supportsMultiLine: isMText, hasFormatRisk: hasRisk,
            anchorPt.X, anchorPt.Y, anchorPt.Z, attRef.Height, attRef.Rotation,
            layoutWidth: layoutWidth, widthFactor: attRef.WidthFactor, originalHeight: attRef.Height,
            measuredWidth: measuredW, measuredHeight: measuredH,
            hasBounds: hasBounds, minU: minU, maxU: maxU, minV: minV, maxV: maxV, isCentered: isCentered);
    }

    private static CadTextSnapshot Create(
        ObjectId id,
        ObjectId ownerId,
        string type,
        string content,
        string layer,
        string style,
        bool isMText,
        bool isDimension,
        bool supportsMultiLine,
        bool hasFormatRisk,
        double x,
        double y,
        double z,
        double textHeight,
        double rotation,
        double layoutWidth,
        double widthFactor,
        double originalHeight,
        double measuredWidth,
        double measuredHeight,
        bool hasBounds,
        double minU,
        double maxU,
        double minV,
        double maxV,
        bool isCentered) => new(
            id,
            ownerId,
            id.Handle.ToString(),
            type,
            content,
            AuditLogger.Hash(content),
            layer ?? string.Empty,
            style ?? string.Empty,
            isMText,
            isDimension,
            supportsMultiLine,
            hasFormatRisk,
            x,
            y,
            z,
            textHeight,
            rotation,
            layoutWidth,
            widthFactor,
            originalHeight,
            measuredWidth,
            measuredHeight,
            hasBounds,
            minU,
            maxU,
            minV,
            maxV,
            isCentered);
}
