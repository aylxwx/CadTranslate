using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;

namespace CadTranslate;

/// <summary>
/// AutoCAD 统一图元定位与高亮引擎（兼容 AutoCAD 2018–2026）：
/// 供「译文校对预览」「翻译历史」「出图质检雷达」等所有列表窗口复用：
/// 1. 自动识别目标所在空间（模型空间 / 任意图纸空间布局），必要时自动切换当前活动布局；
/// 2. 自动穿透块属性（AttributeReference）与图块定义内部静态文字，按块变换矩阵精确定位至图中实例位置；
/// 3. 支持整段合并设计说明的多图元联合包围盒缩放与全量高亮选中；
/// 4. 按当前视口纵横比智能留白居中缩放，兼顾局部清晰度与周边图纸上下文。
/// </summary>
public static class CadEntityLocator
{
    public static bool LocatePreviewRow(Document? document, PreviewRowItem? row, out string message)
    {
        if (row is null)
        {
            message = "请先选择需要定位的条目。";
            return false;
        }

        var ids = new List<ObjectId>();
        if (row.Unit.IsMergedBlock && row.Unit.MergedBlock is not null)
        {
            foreach (var item in row.Unit.MergedBlock.Items)
            {
                if (item.Snapshot.ObjectId.IsValid)
                {
                    ids.Add(item.Snapshot.ObjectId);
                }
            }
        }
        else if (row.Unit.SingleItem is not null && row.Unit.SingleItem.Snapshot.ObjectId.IsValid)
        {
            ids.Add(row.Unit.SingleItem.Snapshot.ObjectId);
        }

        if (ids.Count == 0)
        {
            message = $"条目 [{row.Handle}] 缺少有效的图纸对象引用，无法定位。";
            return false;
        }

        return LocateByObjectIds(document, ids, row.Handle, out message);
    }

