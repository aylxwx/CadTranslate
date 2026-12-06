using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace CadTranslate;

public sealed record ExcelSheetData(
    string SheetName,
    IReadOnlyList<string> Headers,
    IReadOnlyList<string[]> Rows);

/// <summary>
/// 零第三方依赖的原生 Excel (.xlsx / OOXML SpreadsheetML) 读取器：
/// - 使用 FileShare.ReadWrite 打开文件，即使译员在 Excel/WPS 中未关闭表格仍可直接导入；
/// - 同时兼容 sharedStrings.xml（共享字符串/富文本段）与 inlineStr（内联字符串）存储形态；
/// - 强制禁用 DTD 解析防御 XXE 注入，按单元格列坐标（A..ZZ）精准对齐稀疏空白列。
/// </summary>
public static class ExcelXlsxReader
{
    public static ExcelSheetData ReadFirstSheet(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("未找到指定的 Excel 文件。", filePath);
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var sharedStrings = ReadSharedStrings(archive);
        var (sheetName, sheetPath) = ResolveFirstWorksheetPath(archive);
        var sheetEntry = GetEntryCaseInsensitive(archive, sheetPath)
                         ?? GetEntryCaseInsensitive(archive, "xl/worksheets/sheet1.xml")
                         ?? archive.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                                                                e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        if (sheetEntry is null)
        {
            throw new InvalidDataException("Excel 文件中未找到有效的工作表数据（xl/worksheets/sheet1.xml）。");
        }

        var rawRows = ReadWorksheetRows(sheetEntry, sharedStrings);
        if (rawRows.Count == 0)
        {
            return new ExcelSheetData(sheetName, Array.Empty<string>(), Array.Empty<string[]>());
        }

        var maxCols = rawRows.Max(r => r.Length);
        var headers = NormalizeRowWidth(rawRows[0], maxCols);
        var dataRows = new List<string[]>(Math.Max(0, rawRows.Count - 1));
        for (var i = 1; i < rawRows.Count; i++)
        {
            var normalized = NormalizeRowWidth(rawRows[i], maxCols);
            if (normalized.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }
            dataRows.Add(normalized);
        }

        return new ExcelSheetData(sheetName, headers, dataRows);
    }

