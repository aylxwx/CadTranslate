using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace CadTranslate;

/// <summary>
/// 零第三方依赖的原生 Excel (.xlsx / OOXML SpreadsheetML) 导出器：
/// 直接使用 .NET 内置 ZipArchive + XmlWriter 生成标准工作簿，
/// 支持冻结表头、全列自动筛选、深蓝样式表头、浅灰边框、多行自动换行与 UTF-8 完整兼容（Excel / WPS / LibreOffice）。
/// </summary>
public static class ExcelXlsxExporter
{
    private const string SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipsNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly string[] Headers =
    {
        "序号",
        "翻译时间",
        "状态",
        "对象类型",
        "图层",
        "句柄/位置",
        "语言方向",
        "翻译前内容",
        "翻译后内容"
    };

    private static readonly double[] ColumnWidths =
    {
        8, 19, 11, 18, 16, 16, 12, 48, 48
    };

    public static void ExportHistory(string filePath, IReadOnlyList<TranslationHistoryEntry> entries, string? sheetName = null)
    {
        var rows = new List<string[]>(entries.Count);
        var rowMutedFlags = new bool[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            rowMutedFlags[i] = string.Equals(entry.Status, HistoryEntryStatuses.Reverted, StringComparison.OrdinalIgnoreCase);
            rows.Add(new[]
            {
                (i + 1).ToString(CultureInfo.InvariantCulture),
                entry.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                HistoryEntryStatuses.GetDisplayName(entry.Status),
                entry.EntityType,
                entry.Layer,
                entry.LocationLabel,
                LanguagePairs.FormatShort(entry.SourceLanguage, entry.TargetLanguage),
                TranslationHistoryService.FormatForDisplay(entry.SourceContent, entry.SupportsMultiLine),
                TranslationHistoryService.FormatForDisplay(entry.CurrentTranslatedContent, entry.SupportsMultiLine)
            });
        }

        ExportTable(
            filePath,
            sheetName ?? "翻译历史",
            Headers,
            ColumnWidths,
            rows,
            centeredColumns: new HashSet<int> { 0, 1, 2, 5, 6 },
            mutedRows: rowMutedFlags);
    }

