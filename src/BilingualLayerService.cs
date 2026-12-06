using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CadTranslate;

/// <summary>
/// 双语独立图层克隆写回与三态显隐切换执行器（兼容 AutoCAD 2018–2026）：
/// - 原文零改动移入 &lt;BaseLayer&gt;_SRC，译文克隆实体放入 &lt;BaseLayer&gt;_&lt;LANG&gt;，绝不误隐藏墙线/轴网等图形；
/// - 兼容 DBText、MText、MLeader、Dimension、块属性（生成独立同位文字）与原生 TABLE 整表克隆。
/// </summary>
public static class BilingualLayerService
{
    public static string EnsureDerivedLayer(
        Transaction transaction,
        Database database,
        string referenceLayerName,
        string targetLayerName,
        int overrideColorIndex = 0)
    {
        var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        if (layerTable.Has(targetLayerName))
        {
            var existingId = layerTable[targetLayerName];
            if (transaction.GetObject(existingId, OpenMode.ForRead, false) is LayerTableRecord existingRec &&
                (existingRec.IsOff || existingRec.IsFrozen))
            {
                existingRec.UpgradeOpen();
                existingRec.IsOff = false;
                if (existingRec.IsFrozen && existingId != database.Clayer)
                {
                    try { existingRec.IsFrozen = false; } catch { }
                }
            }
            return targetLayerName;
        }

        LayerTableRecord? refLayer = null;
        if (!string.IsNullOrWhiteSpace(referenceLayerName) && layerTable.Has(referenceLayerName))
        {
            refLayer = transaction.GetObject(layerTable[referenceLayerName], OpenMode.ForRead, false) as LayerTableRecord;
        }

        layerTable.UpgradeOpen();
        var record = new LayerTableRecord
        {
            Name = targetLayerName,
            IsOff = false,
            IsFrozen = false,
            IsLocked = false
        };

        if (refLayer is not null)
        {
            try { record.Color = refLayer.Color; } catch { }
            try { record.LinetypeObjectId = refLayer.LinetypeObjectId; } catch { }
            try { record.LineWeight = refLayer.LineWeight; } catch { }
            try { record.IsPlottable = refLayer.IsPlottable; } catch { }
        }

        if (overrideColorIndex >= 1 && overrideColorIndex <= 255)
        {
            try
            {
                record.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)overrideColorIndex);
            }
            catch { }
        }

        layerTable.Add(record);
        transaction.AddNewlyCreatedDBObject(record, true);
        return targetLayerName;
    }

    public static bool TryWriteSingleEntityToSeparateLayer(
        Transaction transaction,
        Database database,
        CadTextSnapshot snapshot,
        string translatedContent,
        string targetLanguage,
        LayoutSettings layout,
        double? explicitHeightOverride,
        out string createdTranslatedHandle,
        out string translatedLayerName,
        out string originalLayerName,
        out string actualWrittenText,
        out string? error)
    {
        createdTranslatedHandle = string.Empty;
        translatedLayerName = string.Empty;
        originalLayerName = snapshot.Layer;
        actualWrittenText = translatedContent;
        error = null;

        var srcObject = transaction.GetObject(snapshot.ObjectId, OpenMode.ForWrite, false);
        if (srcObject is not Entity srcEntity)
        {
            error = "原对象不是有效的图形实体。";
            return false;
        }

        originalLayerName = srcEntity.Layer ?? snapshot.Layer;
        if (BilingualLayerNaming.IsSourceTextLayer(originalLayerName) ||
            BilingualLayerNaming.IsTranslatedTextLayer(originalLayerName))
        {
            error = $"对象已位于双语专层 [{originalLayerName}]，已跳过以防重复克隆或污染原文层。";
            return false;
        }

        var (srcTextLayer, dstTextLayer) = BilingualLayerNaming.BuildLayerPair(originalLayerName, targetLanguage);
        EnsureDerivedLayer(transaction, database, originalLayerName, srcTextLayer, overrideColorIndex: 0);
        EnsureDerivedLayer(transaction, database, originalLayerName, dstTextLayer, layout.BilingualTranslatedLayerColorIndex);

        // 若目标译文专层已被用户手动锁定，提前明确报错，避免写入阶段半途失败
        var ltCheck = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        if (ltCheck.Has(dstTextLayer) &&
            transaction.GetObject(ltCheck[dstTextLayer], OpenMode.ForRead, false) is LayerTableRecord dstRec &&
            dstRec.IsLocked)
        {
            error = $"译文专层 [{dstTextLayer}] 已锁定，请先解锁后再翻译。";
            return false;
        }
        translatedLayerName = dstTextLayer;

        // 块属性特殊处理：AttributeReference 拥有独立 Layer（改属性图层不会移动父图块），将原属性移入 *_SRC，同时在所属空间同位创建独立译文文字
        if (srcEntity is AttributeReference attRef)
        {
            ObjectId hostSpaceId = database.CurrentSpaceId;
            if (attRef.OwnerId.IsValid &&
                transaction.GetObject(attRef.OwnerId, OpenMode.ForRead, false) is BlockReference parentBlock &&
                parentBlock.OwnerId.IsValid)
            {
                hostSpaceId = parentBlock.OwnerId;
            }

            if (transaction.GetObject(hostSpaceId, OpenMode.ForWrite, false) is not BlockTableRecord hostSpace)
            {
                error = "无法打开块属性所属图纸空间。";
                return false;
            }

            attRef.Layer = srcTextLayer;
            attRef.RecordGraphicsModified(true);

            var standalone = CreateStandaloneTextFromAttribute(database, attRef, dstTextLayer);
            if (layout.BilingualTranslatedLayerColorIndex >= 1 && layout.BilingualTranslatedLayerColorIndex <= 255)
            {
                try { standalone.ColorIndex = 256; } catch { }
            }
            if (layout.OffsetTranslatedLayerVertically)
            {
                var offsetDist = Math.Max(snapshot.MeasuredHeight, attRef.Height) + Math.Max(0.3, attRef.Height * 0.35);
                OffsetAlongReadingDownward(standalone, attRef.Rotation, offsetDist);
            }
            hostSpace.AppendEntity(standalone);
            transaction.AddNewlyCreatedDBObject(standalone, true);

            var cloneSnap = CadTextAccess.Read(transaction, standalone.ObjectId);
            if (cloneSnap is not null)
            {
                var enrichedAttrClone = cloneSnap with
                {
                    MeasuredWidth = snapshot.MeasuredWidth,
                    MeasuredHeight = snapshot.MeasuredHeight,
                    CellInnerWidth = snapshot.CellInnerWidth,
                    CellInnerHeight = snapshot.CellInnerHeight,
                    CellKey = snapshot.CellKey
                };
                CadTextAccess.Write(transaction, database, enrichedAttrClone, translatedContent, layout, explicitHeightOverride);
                actualWrittenText = CadTextAccess.Read(transaction, standalone.ObjectId)?.SourceContent ?? translatedContent;
            }

            standalone.RecordGraphicsModified(true);
            createdTranslatedHandle = standalone.Handle.ToString();
            return true;
        }

        if (!snapshot.OwnerId.IsValid ||
            transaction.GetObject(snapshot.OwnerId, OpenMode.ForWrite, false) is not BlockTableRecord ownerSpace)
        {
            error = "无法定位原文字所属空间容器。";
            return false;
        }

        // 1. 将原实体安全移入 <BaseLayer>_SRC（内容、字高、坐标分毫不改）
        srcEntity.Layer = srcTextLayer;
        srcEntity.RecordGraphicsModified(true);

        // 2. 克隆副本放入 <BaseLayer>_<LANG> 并写入译文
        var cloned = (Entity)srcEntity.Clone();
        cloned.Layer = dstTextLayer;
        if (layout.BilingualTranslatedLayerColorIndex >= 1 && layout.BilingualTranslatedLayerColorIndex <= 255 &&
            cloned.ColorIndex != 0) // 保留 ByBlock(0) 实体在图块内的颜色继承
        {
            try { cloned.ColorIndex = 256; /* ByLayer 跟随译文专层颜色 */ } catch { }
        }
        if (layout.OffsetTranslatedLayerVertically)
        {
            var offsetDist = Math.Max(0.5, Math.Max(snapshot.MeasuredHeight, snapshot.TextHeight) + snapshot.TextHeight * 0.35);
            if (cloned is Dimension clonedDim)
            {
                // 标注不平移本体（防止引线与箭头脱离被测几何体），仅沿阅读下方微移标注文字位置
                try
                {
                    var dx = Math.Sin(snapshot.Rotation) * offsetDist;
                    var dy = -Math.Cos(snapshot.Rotation) * offsetDist;
                    clonedDim.TextPosition = new Point3d(clonedDim.TextPosition.X + dx, clonedDim.TextPosition.Y + dy, clonedDim.TextPosition.Z);
                }
                catch { }
            }
            else
            {
                OffsetAlongReadingDownward(cloned, snapshot.Rotation, offsetDist);
            }
        }

        ownerSpace.AppendEntity(cloned);
        transaction.AddNewlyCreatedDBObject(cloned, true);

        var clonedSnapshot = CadTextAccess.Read(transaction, cloned.ObjectId);
        if (clonedSnapshot is not null)
        {
            var enrichedCloneSnap = clonedSnapshot with
            {
                MeasuredWidth = snapshot.MeasuredWidth,
                MeasuredHeight = snapshot.MeasuredHeight,
                CellInnerWidth = snapshot.CellInnerWidth,
                CellInnerHeight = snapshot.CellInnerHeight,
                CellKey = snapshot.CellKey
            };
            CadTextAccess.Write(transaction, database, enrichedCloneSnap, translatedContent, layout, explicitHeightOverride);
            actualWrittenText = CadTextAccess.Read(transaction, cloned.ObjectId)?.SourceContent ?? translatedContent;
        }

        cloned.RecordGraphicsModified(true);
        createdTranslatedHandle = cloned.Handle.ToString();
        return true;
    }

    public static string SwitchLayerVisibility(Document document, string viewMode, bool allowActiveCommand = false)
    {
        if (!TranslationSessionRegistry.IsDocumentReadyForWrite(document, allowActiveCommand))
        {
            return "当前图纸正在执行其他命令，请先按 ESC 结束命令后再切换双语图层显示。";
        }

        var srcToggled = 0;
        var dstToggled = 0;
        var showSource = viewMode != BilingualLayerViewModes.TranslatedOnly;
        var showTranslated = viewMode != BilingualLayerViewModes.SourceOnly;

        try
        {
            using (document.LockDocument())
            using (var tx = document.Database.TransactionManager.StartTransaction())
            {
                var layerTable = (LayerTable)tx.GetObject(document.Database.LayerTableId, OpenMode.ForRead);
                var currentLayerId = document.Database.Clayer;

                foreach (ObjectId layerId in layerTable)
                {
                    if (!layerId.IsValid || layerId.IsErased) continue;
                    if (tx.GetObject(layerId, OpenMode.ForRead, false) is not LayerTableRecord rec) continue;

                    if (BilingualLayerNaming.IsSourceTextLayer(rec.Name))
                    {
                        var targetOff = !showSource && layerId != currentLayerId;
                        var needThaw = showSource && rec.IsFrozen && layerId != currentLayerId;
                        if (rec.IsOff != targetOff || needThaw)
                        {
                            rec.UpgradeOpen();
                            rec.IsOff = targetOff;
                            if (needThaw) { try { rec.IsFrozen = false; } catch { } }
                        }
                        srcToggled++;
                    }
                    else if (BilingualLayerNaming.IsTranslatedTextLayer(rec.Name))
                    {
                        var targetOff = !showTranslated && layerId != currentLayerId;
                        var needThaw = showTranslated && rec.IsFrozen && layerId != currentLayerId;
                        if (rec.IsOff != targetOff || needThaw)
                        {
                            rec.UpgradeOpen();
                            rec.IsOff = targetOff;
                            if (needThaw) { try { rec.IsFrozen = false; } catch { } }
                        }
                        dstToggled++;
                    }
                }

                tx.Commit();
            }

            try { document.Editor.Regen(); } catch { }

            if (srcToggled == 0 && dstToggled == 0)
            {
                return "当前图纸尚未生成双语专层（*_SRC / *_EN / *_ZH / *_RU）。请先将输出模式设为“双语分图层”并执行翻译。";
            }

            var label = viewMode switch
            {
                BilingualLayerViewModes.TranslatedOnly => "仅显译文（已隐藏 *_SRC 原文字专层，原图形线条不受影响）",
                BilingualLayerViewModes.SourceOnly => "仅显原文（已隐藏 *_EN/*_ZH/*_RU 译文专层）",
                _ => "双语同显（已同时开启原文专层与译文专层）"
            };
            return $"图层显示切换完成：{label}（涉及原文层 {srcToggled} 个、译文层 {dstToggled} 个）。";
        }
        catch (Exception ex)
        {
            return $"切换双语图层失败：{ex.Message}";
        }
    }

    private static Entity CreateStandaloneTextFromAttribute(Database database, AttributeReference attRef, string layerName)
    {
        if (attRef.IsMTextAttribute)
        {
            using var srcMt = attRef.MTextAttribute;
            if (srcMt is not null)
            {
                var mt = new MText();
                mt.SetDatabaseDefaults(database);
                mt.Layer = layerName;
                mt.TextStyleId = srcMt.TextStyleId;
                mt.Location = srcMt.Location;
                mt.Rotation = srcMt.Rotation;
                mt.TextHeight = srcMt.TextHeight > 0.001 ? srcMt.TextHeight : attRef.Height;
                mt.Width = srcMt.Width;
                mt.Attachment = srcMt.Attachment;
                mt.Contents = srcMt.Contents ?? string.Empty;
                return mt;
            }
        }

        var dt = new DBText();
        dt.SetDatabaseDefaults(database);
        dt.Layer = layerName;
        dt.TextStyleId = attRef.TextStyleId;
        dt.Position = attRef.Position;
        dt.Height = attRef.Height > 0.001 ? attRef.Height : 2.5;
        dt.Rotation = attRef.Rotation;
        dt.WidthFactor = attRef.WidthFactor > 0.05 ? attRef.WidthFactor : 1.0;
        dt.HorizontalMode = attRef.HorizontalMode;
        dt.VerticalMode = attRef.VerticalMode;
        if (dt.HorizontalMode != TextHorizontalMode.TextLeft || dt.VerticalMode != TextVerticalMode.TextBase)
        {
            dt.AlignmentPoint = attRef.AlignmentPoint;
        }
        dt.TextString = attRef.TextString ?? string.Empty;
        DesignNoteLayoutService.AdjustDbTextAlignmentSafe(dt, database);
        return dt;
    }

    private static void OffsetAlongReadingDownward(Entity entity, double rotation, double distance)
    {
        if (distance <= 0.001) return;
        // 阅读坐标系 -v 方向对应的世界坐标偏移向量：(sin θ, -cos θ, 0)
        var dx = Math.Sin(rotation) * distance;
        var dy = -Math.Cos(rotation) * distance;
        try
        {
            entity.TransformBy(Matrix3d.Displacement(new Vector3d(dx, dy, 0)));
        }
        catch
        {
            // Ignore transform issues on unusual dimension entities.
        }
    }
}