    private static string[] NormalizeRowWidth(string[] source, int width)
    {
        if (source.Length == width) return source;
        var arr = new string[width];
        for (var i = 0; i < width; i++)
        {
            arr[i] = i < source.Length ? (source[i] ?? string.Empty) : string.Empty;
        }
        return arr;
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var list = new List<string>();
        var entry = GetEntryCaseInsensitive(archive, "xl/sharedStrings.xml");
        if (entry is null)
        {
            return list;
        }

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, SafeXmlSettings());
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
            {
                using var sub = reader.ReadSubtree();
                list.Add(ReadAllTextNodesInSubtree(sub));
            }
        }
        return list;
    }

    private static (string SheetName, string SheetPath) ResolveFirstWorksheetPath(ZipArchive archive)
    {
        var sheetName = "Sheet1";
        var relId = string.Empty;

        var wbEntry = GetEntryCaseInsensitive(archive, "xl/workbook.xml");
        if (wbEntry is not null)
        {
            using var wbStream = wbEntry.Open();
            using var wbReader = XmlReader.Create(wbStream, SafeXmlSettings());
            while (wbReader.Read())
            {
                if (wbReader.NodeType == XmlNodeType.Element && wbReader.LocalName == "sheet")
                {
                    sheetName = wbReader.GetAttribute("name") ?? sheetName;
                    for (var a = 0; a < wbReader.AttributeCount; a++)
                    {
                        wbReader.MoveToAttribute(a);
                        if (wbReader.LocalName == "id")
                        {
                            relId = wbReader.Value;
                            break;
                        }
                    }
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(relId))
        {
            var relsEntry = GetEntryCaseInsensitive(archive, "xl/_rels/workbook.xml.rels");
            if (relsEntry is not null)
            {
                using var relStream = relsEntry.Open();
                using var relReader = XmlReader.Create(relStream, SafeXmlSettings());
                while (relReader.Read())
                {
                    if (relReader.NodeType == XmlNodeType.Element && relReader.LocalName == "Relationship")
                    {
                        var id = relReader.GetAttribute("Id");
                        var target = relReader.GetAttribute("Target");
                        if (string.Equals(id, relId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(target))
                        {
                            var normalized = target!.Replace('\\', '/').TrimStart('/');
                            if (!normalized.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                            {
                                normalized = "xl/" + normalized;
                            }
                            return (sheetName, normalized);
                        }
                    }
                }
            }
        }

        return (sheetName, "xl/worksheets/sheet1.xml");
    }

    private static List<string[]> ReadWorksheetRows(ZipArchiveEntry sheetEntry, IReadOnlyList<string> sharedStrings)
    {
        var rows = new List<string[]>();
        using var stream = sheetEntry.Open();
        using var reader = XmlReader.Create(stream, SafeXmlSettings());

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "row")
            {
                if (reader.IsEmptyElement) continue;
                var cells = new Dictionary<int, string>();
                var nextCol = 0;
                using var rowSub = reader.ReadSubtree();
                rowSub.Read(); // advance into <row>
                while (rowSub.Read())
                {
                    if (rowSub.NodeType == XmlNodeType.Element && rowSub.LocalName == "c")
                    {
                        var cellRef = rowSub.GetAttribute("r");
                        var cellType = rowSub.GetAttribute("t") ?? string.Empty;
                        var colIndex = TryParseColumnIndex(cellRef, out var parsedCol) ? parsedCol : nextCol;
                        nextCol = colIndex + 1;

                        var cellValue = string.Empty;
                        if (!rowSub.IsEmptyElement)
                        {
                            using var cellSub = rowSub.ReadSubtree();
                            cellValue = ReadCellValue(cellSub, cellType, sharedStrings);
                        }
                        cells[colIndex] = cellValue;
                    }
                }

                if (cells.Count > 0)
                {
                    var width = cells.Keys.Max() + 1;
                    var arr = new string[width];
                    for (var c = 0; c < width; c++)
                    {
                        arr[c] = cells.TryGetValue(c, out var v) ? v : string.Empty;
                    }
                    rows.Add(arr);
                }
            }
        }

        return rows;
    }

    private static string ReadCellValue(XmlReader cellSub, string cellType, IReadOnlyList<string> sharedStrings)
    {
        // 公式错误单元格（#N/A / #REF! / #VALUE! / #NAME?）忽略为空，绝不污染 DWG 图面
        if (string.Equals(cellType, "e", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (string.Equals(cellType, "inlineStr", StringComparison.OrdinalIgnoreCase))
        {
            return ReadAllTextNodesInSubtree(cellSub);
        }

        var vText = string.Empty;
        while (cellSub.Read())
        {
            if (cellSub.NodeType == XmlNodeType.Element && cellSub.LocalName == "v")
            {
                vText = cellSub.ReadElementContentAsString();
                break;
            }
        }

        if (string.Equals(cellType, "s", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(vText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
                idx >= 0 && idx < sharedStrings.Count)
            {
                return sharedStrings[idx];
            }
            return string.Empty;
        }

        return vText.Replace("\r\n", "\n").Replace("\r", "\n");
    }

    private static string ReadAllTextNodesInSubtree(XmlReader sub)
    {
        // 注意：ReadElementContentAsString() 与 Skip() 均已将 XmlReader 推进至下一节点，
        // 不可在 while(sub.Read()) 中二次步进，否则会漏跳过紧随其后的 <rPh> 中文拼音节点！
        var sb = new StringBuilder();
        var hasNode = sub.Read();
        while (hasNode)
        {
            if (sub.NodeType == XmlNodeType.Element && sub.LocalName == "t")
            {
                sb.Append(sub.ReadElementContentAsString());
                hasNode = !sub.EOF;
            }
            else if (sub.NodeType == XmlNodeType.Element && (sub.LocalName == "rPh" || sub.LocalName == "phoneticPr"))
            {
                sub.Skip();
                hasNode = !sub.EOF;
            }
            else
            {
                hasNode = sub.Read();
            }
        }
        return sb.ToString().Replace("\r\n", "\n").Replace("\r", "\n");
    }

    internal static bool TryParseColumnIndex(string? cellRef, out int zeroBasedColumn)
    {
        zeroBasedColumn = 0;
        if (string.IsNullOrWhiteSpace(cellRef)) return false;

        var acc = 0;
        var hasLetters = false;
        foreach (var ch in cellRef!)
        {
            if (ch >= 'A' && ch <= 'Z')
            {
                acc = (acc * 26) + (ch - 'A' + 1);
                hasLetters = true;
            }
            else if (ch >= 'a' && ch <= 'z')
            {
                acc = (acc * 26) + (ch - 'a' + 1);
                hasLetters = true;
            }
            else
            {
                break;
            }

            // Excel 最大列为 XFD (16384)，防止畸形单元格引用触发超大数组 OOM
            if (acc > 16384)
            {
                return false;
            }
        }

        if (!hasLetters || acc <= 0) return false;
        zeroBasedColumn = acc - 1;
        return true;
    }

    private static ZipArchiveEntry? GetEntryCaseInsensitive(ZipArchive archive, string fullName)
    {
        var direct = archive.GetEntry(fullName);
        if (direct is not null) return direct;
        return archive.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), fullName, StringComparison.OrdinalIgnoreCase));
    }

    private static XmlReaderSettings SafeXmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true
    };
}
