using System.Globalization;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CadTranslate;

/// <summary>
/// 工程图纸排版与定宽多行（MText）重排服务（V0.8.2）：
/// 1. 设计说明模式：将拆散的多行 DBText 段落重建为单个单栏定宽 MText（显式 ColumnType.NoColumns 并锁定 Width = 原段落总宽，
///    取正文群组中位字高作基准防止首行大字放大正文，同事务擦除旧行以支持单次 UNDO）；
/// 2. 普通文字模式：写回后基于真实 GeometricExtents 实测宽度自动收缩单行 WidthFactor / 字号并修正对齐锚点，解决英文过长重叠问题。
/// </summary>
public sealed class DesignNoteLayoutService
{
    public bool TryApplySingleDesignNote(
        Transaction transaction,
        Database database,
        TranslationTaskItem item,
        string content,
        LayoutSettings layout,
        out string? message,
        double? explicitHeightOverride = null)
    {
        message = null;
        if (CadTextAccess.HasSourceConflict(transaction, item.Snapshot))
        {
            message = "SOURCE_CHANGED";
            return false;
        }

        var dbObject = transaction.GetObject(item.Snapshot.ObjectId, OpenMode.ForWrite, false);
        var targetHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
            item.Snapshot.TextHeight, layout, explicitHeightOverride, out var lockHeight);
        switch (dbObject)
        {
            case MText mtext:
                try { mtext.ColumnType = ColumnType.NoColumns; } catch { }
                if (lockHeight)
                {
                    mtext.TextHeight = targetHeight;
                }
                double targetWidth;
                if (item.Snapshot.LayoutWidth > 0.01)
                {
                    targetWidth = item.Snapshot.LayoutWidth;
                    message = $"保持原定宽 {targetWidth:0.##} 自动换行";
                }
                else
                {
                    targetWidth = item.Snapshot.MeasuredWidth > item.Snapshot.TextHeight * 4.0
                        ? item.Snapshot.MeasuredWidth * 1.03
                        : Math.Max(item.Snapshot.TextHeight * 8.0, mtext.ActualWidth * 0.6);
                    message = $"原 MText 无定宽，已按原图实测宽设定定宽 {targetWidth:0.##} 自动换行";
                }
                mtext.Width = targetWidth;
                mtext.Contents = content;
                mtext.Width = targetWidth;
                mtext.RecordGraphicsModified(true);
                return true;

            case MLeader mleader:
                if (mleader.ContentType != ContentType.MTextContent)
                {
                    message = "UNSUPPORTED_MLEADER";
                    return false;
                }
                using (var leaderMText = mleader.MText)
                {
                    if (leaderMText is null)
                    {
                        message = "UNSUPPORTED_MLEADER";
                        return false;
                    }
                    if (lockHeight)
                    {
                        leaderMText.TextHeight = targetHeight;
                    }
                    leaderMText.Contents = content;
                    if (leaderMText.Width <= 0.01 && item.Snapshot.MeasuredWidth > item.Snapshot.TextHeight * 5.0)
                    {
                        leaderMText.Width = item.Snapshot.MeasuredWidth * 1.06;
                    }
                    mleader.MText = leaderMText;
                }
                mleader.RecordGraphicsModified(true);
                message = "多重引线定宽自动换行";
                return true;

            case Dimension dim:
                dim.DimensionText = content;
                if (lockHeight)
                {
                    try { dim.Dimtxt = targetHeight; } catch { }
                }
                dim.RecordGraphicsModified(true);
                message = "标注附注已更新";
                return true;

            case AttributeReference attRef:
                if (attRef.IsMTextAttribute)
                {
                    using var mt = attRef.MTextAttribute;
                    if (mt is not null)
                    {
                        if (lockHeight)
                        {
                            mt.TextHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
                                mt.TextHeight > 0.001 ? mt.TextHeight : item.Snapshot.TextHeight,
                                layout, explicitHeightOverride, out _);
                        }
                        mt.Contents = content;
                        if (mt.Width <= 0.01 && item.Snapshot.MeasuredWidth > item.Snapshot.TextHeight * 5.0)
                        {
                            mt.Width = item.Snapshot.MeasuredWidth * 1.05;
                        }
                        attRef.MTextAttribute = mt;
                        attRef.UpdateMTextAttribute();
                        attRef.RecordGraphicsModified(true);
                        message = "多行块属性定宽自动换行";
                        return true;
                    }
                }