    public static bool LocateByHandles(
        Document? document,
        IReadOnlyCollection<string> handles,
        string displayLabel,
        out string message,
        string? preferredLayoutName = null)
    {
        if (!ValidateDocumentForLocate(document, out message))
        {
            return false;
        }

        if (handles is null || handles.Count == 0)
        {
            message = "未提供可定位的图元句柄。";
            return false;
        }

        var resolvedIds = new List<ObjectId>();
        try
        {
            using (document!.LockDocument())
            {
                foreach (var handleHex in handles)
                {
                    if (TryResolveHandle(document.Database, handleHex, out var id) && id.IsValid && !id.IsErased)
                    {
                        resolvedIds.Add(id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            message = $"解析图元句柄失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }

        if (resolvedIds.Count == 0)
        {
            message = $"当前图纸中未找到 [{displayLabel}] 对应的有效图元（可能已被删除或已不在当前图纸中）。";
            return false;
        }

        return LocateByObjectIds(document, resolvedIds, displayLabel, out message, preferredLayoutName);
    }

    public static bool LocateByObjectIds(
        Document? document,
        IReadOnlyCollection<ObjectId> objectIds,
        string displayLabel,
        out string message,
        string? preferredLayoutName = null)
    {
        if (!ValidateDocumentForLocate(document, out message))
        {
            return false;
        }

        if (objectIds is null || objectIds.Count == 0)
        {
            message = "未提供可定位的图元对象。";
            return false;
        }

        try
        {
            var doc = document!;
            // 若调用来自非当前活动 MDI 图纸的非模态窗口，先切换激活该图纸，确保 LayoutManager 与 Editor 作用于正确文档
            try
            {
                if (!ReferenceEquals(Application.DocumentManager.MdiActiveDocument, doc))
                {
                    Application.DocumentManager.MdiActiveDocument = doc;
                }
            }
            catch { }

            var db = doc.Database;
            var currentLayout = GetCurrentLayoutNameSafe();
            var preferredForResolve = !string.IsNullOrWhiteSpace(preferredLayoutName) ? preferredLayoutName : currentLayout;

            string? targetLayoutName = preferredLayoutName;
            string spaceDisplay = string.Empty;
            var highlightIds = new List<ObjectId>();
            var seenHighlight = new HashSet<ObjectId>();
            Extents3d? unionExtents = null;

            using (doc.LockDocument())
            {
                using (var tx = db.TransactionManager.StartTransaction())
                {
                    foreach (var rawId in objectIds)
                    {
                        if (!rawId.IsValid || rawId.IsErased) continue;
                        if (tx.GetObject(rawId, OpenMode.ForRead, false) is not Entity entity) continue;

                        if (!TryResolveLocateTarget(
                                tx,
                                entity,
                                preferredForResolve,
                                out var highlightId,
                                out var entityExtents,
                                out var resolvedLayout,
                                out var resolvedSpaceLabel))
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(targetLayoutName) && !string.IsNullOrWhiteSpace(resolvedLayout))
                        {
                            targetLayoutName = resolvedLayout;
                        }

                        // 防止跨模型空间/不同图纸空间合并无效包围盒或破坏选集
                        if (!string.IsNullOrWhiteSpace(targetLayoutName) &&
                            !string.IsNullOrWhiteSpace(resolvedLayout) &&
                            !string.Equals(targetLayoutName, resolvedLayout, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (highlightId.IsValid && !highlightId.IsErased && seenHighlight.Add(highlightId))
                        {
                            highlightIds.Add(highlightId);
                        }

                        if (entityExtents.HasValue)
                        {
                            if (unionExtents is null)
                            {
                                unionExtents = entityExtents.Value;
                            }
                            else
                            {
                                var combined = unionExtents.Value;
                                combined.AddExtents(entityExtents.Value);
                                unionExtents = combined;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(spaceDisplay) && !string.IsNullOrWhiteSpace(resolvedSpaceLabel))
                        {
                            spaceDisplay = resolvedSpaceLabel;
                        }
                    }

                    tx.Commit();
                }

                if (highlightIds.Count == 0 && !unionExtents.HasValue)
                {
                    message = $"未找到 [{displayLabel}] 对应的可定位图元（可能已被删除或位于未被引用的空图块定义中）。";
                    return false;
                }

                // 若目标位于其他布局/模型空间，自动切换当前活动布局；切换到图纸空间后无论是否发生布局切换，均退出浮动模型视口避免破坏视口比例
                var switchedLayout = false;
                if (!string.IsNullOrWhiteSpace(targetLayoutName))
                {
                    try
                    {
                        var liveLayout = LayoutManager.Current.CurrentLayout;
                        if (!string.Equals(liveLayout, targetLayoutName, StringComparison.OrdinalIgnoreCase))
                        {
                            LayoutManager.Current.CurrentLayout = targetLayoutName!;
                            switchedLayout = true;
                        }

                        if (!string.Equals(targetLayoutName, "Model", StringComparison.OrdinalIgnoreCase) && !db.TileMode)
                        {
                            try { doc.Editor.SwitchToPaperSpace(); } catch { }
                        }
                    }
                    catch
                    {
                        // 某些受限上下文下切布局失败时仍尽力继续缩放
                    }
                }

                if (highlightIds.Count > 0)
                {
                    try { doc.Editor.SetImpliedSelection(highlightIds.ToArray()); } catch { }
                }

                if (unionExtents.HasValue)
                {
                    ZoomEditorToExtents(doc.Editor, unionExtents.Value);
                }

                try { doc.Editor.UpdateScreen(); } catch { }

                var locationPrefix = string.IsNullOrWhiteSpace(spaceDisplay)
                    ? (string.IsNullOrWhiteSpace(targetLayoutName) ? string.Empty : $"[{targetLayoutName}] ")
                    : $"[{spaceDisplay}] ";
                var switchHint = switchedLayout ? "（已自动切换空间/布局）" : string.Empty;
                message = $"已定位并高亮 {locationPrefix}{displayLabel}{switchHint}。";
                return true;
            }
        }
        catch (Exception ex)
        {
            message = $"定位图元失败：{TranslationSessionRegistry.DescribeWriteError(ex)}";
            return false;
        }
    }

    /// <summary>
    /// 按当前视口纵横比计算留白充足、居中清晰的缩放视口宽高（委托给纯计算工具，支持单元测试）。
    /// </summary>
    public static (double Width, double Height) ComputeFramedViewSize(
        double extentsWidth,
        double extentsHeight,
        double currentViewWidth,
        double currentViewHeight) =>
        TextStyleAdjustCalculator.ComputeLocateFramedViewSize(extentsWidth, extentsHeight, currentViewWidth, currentViewHeight);

    private static bool ValidateDocumentForLocate(Document? document, out string message)
    {
        if (!TranslationSessionRegistry.IsDocumentAlive(document))
        {
            message = "目标图纸已关闭或不可用，无法定位。";
            return false;
        }

        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document))
        {
            message = "当前图纸正在执行其他 AutoCAD 命令，请先按 ESC 结束命令后再定位。";
            return false;
        }

        message = string.Empty;
        return true;
    }

    private static bool TryResolveLocateTarget(
        Transaction tx,
        Entity entity,
        string? currentLayout,
        out ObjectId highlightId,
        out Extents3d? extents,
        out string? layoutName,
        out string spaceLabel)
    {
        highlightId = entity.ObjectId;
        extents = TryGetEntityExtents(entity);
        layoutName = null;
        spaceLabel = string.Empty;

        // 1. 块属性（AttributeReference）：Owner 是 BlockReference，精确缩放至属性包围盒，同时高亮父块引用并解析父块所在空间
        if (entity is AttributeReference attRef && attRef.OwnerId.IsValid && !attRef.OwnerId.IsErased &&
            tx.GetObject(attRef.OwnerId, OpenMode.ForRead, false) is BlockReference parentBlockRef)
        {
            highlightId = parentBlockRef.ObjectId;
            if (!extents.HasValue)
            {
                extents = TryGetEntityExtents(parentBlockRef);
            }

            if (parentBlockRef.OwnerId.IsValid && !parentBlockRef.OwnerId.IsErased &&
                tx.GetObject(parentBlockRef.OwnerId, OpenMode.ForRead, false) is BlockTableRecord parentSpace)
            {
                ResolveLayoutMetadata(tx, parentSpace, out layoutName, out spaceLabel);
            }
            return true;
        }

        if (!entity.OwnerId.IsValid || entity.OwnerId.IsErased)
        {
            return extents.HasValue;
        }

        if (tx.GetObject(entity.OwnerId, OpenMode.ForRead, false) is not BlockTableRecord ownerBtr)
        {
            return extents.HasValue;
        }

        // 2. 模型空间或图纸空间布局实体
        if (ownerBtr.IsLayout)
        {
            ResolveLayoutMetadata(tx, ownerBtr, out layoutName, out spaceLabel);
            return true;
        }

        // 3. 图块定义内部静态文字：沿块引用链向上查找有效实例并应用 BlockTransform 变换至图纸坐标
        if (TryFindBlockInstanceChain(tx, ownerBtr, currentLayout, depth: 0, out var topBlockRef, out var combinedTransform, out var topSpaceBtr))
        {
            highlightId = topBlockRef.ObjectId;
            if (extents.HasValue)
            {
                try
                {
                    var transformed = extents.Value;
                    transformed.TransformBy(combinedTransform);
                    extents = transformed;
                }
                catch
                {
                    extents = TryGetEntityExtents(topBlockRef);
                }
            }
            else
            {
                extents = TryGetEntityExtents(topBlockRef);
            }

            ResolveLayoutMetadata(tx, topSpaceBtr, out layoutName, out var hostSpace);
            spaceLabel = string.IsNullOrWhiteSpace(ownerBtr.Name)
                ? hostSpace
                : $"{hostSpace} / 块:{ownerBtr.Name}";
            return true;
        }

        return false;
    }

    private static bool TryFindBlockInstanceChain(
        Transaction tx,
        BlockTableRecord blockDef,
        string? currentLayout,
        int depth,
        out BlockReference topBlockRef,
        out Matrix3d transform,
        out BlockTableRecord topSpaceBtr)
    {
        topBlockRef = null!;
        transform = Matrix3d.Identity;
        topSpaceBtr = null!;

        if (depth > 4)
        {
            return false;
        }

        var refIdList = new List<ObjectId>();
        try
        {
            var directRefs = blockDef.GetBlockReferenceIds(directOnly: true, forceValidity: true);
            if (directRefs is not null)
            {
                foreach (ObjectId rid in directRefs) refIdList.Add(rid);
            }
            // 动态块修改参数后会通过匿名 *U 块引用，需一并收集 GetAnonymousBlockIds() 下的实例
            if (blockDef.IsDynamicBlock)
            {
                foreach (ObjectId anonId in blockDef.GetAnonymousBlockIds())
                {
                    if (!anonId.IsValid || anonId.IsErased) continue;
                    if (tx.GetObject(anonId, OpenMode.ForRead, false) is BlockTableRecord anonBtr)
                    {
                        var anonRefs = anonBtr.GetBlockReferenceIds(directOnly: true, forceValidity: true);
                        if (anonRefs is not null)
                        {
                            foreach (ObjectId rid in anonRefs) refIdList.Add(rid);
                        }
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        if (refIdList.Count == 0)
        {
            return false;
        }

        // 优先选择位于当前活动布局中的块实例，避免无谓切布局
        BlockReference? fallbackRef = null;
        Matrix3d fallbackTransform = Matrix3d.Identity;
        BlockTableRecord? fallbackSpace = null;

        foreach (var refId in refIdList)
        {
            if (!refId.IsValid || refId.IsErased) continue;
            if (tx.GetObject(refId, OpenMode.ForRead, false) is not BlockReference br) continue;
            if (!br.OwnerId.IsValid || br.OwnerId.IsErased) continue;
            if (tx.GetObject(br.OwnerId, OpenMode.ForRead, false) is not BlockTableRecord owner) continue;

            if (owner.IsLayout)
            {
                ResolveLayoutMetadata(tx, owner, out var layName, out _);
                if (!string.IsNullOrWhiteSpace(currentLayout) &&
                    string.Equals(layName, currentLayout, StringComparison.OrdinalIgnoreCase))
                {
                    topBlockRef = br;
                    transform = br.BlockTransform;
                    topSpaceBtr = owner;
                    return true;
                }

                if (fallbackRef is null)
                {
                    fallbackRef = br;
                    fallbackTransform = br.BlockTransform;
                    fallbackSpace = owner;
                }
            }
            else if (TryFindBlockInstanceChain(tx, owner, currentLayout, depth + 1, out var outerRef, out var outerTransform, out var outerSpace))
            {
                var composed = outerTransform.PreMultiplyBy(Matrix3d.Identity) * br.BlockTransform;
                ResolveLayoutMetadata(tx, outerSpace, out var layName, out _);
                if (!string.IsNullOrWhiteSpace(currentLayout) &&
                    string.Equals(layName, currentLayout, StringComparison.OrdinalIgnoreCase))
                {
                    topBlockRef = outerRef;
                    transform = composed;
                    topSpaceBtr = outerSpace;
                    return true;
                }

                if (fallbackRef is null)
                {
                    fallbackRef = outerRef;
                    fallbackTransform = composed;
                    fallbackSpace = outerSpace;
                }
            }
        }

        if (fallbackRef is not null && fallbackSpace is not null)
        {
            topBlockRef = fallbackRef;
            transform = fallbackTransform;
            topSpaceBtr = fallbackSpace;
            return true;
        }

        return false;
    }

    private static void ResolveLayoutMetadata(Transaction tx, BlockTableRecord spaceBtr, out string? layoutName, out string displayLabel)
    {
        layoutName = null;
        displayLabel = "模型空间";

        if (string.Equals(spaceBtr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase))
        {
            layoutName = "Model";
            displayLabel = "模型空间";
            return;
        }

        if (spaceBtr.LayoutId.IsValid && tx.GetObject(spaceBtr.LayoutId, OpenMode.ForRead, false) is Layout layout &&
            !string.IsNullOrWhiteSpace(layout.LayoutName))
        {
            layoutName = layout.LayoutName;
            displayLabel = string.Equals(layoutName, "Model", StringComparison.OrdinalIgnoreCase)
                ? "模型空间"
                : $"布局:{layoutName}";
            return;
        }

        displayLabel = string.IsNullOrWhiteSpace(spaceBtr.Name) ? "当前空间" : spaceBtr.Name;
    }

    private static Extents3d? TryGetEntityExtents(Entity entity)
    {
        try
        {
            var ext = entity.GeometricExtents;
            if (IsFinite(ext.MinPoint) && IsFinite(ext.MaxPoint))
            {
                return ext;
            }
        }
        catch
        {
            // 空文字或零高度文字可能抛 eInvalidExtents，回退到插入点构造安全包围盒
        }

        Point3d? anchor = null;
        var fallbackSize = 5.0;
        switch (entity)
        {
            case DBText dt:
                anchor = dt.Position;
                fallbackSize = Math.Max(1.0, dt.Height * 4.0);
                break;
            case MText mt:
                anchor = mt.Location;
                fallbackSize = Math.Max(1.0, mt.TextHeight * 4.0);
                break;
            case BlockReference br:
                anchor = br.Position;
                fallbackSize = 10.0;
                break;
        }

        if (anchor.HasValue && IsFinite(anchor.Value))
        {
            var p = anchor.Value;
            return new Extents3d(
                new Point3d(p.X - fallbackSize, p.Y - fallbackSize, p.Z),
                new Point3d(p.X + fallbackSize, p.Y + fallbackSize, p.Z));
        }

        return null;
    }

    private static bool IsFinite(Point3d p) =>
        !double.IsNaN(p.X) && !double.IsInfinity(p.X) &&
        !double.IsNaN(p.Y) && !double.IsInfinity(p.Y) &&
        !double.IsNaN(p.Z) && !double.IsInfinity(p.Z);

    private static void ZoomEditorToExtents(Editor editor, Extents3d extents)
    {
        using var view = editor.GetCurrentView();
        var wcsToDcs = Matrix3d.PlaneToWorld(view.ViewDirection)
            .PreMultiplyBy(Matrix3d.Displacement(view.Target - Point3d.Origin))
            .PreMultiplyBy(Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target))
            .Inverse();

        var dcsExt = extents;
        dcsExt.TransformBy(wcsToDcs);
        var extW = Math.Max(0.1, dcsExt.MaxPoint.X - dcsExt.MinPoint.X);
        var extH = Math.Max(0.1, dcsExt.MaxPoint.Y - dcsExt.MinPoint.Y);

        var (framedW, framedH) = ComputeFramedViewSize(extW, extH, view.Width, view.Height);
        view.CenterPoint = new Point2d(
            (dcsExt.MinPoint.X + dcsExt.MaxPoint.X) * 0.5,
            (dcsExt.MinPoint.Y + dcsExt.MaxPoint.Y) * 0.5);
        view.Width = framedW;
        view.Height = framedH;
        editor.SetCurrentView(view);
    }

    private static bool TryResolveHandle(Database database, string? handleHex, out ObjectId id)
    {
        id = ObjectId.Null;
        if (string.IsNullOrWhiteSpace(handleHex))
        {
            return false;
        }

        try
        {
            var value = Convert.ToInt64(handleHex!.Trim(), 16);
            var handle = new Handle(value);
            return database.TryGetObjectId(handle, out id) && id.IsValid;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetCurrentLayoutNameSafe()
    {
        try
        {
            return LayoutManager.Current.CurrentLayout;
        }
        catch
        {
            return null;
        }
    }
}