    /// <summary>
    /// 通用工程表格导出器（复用于翻译历史、离线审校往返表、图纸质检报告及多图批处理汇总报告）。
    /// </summary>
    public static void ExportTable(
        string filePath,
        string? sheetName,
        IReadOnlyList<string> headers,
        IReadOnlyList<double> columnWidths,
        IReadOnlyList<string[]> rows,
        ISet<int>? centeredColumns = null,
        IReadOnlyList<bool>? mutedRows = null)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir!);
        }

        var safeSheetName = SanitizeSheetName(sheetName);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteEntry(archive, "[Content_Types].xml", WriteContentTypes);
                WriteEntry(archive, "_rels/.rels", WriteRootRelationships);
                WriteEntry(archive, "xl/workbook.xml", w => WriteWorkbook(w, safeSheetName));
                WriteEntry(archive, "xl/_rels/workbook.xml.rels", WriteWorkbookRelationships);
                WriteEntry(archive, "xl/styles.xml", WriteStyles);
                WriteEntry(archive, "xl/worksheets/sheet1.xml", w => WriteGenericWorksheet(w, headers, columnWidths, rows, centeredColumns, mutedRows));
            }

            if (File.Exists(filePath))
            {
                File.Copy(tempPath, filePath, overwrite: true);
                File.Delete(tempPath);
            }
            else
            {
                File.Move(tempPath, filePath);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Ignore temp cleanup errors.
            }
        }
    }

    private static void WriteEntry(ZipArchive archive, string entryPath, Action<XmlWriter> writerAction)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            NewLineChars = "\n"
        };
        using var writer = XmlWriter.Create(stream, settings);
        writer.WriteStartDocument(standalone: true);
        writerAction(writer);
        writer.WriteEndDocument();
    }

    private static void WriteContentTypes(XmlWriter w)
    {
        w.WriteStartElement("Types", ContentTypesNs);
        WriteDefaultType(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultType(w, "xml", "application/xml");
        WriteOverrideType(w, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        WriteOverrideType(w, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
        WriteOverrideType(w, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
        w.WriteEndElement();
    }

    private static void WriteDefaultType(XmlWriter w, string ext, string contentType)
    {
        w.WriteStartElement("Default", ContentTypesNs);
        w.WriteAttributeString("Extension", ext);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void WriteOverrideType(XmlWriter w, string partName, string contentType)
    {
        w.WriteStartElement("Override", ContentTypesNs);
        w.WriteAttributeString("PartName", partName);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void WriteRootRelationships(XmlWriter w)
    {
        w.WriteStartElement("Relationships", PackageRelsNs);
        w.WriteStartElement("Relationship", PackageRelsNs);
        w.WriteAttributeString("Id", "rId1");
        w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        w.WriteAttributeString("Target", "xl/workbook.xml");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteWorkbook(XmlWriter w, string sheetName)
    {
        w.WriteStartElement("workbook", SpreadsheetNs);
        w.WriteAttributeString("xmlns", "r", null, RelationshipsNs);
        w.WriteStartElement("sheets", SpreadsheetNs);
        w.WriteStartElement("sheet", SpreadsheetNs);
        w.WriteAttributeString("name", sheetName);
        w.WriteAttributeString("sheetId", "1");
        w.WriteAttributeString("id", RelationshipsNs, "rId1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteWorkbookRelationships(XmlWriter w)
    {
        w.WriteStartElement("Relationships", PackageRelsNs);

        w.WriteStartElement("Relationship", PackageRelsNs);
        w.WriteAttributeString("Id", "rId1");
        w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet");
        w.WriteAttributeString("Target", "worksheets/sheet1.xml");
        w.WriteEndElement();

        w.WriteStartElement("Relationship", PackageRelsNs);
        w.WriteAttributeString("Id", "rId2");
        w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles");
        w.WriteAttributeString("Target", "styles.xml");
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteStyles(XmlWriter w)
    {
        // Style indices:
        // 0 = default
        // 1 = header (navy fill, white bold, centered, wrapped, bordered)
        // 2 = body left (white, wrapped, top-left, bordered)
        // 3 = body left alt (light slate fill, wrapped, top-left, bordered)
        // 4 = body center (white, wrapped, top-center, bordered)
        // 5 = body center alt (light slate fill, wrapped, top-center, bordered)
        // 6 = reverted left (soft red/gray fill, muted gray font, wrapped, top-left, bordered)
        // 7 = reverted center (soft red/gray fill, muted gray font, wrapped, top-center, bordered)
        w.WriteStartElement("styleSheet", SpreadsheetNs);

        // Fonts (3)
        w.WriteStartElement("fonts", SpreadsheetNs);
        w.WriteAttributeString("count", "3");
        WriteFont(w, size: 10, colorArgb: "FF0F172A", bold: false);
        WriteFont(w, size: 10.5, colorArgb: "FFFFFFFF", bold: true);
        WriteFont(w, size: 10, colorArgb: "FF64748B", bold: false);
        w.WriteEndElement();

        // Fills (5 — OOXML requires index 0 = none, index 1 = gray125)
        w.WriteStartElement("fills", SpreadsheetNs);
        w.WriteAttributeString("count", "5");
        WritePatternFill(w, "none", null);
        WritePatternFill(w, "gray125", null);
        WritePatternFill(w, "solid", "FF1E3A5F"); // 2: header navy
        WritePatternFill(w, "solid", "FFF8FAFC"); // 3: zebra light row
        WritePatternFill(w, "solid", "FFF1F5F9"); // 4: reverted muted row
        w.WriteEndElement();

        // Borders (2)
        w.WriteStartElement("borders", SpreadsheetNs);
        w.WriteAttributeString("count", "2");
        w.WriteStartElement("border", SpreadsheetNs);
        w.WriteElementString("left", SpreadsheetNs, string.Empty);
        w.WriteElementString("right", SpreadsheetNs, string.Empty);
        w.WriteElementString("top", SpreadsheetNs, string.Empty);
        w.WriteElementString("bottom", SpreadsheetNs, string.Empty);
        w.WriteElementString("diagonal", SpreadsheetNs, string.Empty);
        w.WriteEndElement();

        w.WriteStartElement("border", SpreadsheetNs);
        foreach (var edge in new[] { "left", "right", "top", "bottom" })
        {
            w.WriteStartElement(edge, SpreadsheetNs);
            w.WriteAttributeString("style", "thin");
            w.WriteStartElement("color", SpreadsheetNs);
            w.WriteAttributeString("rgb", "FFCBD5E1");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteElementString("diagonal", SpreadsheetNs, string.Empty);
        w.WriteEndElement();
        w.WriteEndElement();

        // cellStyleXfs
        w.WriteStartElement("cellStyleXfs", SpreadsheetNs);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("xf", SpreadsheetNs);
        w.WriteAttributeString("numFmtId", "0");
        w.WriteAttributeString("fontId", "0");
        w.WriteAttributeString("fillId", "0");
        w.WriteAttributeString("borderId", "0");
        w.WriteEndElement();
        w.WriteEndElement();

        // cellXfs (8)
        w.WriteStartElement("cellXfs", SpreadsheetNs);
        w.WriteAttributeString("count", "8");
        WriteCellXf(w, fontId: 0, fillId: 0, borderId: 0, horizontal: null, vertical: null, wrap: false);             // 0
        WriteCellXf(w, fontId: 1, fillId: 2, borderId: 1, horizontal: "center", vertical: "center", wrap: true);      // 1 header
        WriteCellXf(w, fontId: 0, fillId: 0, borderId: 1, horizontal: "left", vertical: "top", wrap: true);           // 2 body left
        WriteCellXf(w, fontId: 0, fillId: 3, borderId: 1, horizontal: "left", vertical: "top", wrap: true);           // 3 body left alt
        WriteCellXf(w, fontId: 0, fillId: 0, borderId: 1, horizontal: "center", vertical: "top", wrap: true);         // 4 body center
        WriteCellXf(w, fontId: 0, fillId: 3, borderId: 1, horizontal: "center", vertical: "top", wrap: true);         // 5 body center alt
        WriteCellXf(w, fontId: 2, fillId: 4, borderId: 1, horizontal: "left", vertical: "top", wrap: true);           // 6 reverted left
        WriteCellXf(w, fontId: 2, fillId: 4, borderId: 1, horizontal: "center", vertical: "top", wrap: true);         // 7 reverted center
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteFont(XmlWriter w, double size, string colorArgb, bool bold)
    {
        w.WriteStartElement("font", SpreadsheetNs);
        if (bold)
        {
            w.WriteElementString("b", SpreadsheetNs, string.Empty);
        }
        w.WriteStartElement("sz", SpreadsheetNs);
        w.WriteAttributeString("val", size.ToString("0.#", CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteStartElement("color", SpreadsheetNs);
        w.WriteAttributeString("rgb", colorArgb);
        w.WriteEndElement();
        w.WriteStartElement("name", SpreadsheetNs);
        w.WriteAttributeString("val", "Microsoft YaHei");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WritePatternFill(XmlWriter w, string patternType, string? fgArgb)
    {
        w.WriteStartElement("fill", SpreadsheetNs);
        w.WriteStartElement("patternFill", SpreadsheetNs);
        w.WriteAttributeString("patternType", patternType);
        if (!string.IsNullOrEmpty(fgArgb))
        {
            w.WriteStartElement("fgColor", SpreadsheetNs);
            w.WriteAttributeString("rgb", fgArgb!);
            w.WriteEndElement();
            w.WriteStartElement("bgColor", SpreadsheetNs);
            w.WriteAttributeString("indexed", "64");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteCellXf(
        XmlWriter w,
        int fontId,
        int fillId,
        int borderId,
        string? horizontal,
        string? vertical,
        bool wrap)
    {
        w.WriteStartElement("xf", SpreadsheetNs);
        w.WriteAttributeString("numFmtId", "0");
        w.WriteAttributeString("fontId", fontId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("fillId", fillId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("borderId", borderId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("xfId", "0");
        if (fontId > 0) w.WriteAttributeString("applyFont", "1");
        if (fillId > 0) w.WriteAttributeString("applyFill", "1");
        if (borderId > 0) w.WriteAttributeString("applyBorder", "1");
        if (horizontal is not null || vertical is not null || wrap)
        {
            w.WriteAttributeString("applyAlignment", "1");
            w.WriteStartElement("alignment", SpreadsheetNs);
            if (horizontal is not null) w.WriteAttributeString("horizontal", horizontal);
            if (vertical is not null) w.WriteAttributeString("vertical", vertical);
            if (wrap) w.WriteAttributeString("wrapText", "1");
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteGenericWorksheet(
        XmlWriter w,
        IReadOnlyList<string> headers,
        IReadOnlyList<double> columnWidths,
        IReadOnlyList<string[]> rows,
        ISet<int>? centeredColumns,
        IReadOnlyList<bool>? mutedRows)
    {
        w.WriteStartElement("worksheet", SpreadsheetNs);

        // 1. Freeze top header row
        w.WriteStartElement("sheetViews", SpreadsheetNs);
        w.WriteStartElement("sheetView", SpreadsheetNs);
        w.WriteAttributeString("tabSelected", "1");
        w.WriteAttributeString("workbookViewId", "0");
        w.WriteStartElement("pane", SpreadsheetNs);
        w.WriteAttributeString("ySplit", "1");
        w.WriteAttributeString("topLeftCell", "A2");
        w.WriteAttributeString("activePane", "bottomLeft");
        w.WriteAttributeString("state", "frozen");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        // 2. Column widths
        var colCount = Math.Max(1, headers.Count);
        w.WriteStartElement("cols", SpreadsheetNs);
        for (var c = 0; c < colCount; c++)
        {
            var colNum = (c + 1).ToString(CultureInfo.InvariantCulture);
            var width = c < columnWidths.Count ? columnWidths[c] : 22.0;
            w.WriteStartElement("col", SpreadsheetNs);
            w.WriteAttributeString("min", colNum);
            w.WriteAttributeString("max", colNum);
            w.WriteAttributeString("width", width.ToString("0.##", CultureInfo.InvariantCulture));
            w.WriteAttributeString("customWidth", "1");
            w.WriteEndElement();
        }
        w.WriteEndElement();

        // 3. Sheet data
        w.WriteStartElement("sheetData", SpreadsheetNs);

        // Header row (Row 1)
        w.WriteStartElement("row", SpreadsheetNs);
        w.WriteAttributeString("r", "1");
        w.WriteAttributeString("ht", "26");
        w.WriteAttributeString("customHeight", "1");
        for (var c = 0; c < headers.Count; c++)
        {
            WriteInlineStringCell(w, ColumnName(c) + "1", styleIndex: 1, headers[c]);
        }
        w.WriteEndElement();

        // Data rows
        for (var i = 0; i < rows.Count; i++)
        {
            var values = rows[i];
            var rowNumber = i + 2;
            var isMuted = mutedRows is not null && i < mutedRows.Count && mutedRows[i];
            var isAlt = i % 2 == 1;
            var leftStyle = isMuted ? 6 : (isAlt ? 3 : 2);
            var centerStyle = isMuted ? 7 : (isAlt ? 5 : 4);

            w.WriteStartElement("row", SpreadsheetNs);
            w.WriteAttributeString("r", rowNumber.ToString(CultureInfo.InvariantCulture));
            for (var c = 0; c < headers.Count; c++)
            {
                var style = centeredColumns is not null && centeredColumns.Contains(c) ? centerStyle : leftStyle;
                var val = c < values.Length ? values[c] : string.Empty;
                WriteInlineStringCell(w, ColumnName(c) + rowNumber.ToString(CultureInfo.InvariantCulture), style, val);
            }
            w.WriteEndElement();
        }

        w.WriteEndElement(); // </sheetData>

        // 4. AutoFilter across header + data range
        var lastRow = Math.Max(1, rows.Count + 1);
        var lastCol = ColumnName(colCount - 1);
        w.WriteStartElement("autoFilter", SpreadsheetNs);
        w.WriteAttributeString("ref", $"A1:{lastCol}{lastRow}");
        w.WriteEndElement();

        w.WriteEndElement(); // </worksheet>
    }

    private static void WriteInlineStringCell(XmlWriter w, string cellRef, int styleIndex, string? value)
    {
        var clean = SanitizeXmlText(value);
        w.WriteStartElement("c", SpreadsheetNs);
        w.WriteAttributeString("r", cellRef);
        w.WriteAttributeString("t", "inlineStr");
        w.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        w.WriteStartElement("is", SpreadsheetNs);
        w.WriteStartElement("t", SpreadsheetNs);
        w.WriteAttributeString("xml", "space", null, "preserve");
        w.WriteString(clean);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>移除 XML 1.0 禁止的控制字符与孤立代理项，并将换行统一为 \n 以匹配 Excel 单元格内换行规范。</summary>
    public static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var raw = value!.Replace("\r\n", "\n").Replace("\r", "\n");
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(raw[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(ch))
            {
                continue;
            }
            if (ch == '\t' || ch == '\n' || (ch >= 0x20 && ch <= 0xFFFD))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static string SanitizeSheetName(string? name)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? "翻译历史" : name!.Trim();
        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':' };
        var sb = new StringBuilder(Math.Min(31, raw.Length));
        foreach (var ch in raw)
        {
            if (sb.Length >= 31) break;
            if (ch < 0x20 || ch >= 0xFFFE || char.IsSurrogate(ch)) continue;
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        var result = sb.ToString().Trim('\'');
        return string.IsNullOrEmpty(result) ? "翻译历史" : result;
    }

    private static string ColumnName(int zeroBasedIndex)
    {
        var sb = new StringBuilder();
        var n = zeroBasedIndex;
        while (n >= 0)
        {
            sb.Insert(0, (char)('A' + (n % 26)));
            n = (n / 26) - 1;
        }
        return sb.ToString();
    }
}