                attRef.TextString = content;
                if (lockHeight)
                {
                    ApplyUserSingleLineStyle(database, attRef, item.Snapshot, layout, explicitHeightOverride);
                    message = $"字高锁定为 {targetHeight:0.##}";
                }
                else
                {
                    FitSingleLineEntity(database, attRef, item.Snapshot, content, layout, out message, explicitHeightOverride);
                }
                attRef.RecordGraphicsModified(true);
                return true;

            case DBText text:
                text.TextString = content;
                if (lockHeight)
                {
                    ApplyUserSingleLineStyle(database, text, item.Snapshot, layout, explicitHeightOverride);
                    message = $"字高锁定为 {targetHeight:0.##}";
                }
                else
                {
                    FitSingleLineEntity(database, text, item.Snapshot, content, layout, out message, explicitHeightOverride);
                }
                text.RecordGraphicsModified(true);
                return true;

            default:
                message = "UNSUPPORTED_TEXT_ENTITY";
                return false;
        }
    }

    /// <summary>
    /// 将多个拆散的单行/多行文字实体合并重建为单个单栏定宽 MText 实体：
    /// 1. 选取正文群组中位字高实体作为字体/字高/宽度因子基准，避免大字标题放大正文；
    /// 2. 显式设置 ColumnType.NoColumns 并在赋值前后锁定 mtext.Width = block.ColumnWidth，确保整体宽度严格一致；
    /// 3. 在同一事务中擦除旧实体，确保一次 UNDO 即可无损还原全部原对象。
    /// </summary>
    public bool TryApplyMergedMTextBlock(
        Transaction transaction,
        Database database,
        MergedParagraphBlock<TranslationTaskItem> block,
        string finalMTextContent,
        LayoutSettings layout,
        out string? message) =>
        TryApplyMergedMTextBlock(transaction, database, block, finalMTextContent, layout, out message, out _, out _, out _);

    public bool TryApplyMergedMTextBlock(
        Transaction transaction,
        Database database,
        MergedParagraphBlock<TranslationTaskItem> block,
        string finalMTextContent,
        LayoutSettings layout,
        out string? message,
        out string createdMTextHandle,
        out List<MergedSourceEntitySnapshot> sourceSnapshots,
        out string actualWrittenContents,
        double? explicitHeightOverride = null,
        bool separateBilingualLayer = false,
        string? targetLanguage = null)
    {
        message = null;
        createdMTextHandle = string.Empty;
        sourceSnapshots = new List<MergedSourceEntitySnapshot>();
        actualWrittenContents = finalMTextContent;
        if (block.Items.Count == 0)
        {
            message = "EMPTY_BLOCK";
            return false;
        }

        foreach (var srcItem in block.Items)
        {
            if (CadTextAccess.HasSourceConflict(transaction, srcItem.Snapshot))
            {
                message = $"组内对象 {srcItem.Snapshot.Handle} 原文已被修改，跳过整段重排。";
                return false;
            }
        }

        // 在擦除旧实体前采集完整快照，供“翻译历史”跨重启撤销还原使用
        foreach (var srcItem in block.Items)
        {
            var snap = CaptureSourceEntitySnapshot(transaction, srcItem.Snapshot);
            if (snap is not null)
            {
                sourceSnapshots.Add(snap);
            }
        }

        var anchorIndex = Math.Max(0, Math.Min(block.Items.Count - 1, block.BodyAnchorIndex));
        var anchorSnapshot = block.Items[anchorIndex].Snapshot;
        if (!anchorSnapshot.OwnerId.IsValid || anchorSnapshot.OwnerId.IsErased)
        {
            message = "无法定位原对象所属图纸空间。";
            return false;
        }

        if (transaction.GetObject(anchorSnapshot.OwnerId, OpenMode.ForWrite, false) is not BlockTableRecord ownerSpace)
        {
            message = "原对象所属容器不可写。";
            return false;
        }

        if (transaction.GetObject(anchorSnapshot.ObjectId, OpenMode.ForRead, false) is not Entity anchorEntity)
        {
            message = "无法读取段落基准实体。";
            return false;
        }

        var cos = Math.Cos(block.Rotation);
        var sin = Math.Sin(block.Rotation);
        var worldX = (block.AnchorU * cos) - (block.AnchorV * sin);
        var worldY = (block.AnchorU * sin) + (block.AnchorV * cos);
        var worldZ = anchorSnapshot.Z;

        var mtext = new MText();
        mtext.SetDatabaseDefaults(database);
        CopyCommonEntityProperties(anchorEntity, mtext);

        var anchorWidthFactor = 1.0;
        var baseHeight = Math.Max(0.1, anchorSnapshot.TextHeight);
        if (anchorEntity is DBText anchorDbText)
        {
            mtext.TextStyleId = anchorDbText.TextStyleId;
            baseHeight = anchorDbText.Height > 0.001 ? anchorDbText.Height : anchorSnapshot.TextHeight;
            try { mtext.Normal = anchorDbText.Normal; } catch { }
            anchorWidthFactor = anchorDbText.WidthFactor;
        }
        else if (anchorEntity is MText anchorMText)
        {
            mtext.TextStyleId = anchorMText.TextStyleId;
            baseHeight = anchorMText.TextHeight > 0.001 ? anchorMText.TextHeight : anchorSnapshot.TextHeight;
            try { mtext.Normal = anchorMText.Normal; } catch { }
        }
        mtext.Rotation = block.Rotation;

        mtext.TextHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
            baseHeight, layout, explicitHeightOverride, out var lockHeight);

        var lockedWidth = Math.Max(mtext.TextHeight * 4.0, block.ColumnWidth);

        try { mtext.ColumnType = ColumnType.NoColumns; } catch { }
        mtext.Attachment = block.UseCenterAlignment ? AttachmentPoint.TopCenter : AttachmentPoint.TopLeft;
        mtext.Location = new Point3d(worldX, worldY, worldZ);
        mtext.Width = lockedWidth;
        mtext.LineSpacingStyle = LineSpacingStyle.AtLeast;
        mtext.LineSpacingFactor = Math.Max(0.80, Math.Min(2.0, block.LineSpacingFactor));

        var formattedContents = ApplyWidthFactorOverrideIfNeeded(finalMTextContent, anchorWidthFactor);
        mtext.Contents = formattedContents;
        mtext.Width = lockedWidth;

        ownerSpace.AppendEntity(mtext);
        transaction.AddNewlyCreatedDBObject(mtext, true);

        // 附加到数据库后再次确认单栏定宽，防止 AutoCAD 默认样式覆盖 Width
        try { mtext.ColumnType = ColumnType.NoColumns; } catch { }
        mtext.Width = lockedWidth;

        // 仅当用户未显式锁定字高（默认缩放比例 1 且未手动改字高）时，才在超高严重时温和微调字号
        if (!lockHeight)
        {
            try
            {
                var actualHeight = mtext.ActualHeight;
                var minScale = Math.Max(0.55, Math.Min(1.0, layout.MTextMinimumScale));
                if (actualHeight > 0.01 &&
                    block.BlockHeight > mtext.TextHeight * 2.2 &&
                    actualHeight > block.BlockHeight * 1.75 &&
                    minScale < 0.99)
                {
                    var desiredScale = Math.Sqrt((block.BlockHeight * 1.55) / actualHeight);
                    var appliedScale = Math.Max(minScale, Math.Min(0.96, desiredScale));
                    mtext.TextHeight *= appliedScale;
                    mtext.Width = lockedWidth;
                }
            }
            catch
            {
                // Ignore ActualHeight measurement issues on unusual font styles.
            }
        }

        // 保留超链接：从被合并的原实体中取第一个带超链接（PE_URL 扩展数据）的对象复制到新 MText。
        // 只复制超链接，不复制其他第三方扩展数据，避免天正/TSSD 等插件把新 MText 误识别为其专有对象。
        CopyFirstHyperlink(transaction, block, mtext);

        if (separateBilingualLayer)
        {
            var anchorLayer = anchorEntity.Layer ?? anchorSnapshot.Layer;
            var (_, dstTextLayer) = BilingualLayerNaming.BuildLayerPair(anchorLayer, targetLanguage ?? "en");
            BilingualLayerService.EnsureDerivedLayer(transaction, database, anchorLayer, dstTextLayer, layout.BilingualTranslatedLayerColorIndex);
            mtext.Layer = dstTextLayer;
            if (layout.BilingualTranslatedLayerColorIndex >= 1 && layout.BilingualTranslatedLayerColorIndex <= 255)
            {
                try { mtext.ColorIndex = 256; } catch { }
            }
            if (layout.OffsetTranslatedLayerVertically)
            {
                var off = Math.Max(block.BlockHeight, mtext.TextHeight) + mtext.TextHeight * 0.5;
                var dx = Math.Sin(block.Rotation) * off;
                var dy = -Math.Cos(block.Rotation) * off;
                try { mtext.TransformBy(Matrix3d.Displacement(new Vector3d(dx, dy, 0))); } catch { }
            }

            foreach (var srcItem in block.Items)
            {
                if (srcItem.Snapshot.ObjectId.IsValid && !srcItem.Snapshot.ObjectId.IsErased &&
                    transaction.GetObject(srcItem.Snapshot.ObjectId, OpenMode.ForWrite, false) is Entity srcEnt)
                {
                    var origItemLayer = srcEnt.Layer ?? srcItem.Snapshot.Layer;
                    var (srcTextLayer, _) = BilingualLayerNaming.BuildLayerPair(origItemLayer, targetLanguage ?? "en");
                    BilingualLayerService.EnsureDerivedLayer(transaction, database, origItemLayer, srcTextLayer, 0);
                    srcEnt.Layer = srcTextLayer;
                    srcEnt.RecordGraphicsModified(true);
                }
            }
        }
        else
        {
            foreach (var srcItem in block.Items)
            {
                if (srcItem.Snapshot.ObjectId.IsValid && !srcItem.Snapshot.ObjectId.IsErased)
                {
                    var oldObj = transaction.GetObject(srcItem.Snapshot.ObjectId, OpenMode.ForWrite, false);
                    oldObj.Erase(true);
                }
            }
        }

        mtext.RecordGraphicsModified(true);

        createdMTextHandle = mtext.Handle.ToString();
        actualWrittenContents = mtext.Contents ?? formattedContents;
        message = $"已将 {block.Items.Count} 个实体整合为定宽 MText（总宽 {lockedWidth:0.##}）";
        return true;
    }

    private static MergedSourceEntitySnapshot? CaptureSourceEntitySnapshot(Transaction transaction, CadTextSnapshot snap)
    {
        try
        {
            if (!snap.ObjectId.IsValid || snap.ObjectId.IsErased)
            {
                return null;
            }

            var ownerHandle = snap.OwnerId.IsValid ? snap.OwnerId.Handle.ToString() : string.Empty;
            var obj = transaction.GetObject(snap.ObjectId, OpenMode.ForRead, false);
            if (obj is DBText text)
            {
                return new MergedSourceEntitySnapshot
                {
                    Handle = snap.Handle,
                    OwnerHandle = ownerHandle,
                    ObjectType = "DBText",
                    Layer = text.Layer ?? snap.Layer,
                    TextStyle = text.TextStyleName ?? snap.TextStyle,
                    ColorIndex = (short)text.ColorIndex,
                    SourceContent = text.TextString ?? snap.SourceContent,
                    PosX = text.Position.X,
                    PosY = text.Position.Y,
                    PosZ = text.Position.Z,
                    AlignX = text.AlignmentPoint.X,
                    AlignY = text.AlignmentPoint.Y,
                    AlignZ = text.AlignmentPoint.Z,
                    HorizontalMode = (int)text.HorizontalMode,
                    VerticalMode = (int)text.VerticalMode,
                    Height = text.Height,
                    Rotation = text.Rotation,
                    WidthFactor = text.WidthFactor
                };
            }

            if (obj is MText mtext)
            {
                return new MergedSourceEntitySnapshot
                {
                    Handle = snap.Handle,
                    OwnerHandle = ownerHandle,
                    ObjectType = "MText",
                    Layer = mtext.Layer ?? snap.Layer,
                    TextStyle = mtext.TextStyleName ?? snap.TextStyle,
                    ColorIndex = (short)mtext.ColorIndex,
                    SourceContent = mtext.Contents ?? snap.SourceContent,
                    PosX = mtext.Location.X,
                    PosY = mtext.Location.Y,
                    PosZ = mtext.Location.Z,
                    Height = mtext.TextHeight,
                    Rotation = mtext.Rotation,
                    LayoutWidth = mtext.Width,
                    LineSpacingFactor = mtext.LineSpacingFactor,
                    Attachment = (int)mtext.Attachment
                };
            }
        }
        catch
        {
            // Ignore snapshot read failures on unusual entities.
        }

        return null;
    }

    internal static void ApplyUserSingleLineStyle(
        Database database,
        DBText text,
        CadTextSnapshot snapshot,
        LayoutSettings? layout,
        double? explicitHeightOverride = null)
    {
        var targetH = TextStyleAdjustCalculator.ResolveFinalHeight(
            snapshot.TextHeight > 0.001 ? snapshot.TextHeight : text.Height,
            layout,
            explicitHeightOverride,
            out _);
        text.Height = targetH;
        AdjustDbTextAlignmentSafe(text, database);
    }

    internal static void FitSingleLineEntity(
        Database database,
        DBText text,
        CadTextSnapshot snapshot,
        string content,
        LayoutSettings layout,
        out string message,
        double? explicitHeightOverride = null)
    {
        var origWidthFactor = snapshot.WidthFactor > 0.05 ? snapshot.WidthFactor : 1.0;
        var origHeight = TextStyleAdjustCalculator.ResolveFinalHeight(
            snapshot.TextHeight > 0.001 ? snapshot.TextHeight : text.Height,
            layout,
            explicitHeightOverride,
            out var lockHeight);
        text.Height = origHeight;

        double ratio;
        var hasCellConstraint = snapshot.CellInnerWidth > 0.01;
        var allowedMaxWidth = hasCellConstraint
            ? Math.Max(origHeight * 0.9, snapshot.CellInnerWidth * 0.92)
            : snapshot.MeasuredWidth * 1.06;

        if ((hasCellConstraint || snapshot.MeasuredWidth > 0.01) &&
            CadTextAccess.TryMeasureLocalBounds(text, text.Rotation, out _, out _, out _, out _, out var newWidth, out _) &&
            newWidth > 0.01)
        {
            ratio = allowedMaxWidth / newWidth;
        }
        else
        {
            var sourceVisual = CadTextFilter.EstimateVisualWidth(snapshot.SourceContent, false);
            var targetVisual = CadTextFilter.EstimateVisualWidth(content, false);
            var baseVisual = hasCellConstraint
                ? Math.Max(sourceVisual, (snapshot.CellInnerWidth * 0.90) / Math.Max(0.1, origHeight))
                : sourceVisual * 1.06;
            ratio = baseVisual / Math.Max(1.0, targetVisual);
        }

        if (ratio >= 0.98)
        {
            AdjustDbTextAlignmentSafe(text, database);
            message = lockHeight ? $"字高锁定为 {origHeight:0.##}，宽度因子保持不变" : "未超宽，保持当前字号与宽度因子";
            return;
        }

        var minWfScale = Math.Max(0.50, Math.Min(1.0, layout.DbTextMinimumWidthFactorScale));
        var wfScale = Math.Max(minWfScale, ratio);
        if (wfScale < 0.98)
        {
            text.WidthFactor = origWidthFactor * wfScale;
        }

        // 若用户在“字高调节”中指定了固定字高/非 1 缩放比例，或在校对窗口手动指定了字高，严格锁定字高不再自动缩小！
        if (lockHeight)
        {
            text.Height = origHeight;
            message = $"字高已锁定为 {origHeight:0.##}，宽度因子×{wfScale:0.##}";
            AdjustDbTextAlignmentSafe(text, database);
            return;
        }

        var remainingRatio = ratio / wfScale;
        var minHeightScale = Math.Max(0.48, Math.Min(1.0, layout.DbTextMinimumScale));
        if (remainingRatio < 0.96)
        {
            var heightScale = Math.Max(minHeightScale, remainingRatio);
            text.Height = origHeight * heightScale;
            message = $"宽度因子×{wfScale:0.##}，字号×{heightScale:0.##}";
        }
        else
        {
            message = $"宽度因子×{wfScale:0.##}，字号保持不变";
        }

        AdjustDbTextAlignmentSafe(text, database);
    }

    internal static void FitNormalMText(MText mtext, CadTextSnapshot snapshot, string content, LayoutSettings layout)
    {
        var hasCellConstraint = snapshot.CellInnerWidth > 0.01;
        if (!hasCellConstraint && (mtext.Width > 0.01 || snapshot.MeasuredWidth <= 0.01))
        {
            return;
        }

        try
        {
            var newWidth = mtext.ActualWidth;
            if (hasCellConstraint)
            {
                var safeCellWidth = Math.Max(snapshot.TextHeight * 1.5, snapshot.CellInnerWidth * 0.92);
                if (mtext.Width <= 0.01 && newWidth > safeCellWidth)
                {
                    if (RuntimeCompatibility.Contains(content, " ", StringComparison.Ordinal) &&
                        snapshot.CellInnerHeight >= snapshot.TextHeight * 2.0)
                    {
                        try { mtext.ColumnType = ColumnType.NoColumns; } catch { }
                        mtext.Width = safeCellWidth;
                    }
                    else if (!RuntimeCompatibility.Contains(content, @"\W", StringComparison.OrdinalIgnoreCase))
                    {
                        var wfScale = Math.Max(0.55, Math.Min(0.95, safeCellWidth / newWidth));
                        mtext.Contents = ApplyWidthFactorOverrideIfNeeded(content, wfScale, isRelative: true);
                    }
                }

                // 定宽 MText 在假表格单元格内若高度明显溢出，则按 MTextMinimumScale 温和微调字号
                if (snapshot.CellInnerHeight > 0.01 && mtext.ActualHeight > snapshot.CellInnerHeight * 1.08)
                {
                    var minScale = Math.Max(0.55, Math.Min(1.0, layout.MTextMinimumScale));
                    if (minScale < 0.99)
                    {
                        var hScale = Math.Max(minScale, Math.Min(0.95, (snapshot.CellInnerHeight * 0.94) / mtext.ActualHeight));
                        mtext.TextHeight *= hScale;
                    }
                }
                return;
            }

            if (newWidth <= snapshot.MeasuredWidth * 1.28)
            {
                return;
            }

            var isOriginallyMultiLine = snapshot.OriginalHeight > snapshot.TextHeight * 1.75 ||
                                        RuntimeCompatibility.Contains(snapshot.SourceContent, @"\P", StringComparison.Ordinal);
            var isLongSentence = newWidth > snapshot.TextHeight * 14.0 &&
                                 RuntimeCompatibility.Contains(content, " ", StringComparison.Ordinal);

            if (isOriginallyMultiLine || isLongSentence)
            {
                try { mtext.ColumnType = ColumnType.NoColumns; } catch { }
                mtext.Width = Math.Max(snapshot.TextHeight * 6.0, snapshot.MeasuredWidth * 1.15);
            }
            else if (!RuntimeCompatibility.Contains(content, @"\W", StringComparison.OrdinalIgnoreCase))
            {
                var wfScale = Math.Max(0.68, Math.Min(0.92, (snapshot.MeasuredWidth * 1.12) / newWidth));
                mtext.Contents = ApplyWidthFactorOverrideIfNeeded(content, wfScale, isRelative: true);
            }
        }
        catch
        {
            // Ignore layout measurement failures on non-standard MText.
        }
    }

    private const string HyperlinkRegApp = "PE_URL";

    private static void CopyFirstHyperlink(Transaction transaction, MergedParagraphBlock<TranslationTaskItem> block, MText target)
    {
        try
        {
            foreach (var srcItem in block.Items)
            {
                if (!srcItem.Snapshot.ObjectId.IsValid || srcItem.Snapshot.ObjectId.IsErased) continue;
                if (transaction.GetObject(srcItem.Snapshot.ObjectId, OpenMode.ForRead, false) is not Entity source) continue;
                using var rb = source.GetXDataForApplication(HyperlinkRegApp);
                if (rb is null) continue;
                target.XData = rb;
                return;
            }
        }
        catch
        {
            // 超链接复制失败不影响翻译结果写回。
        }
    }

    private static string ApplyWidthFactorOverrideIfNeeded(string content, double widthFactor, bool isRelative = false)
    {
        if (widthFactor >= 0.96 || widthFactor <= 0.35 || string.IsNullOrWhiteSpace(content))
        {
            return content;
        }

        if (RuntimeCompatibility.Contains(content, @"\W", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }

        var factorStr = widthFactor.ToString("0.##", CultureInfo.InvariantCulture);
        return isRelative ? $@"{{\W{factorStr}x;{content}}}" : $@"{{\W{factorStr};{content}}}";
    }

    private static void CopyCommonEntityProperties(Entity source, Entity target)
    {
        try { target.Layer = source.Layer; } catch { }
        try { target.Color = source.Color; } catch { }
        try { target.Linetype = source.Linetype; } catch { }
        try { target.LinetypeScale = source.LinetypeScale; } catch { }
        try { target.LineWeight = source.LineWeight; } catch { }
    }

    internal static void AdjustDbTextAlignmentSafe(DBText text, Database database)
    {
        try
        {
            if (text.HorizontalMode != TextHorizontalMode.TextLeft ||
                text.VerticalMode != TextVerticalMode.TextBase)
            {
                text.AdjustAlignment(database);
            }
        }
        catch
        {
            // Ignore AdjustAlignment errors on transient or unsupported entities.
        }
    }
}
