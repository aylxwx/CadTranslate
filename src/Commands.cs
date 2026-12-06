using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using System.Diagnostics;

namespace CadTranslate;

public sealed class Commands
{
    [CommandMethod("CADTRANSLATE", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public void Translate()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        var settings = AppSettings.Load();
        var ids = SelectTranslatableTextEntities(document, settings.Translation, "\n未选择可翻译文字。");
        if (ids.Count == 0) return;

        TranslationCoordinator.Run(document, ids, TranslationMode.NormalText);
    }

    [CommandMethod("CADTRANSLATENOTE", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public void TranslateDesignNotes()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        var settings = AppSettings.Load();
        var ids = SelectTranslatableTextEntities(document, settings.Translation, "\n未选择设计说明文字。");
        if (ids.Count == 0) return;

        TranslationCoordinator.Run(document, ids, TranslationMode.DesignNote);
    }

    [CommandMethod("CADTRANSLATETABLE", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public void TranslateTable()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        var editor = document.Editor;
        var ids = FilterImpliedSelection(document, dbObj => dbObj is Table);
        if (ids.Count == 0)
        {
            var result = editor.GetSelection(new SelectionFilter(new[]
            {
                new TypedValue((int)DxfCode.Start, "ACAD_TABLE")
            }));
            if (result.Status != PromptStatus.OK)
            {
                editor.WriteMessage("\n未选择 AutoCAD 原生 TABLE。\n");
                return;
            }
            ids = result.Value.GetObjectIds().ToList();
        }
        else
        {
            ClearImpliedSelection(editor);
        }

        TableTranslationCoordinator.Run(document, ids);
    }

    [CommandMethod("CADTRANSLATEALL")]
    public void TranslateAllFiltered()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        BatchTranslationWindow.ShowDialogWindow(document, selectBatchTab: false);
    }

    [CommandMethod("CADTRANSLATEBATCH")]
    public void TranslateMultiDwgFolder()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        BatchTranslationWindow.ShowDialogWindow(document, selectBatchTab: true);
    }

    [CommandMethod("CADTRANSLATEEXPORT")]
    public void ExportReviewExcel()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        ExcelRoundtripWindow.ShowDialogWindow(document, focusImport: false);
    }

