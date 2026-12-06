using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadTranslate;

public sealed record DrawingLayerStat(
    string LayerName,
    int TextAndBlockCount,
    int TableCount,
    bool DefaultSelected);

public sealed record FullDrawingFilterOptions(
    bool IncludeModelSpace,
    bool IncludePaperLayouts,
    bool IncludePenetratedBlocks,
    bool IncludeNativeTables,
    ISet<string> AllowedLayers,
    string ProtectedKeywords);

public sealed record FullDrawingCollectionResult(
    IReadOnlyList<ObjectId> TextAndBlockIds,
    IReadOnlyList<ObjectId> TableIds,
    int SpaceCount);

/// <summary>
/// 当前图纸全空间（模型空间 + 全部图纸空间布局 Layout）智能过滤收集服务：
/// 支持按图层勾选过滤、跳过轴网/坐标层及双语管理专层，并联动现有协调器执行翻译。
/// </summary>
public static class FullDrawingTranslationService
{
    private static readonly string[] DefaultExcludedLayerKeywords =
    {
        "AXIS", "DOTE", "GRID", "轴线", "轴号", "DEFPOINTS", "VIEWPORT", "VPORT"
    };

    public static List<DrawingLayerStat> InspectDrawingLayers(Database database)
    {
        var counts = new Dictionary<string, (int TextCount, int TableCount)>(StringComparer.OrdinalIgnoreCase);

        using var tx = database.TransactionManager.StartTransaction();
        var inaccessibleLayers = CollectInaccessibleLayers(tx, database);
        var bt = (BlockTable)tx.GetObject(database.BlockTableId, OpenMode.ForRead);
        var spaces = DrawingQaService.CollectModelAndPaperSpaces(tx, database, bt);

        foreach (var (spaceId, _, _) in spaces)
        {
            if (tx.GetObject(spaceId, OpenMode.ForRead, false) is not BlockTableRecord btr) continue;
            foreach (ObjectId entId in btr)
            {
                if (!entId.IsValid || entId.IsErased) continue;
                if (tx.GetObject(entId, OpenMode.ForRead, false) is not Entity ent) continue;

                var layer = string.IsNullOrWhiteSpace(ent.Layer) ? "0" : ent.Layer.Trim();
                if (inaccessibleLayers.Contains(layer) ||
                    BilingualLayerNaming.IsSourceTextLayer(layer) ||
                    BilingualLayerNaming.IsTranslatedTextLayer(layer))
                {
                    continue;
                }

                if (ent is Table)
                {
                    counts.TryGetValue(layer, out var cur);
                    counts[layer] = (cur.TextCount, cur.TableCount + 1);
                }
                else if (ent is DBText or MText or MLeader or Dimension)
                {
                    counts.TryGetValue(layer, out var cur);
                    counts[layer] = (cur.TextCount + 1, cur.TableCount);
                }
                else if (ent is BlockReference br && BlockHasPotentialText(tx, br))
                {
                    counts.TryGetValue(layer, out var cur);
                    counts[layer] = (cur.TextCount + 1, cur.TableCount);
                }
            }
        }

        tx.Commit();

        return counts
            .OrderByDescending(kv => kv.Value.TextCount + kv.Value.TableCount)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var isExcludedByDefault = DefaultExcludedLayerKeywords.Any(kw =>
                    RuntimeCompatibility.Contains(kv.Key, kw, StringComparison.OrdinalIgnoreCase));
                return new DrawingLayerStat(
                    kv.Key,
                    kv.Value.TextCount,
                    kv.Value.TableCount,
                    DefaultSelected: !isExcludedByDefault);
            })
            .ToList();
    }

    public static FullDrawingCollectionResult CollectFilteredEntities(
        Database database,
        FullDrawingFilterOptions filter,
        TranslationSettings baseSettings)
    {
        var textIds = new List<ObjectId>();
        var tableIds = new List<ObjectId>();
        var scannedSpaces = 0;

        using var tx = database.TransactionManager.StartTransaction();
        var inaccessibleLayers = CollectInaccessibleLayers(tx, database);
        var bt = (BlockTable)tx.GetObject(database.BlockTableId, OpenMode.ForRead);
        var modelId = bt[BlockTableRecord.ModelSpace];
        var spaces = DrawingQaService.CollectModelAndPaperSpaces(tx, database, bt);

        foreach (var (spaceId, _, _) in spaces)
        {
            var isModel = spaceId == modelId;
            if (isModel && !filter.IncludeModelSpace) continue;
            if (!isModel && !filter.IncludePaperLayouts) continue;

            if (tx.GetObject(spaceId, OpenMode.ForRead, false) is not BlockTableRecord btr) continue;
            scannedSpaces++;

            foreach (ObjectId entId in btr)
            {
                if (!entId.IsValid || entId.IsErased) continue;
                if (tx.GetObject(entId, OpenMode.ForRead, false) is not Entity ent) continue;

                var layer = string.IsNullOrWhiteSpace(ent.Layer) ? "0" : ent.Layer.Trim();
                if (inaccessibleLayers.Contains(layer) ||
                    BilingualLayerNaming.IsSourceTextLayer(layer) ||
                    BilingualLayerNaming.IsTranslatedTextLayer(layer))
                {
                    continue;
                }

                if (filter.AllowedLayers.Count > 0 && !filter.AllowedLayers.Contains(layer))
                {
                    continue;
                }

                if (ent is Table)
                {
                    if (filter.IncludeNativeTables)
                    {
                        tableIds.Add(entId);
                    }
                    continue;
                }

                if (ent is DBText or MText)
                {
                    textIds.Add(entId);
                }
                else if (ent is MLeader && baseSettings.IncludeMLeaders)
                {
                    textIds.Add(entId);
                }
                else if (ent is Dimension && baseSettings.IncludeDimensions)
                {
                    textIds.Add(entId);
                }
                else if (ent is BlockReference && (baseSettings.IncludeBlockAttributes || filter.IncludePenetratedBlocks))
                {
                    textIds.Add(entId);
                }
            }
        }

        tx.Commit();
        return new FullDrawingCollectionResult(textIds, tableIds, scannedSpaces);
    }

    private static HashSet<string> CollectInaccessibleLayers(Transaction tx, Database database)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tx.GetObject(database.LayerTableId, OpenMode.ForRead, false) is not LayerTable lt) return blocked;
        foreach (ObjectId lid in lt)
        {
            if (!lid.IsValid || lid.IsErased) continue;
            if (tx.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord rec &&
                (rec.IsLocked || rec.IsFrozen || rec.IsOff))
            {
                blocked.Add(rec.Name ?? string.Empty);
            }
        }
        return blocked;
    }

    private static bool BlockHasPotentialText(Transaction tx, BlockReference br)
    {
        if (br.AttributeCollection is not null && br.AttributeCollection.Count > 0) return true;
        if (!br.BlockTableRecord.IsValid || br.BlockTableRecord.IsErased) return false;
        if (tx.GetObject(br.BlockTableRecord, OpenMode.ForRead, false) is not BlockTableRecord btr) return false;
        if (!CadTextAccess.IsSafePenetrableBlock(btr)) return false;
        foreach (ObjectId cid in btr)
        {
            if (!cid.IsValid || cid.IsErased) continue;
            var obj = tx.GetObject(cid, OpenMode.ForRead, false);
            if (obj is DBText or MText or MLeader) return true;
        }
        return false;
    }
}