    [CommandMethod("CADTRANSLATEIMPORT")]
    public void ImportReviewExcel()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        ExcelRoundtripWindow.ShowDialogWindow(document, focusImport: true);
    }

    [CommandMethod("CADTRANSLATELAYER")]
    public void SwitchBilingualLayerMode()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        var pko = new PromptKeywordOptions("\n选择双语专层显示状态 [双语同显(B)/仅显译文(T)/仅显原文(S)] <仅显译文>: ");
        pko.Keywords.Add("Both", "B", "双语同显(B)");
        pko.Keywords.Add("Translated", "T", "仅显译文(T)");
        pko.Keywords.Add("Source", "S", "仅显原文(S)");
        pko.Keywords.Default = "Translated";
        pko.AllowNone = true;

        var res = document.Editor.GetKeywords(pko);
        if (res.Status != PromptStatus.OK && res.Status != PromptStatus.None)
        {
            return;
        }

        var mode = res.StringResult switch
        {
            "Both" => BilingualLayerViewModes.Both,
            "Source" => BilingualLayerViewModes.SourceOnly,
            _ => BilingualLayerViewModes.TranslatedOnly
        };

        var msg = BilingualLayerService.SwitchLayerVisibility(document, mode, allowActiveCommand: true);
        document.Editor.WriteMessage($"\n{AppVersionInfo.ProductName}：{msg}\n");
    }

    [CommandMethod("CADTRANSLATEQA")]
    public void ShowDrawingQa()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        DrawingQaWindow.ShowForDocument(document);
    }

    [CommandMethod("CADTRANSLATETM")]
    public void ShowTranslationMemory()
    {
        TranslationMemoryWindow.ShowDialogWindow();
    }

    [CommandMethod("CADTRANSLATEHISTORY")]
    public void ShowHistory()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        TranslationHistoryWindow.ShowForDocument(document);
    }

    [CommandMethod("CADTRANSLATESTYLE", CommandFlags.Modal | CommandFlags.UsePickSet)]
    public void AdjustTextStyle()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        TextStyleAdjustWindow.ShowForDocument(document);
    }

    [CommandMethod("CADTRANSLATECANCEL")]
    public void CancelActiveTranslation()
    {
        var document = Application.DocumentManager.MdiActiveDocument;
        if (document is null) return;

        var cancelled = TranslationSessionRegistry.CancelForDocument(document, "用户执行 CADTRANSLATECANCEL 中止了当前图纸的翻译任务。");
        document.Editor.WriteMessage(cancelled > 0
            ? $"\n已发送中止信号，共停止 {cancelled} 个进行中的翻译任务。\n"
            : "\n当前图纸没有正在执行的后台翻译任务。\n");
    }

    [CommandMethod("CADTRANSLATELANG")]
    public void SwitchLanguage()
    {
        LanguageSwitchWindow.ShowDialogWindow();
    }

    [CommandMethod("CADTRANSLATESTD")]
    public void SwitchDrawingStandard()
    {
        LanguageSwitchWindow.ShowDialogWindow();
    }

    [CommandMethod("CADTRANSLATECONFIG")]
    public void ShowConfig()
    {
        TranslationSettingsWindow.ShowDialogWindow();
    }

    [CommandMethod("CADTRANSLATEGLOSSARY")]
    public void ShowGlossary()
    {
        GlossaryManagementWindow.ShowDialogWindow();
    }

    [CommandMethod("CADTRANSLATELOG")]
    public void OpenLogDirectory()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadTranslate", "logs");
        Directory.CreateDirectory(directory);
        Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
    }

    [CommandMethod("CADTRANSLATEABOUT")]
    public void About()
    {
        Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
            $"\n{AppVersionInfo.ProductName} V{AppVersionInfo.Version} | {AppVersionInfo.SupportedAutoCadRange}" +
            "\n面向建筑工程设计图纸：支持 DBText、MText、多重引线（MLeader）、块属性（Attribute）、标注附注、设计说明定宽换行与原生 TABLE 安全翻译。\n");
        AboutWindow.ShowDialogWindow();
    }

    private static List<ObjectId> SelectTranslatableTextEntities(
        Document document,
        TranslationSettings settings,
        string emptyMessage)
    {
        var editor = document.Editor;
        var dxfTypes = new List<string> { "TEXT", "MTEXT" };
        if (settings.IncludeMLeaders) dxfTypes.Add("MULTILEADER");
        if (settings.IncludeBlockAttributes || settings.PenetrateBlockDefinitions) dxfTypes.Add("INSERT");
        if (settings.IncludeDimensions) dxfTypes.Add("DIMENSION");

        var impliedIds = FilterImpliedSelection(document, dbObj => IsSupportedTextEntity(dbObj, settings));
        if (impliedIds.Count > 0)
        {
            ClearImpliedSelection(editor);
            return impliedIds;
        }

        var filter = new SelectionFilter(new[]
        {
            new TypedValue((int)DxfCode.Start, string.Join(",", dxfTypes))
        });
        var result = editor.GetSelection(filter);
        if (result.Status != PromptStatus.OK)
        {
            editor.WriteMessage(emptyMessage + "\n");
            return new List<ObjectId>();
        }

        return result.Value.GetObjectIds().ToList();
    }

    private static List<ObjectId> FilterImpliedSelection(Document document, Func<DBObject, bool> predicate)
    {
        var implied = document.Editor.SelectImplied();
        if (implied.Status != PromptStatus.OK || implied.Value is null || implied.Value.Count == 0)
        {
            return new List<ObjectId>();
        }

        var matched = new List<ObjectId>();
        using var transaction = document.Database.TransactionManager.StartTransaction();
        foreach (var id in implied.Value.GetObjectIds())
        {
            if (!id.IsValid || id.IsErased) continue;
            var obj = transaction.GetObject(id, OpenMode.ForRead, false);
            if (obj is not null && predicate(obj))
            {
                matched.Add(id);
            }
        }
        transaction.Commit();
        return matched;
    }

    private static bool IsSupportedTextEntity(DBObject obj, TranslationSettings settings) => obj switch
    {
        DBText or MText => true,
        Table => false, // Table 继承自 BlockReference，必须先排除，避免 PickFirst 预选表格被文字命令误收
        MLeader => settings.IncludeMLeaders,
        BlockReference => settings.IncludeBlockAttributes || settings.PenetrateBlockDefinitions,
        Dimension => settings.IncludeDimensions,
        _ => false
    };

    private static void ClearImpliedSelection(Editor editor)
    {
        try
        {
            editor.SetImpliedSelection(Array.Empty<ObjectId>());
        }
        catch
        {
            // Ignore if pickfirst cannot be cleared.
        }
    }
}
