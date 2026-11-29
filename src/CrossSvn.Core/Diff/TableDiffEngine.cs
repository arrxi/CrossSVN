using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace CrossSvn.Core.Diff;

public sealed record SpreadsheetSheet(string Name, IReadOnlyList<string[]> Rows);

public sealed record TableDiffCell(string DisplayText, bool IsModified);

public sealed record TableDiffRow(
    DiffLineKind Kind,
    string KeyLabel,
    IReadOnlyList<TableDiffCell> Cells);

public sealed record TableDiffSheetResult(
    string SheetName,
    IReadOnlyList<string> Headers,
    IReadOnlyList<TableDiffRow> Rows,
    int AddedCount,
    int RemovedCount,
    int ModifiedCount);

/// <summary>
/// Cross-platform native spreadsheet parser & structured cell-diff engine for `.xlsx`, `.csv`, and `.tsv` (FR-07-03).
/// Zero dependency on Microsoft Office or Windows VBS scripts.
/// </summary>
public static class TableDiffEngine
{
    public static bool IsSupportedTableFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".xlsx" or ".csv" or ".tsv";
    }

    public static IReadOnlyList<SpreadsheetSheet> LoadWorkbook(string filePath, string? logicalTableName = null)
    {
        var defaultSheetName = !string.IsNullOrWhiteSpace(logicalTableName) ? logicalTableName : "CSVData";
        if (!File.Exists(filePath))
            return [new SpreadsheetSheet(defaultSheetName, [])];

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".xlsx")
            return ParseXlsxWorkbook(filePath);

        char delimiter = ext == ".tsv" ? '\t' : ',';
        var text = CrossSvn.Core.Engine.SvnClientService.ReadTextSmartEncoding(filePath);
        var rows = ParseDelimitedText(text, delimiter);
        return [new SpreadsheetSheet(defaultSheetName, rows)];
    }

    public static TableDiffSheetResult CompareSheets(
        SpreadsheetSheet left,
        SpreadsheetSheet right,
        int? keyColumnIndex = 0)
    {
        int maxCols = Math.Max(
            left.Rows.Count > 0 ? left.Rows.Max(r => r.Length) : 0,
            right.Rows.Count > 0 ? right.Rows.Max(r => r.Length) : 0);

        if (maxCols == 0)
            return new TableDiffSheetResult(right.Name, [], [], 0, 0, 0);

        var leftHeader = left.Rows.Count > 0 ? PadRow(left.Rows[0], maxCols) : Enumerable.Range(1, maxCols).Select(i => $"Col{i}").ToArray();
        var rightHeader = right.Rows.Count > 0 ? PadRow(right.Rows[0], maxCols) : leftHeader;
        var headers = new string[maxCols];
        for (int c = 0; c < maxCols; c++)
        {
            var lh = c < leftHeader.Length ? leftHeader[c] : "";
            var rh = c < rightHeader.Length ? rightHeader[c] : "";
            headers[c] = string.IsNullOrWhiteSpace(rh) ? (string.IsNullOrWhiteSpace(lh) ? $"列{c + 1}" : lh) : rh;
        }

        // Trim completely blank trailing Excel rows
        var leftData = TrimTrailingBlankRows(left.Rows.Skip(1).Select(r => PadRow(r, maxCols)).ToList());
        var rightData = TrimTrailingBlankRows(right.Rows.Skip(1).Select(r => PadRow(r, maxCols)).ToList());

        bool useKeyMode = keyColumnIndex is >= 0 && keyColumnIndex.Value < maxCols;

        return useKeyMode
            ? CompareByResilientKeyColumn(right.Name, headers, leftData, rightData, keyColumnIndex!.Value, maxCols)
            : CompareByRowIndex(right.Name, headers, leftData, rightData, maxCols);
    }

    private static List<string[]> TrimTrailingBlankRows(List<string[]> rows)
    {
        int lastNonBlank = rows.Count - 1;
        while (lastNonBlank >= 0 && rows[lastNonBlank].All(string.IsNullOrWhiteSpace))
            lastNonBlank--;
        return lastNonBlank == rows.Count - 1 ? rows : rows.Take(lastNonBlank + 1).ToList();
    }

    private static List<(string InternalKey, string DisplayKey, string[] Cells)> BuildKeyedRows(List<string[]> data, int keyCol)
    {
        var occurrenceCounter = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<(string InternalKey, string DisplayKey, string[] Cells)>(data.Count);

        for (int i = 0; i < data.Count; i++)
        {
            var rawKey = data[i][keyCol].Trim();
            if (string.IsNullOrEmpty(rawKey))
            {
                int occ = occurrenceCounter.GetValueOrDefault("__EMPTY__") + 1;
                occurrenceCounter["__EMPTY__"] = occ;
                result.Add(($"__EMPTY__#{occ}", $"#{i + 2}", data[i]));
            }
            else
            {
                int occ = occurrenceCounter.GetValueOrDefault(rawKey) + 1;
                occurrenceCounter[rawKey] = occ;
                var internalKey = occ == 1 ? rawKey : $"{rawKey}__dup#{occ}";
                result.Add((internalKey, rawKey, data[i]));
            }
        }
        return result;
    }

    private static TableDiffSheetResult CompareByResilientKeyColumn(
        string sheetName,
        string[] headers,
        List<string[]> leftData,
        List<string[]> rightData,
        int keyCol,
        int maxCols)
    {
        var leftKeyed = BuildKeyedRows(leftData, keyCol);
        var rightKeyed = BuildKeyedRows(rightData, keyCol);

        var leftMap = leftKeyed.ToDictionary(x => x.InternalKey, StringComparer.Ordinal);
        var rightMap = rightKeyed.ToDictionary(x => x.InternalKey, StringComparer.Ordinal);

        var orderedKeys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int rIdx = 0, lIdx = 0;
        while (lIdx < leftKeyed.Count || rIdx < rightKeyed.Count)
        {
            if (lIdx < leftKeyed.Count && !rightMap.ContainsKey(leftKeyed[lIdx].InternalKey))
            {
                if (seen.Add(leftKeyed[lIdx].InternalKey))
                    orderedKeys.Add(leftKeyed[lIdx].InternalKey);
                lIdx++;
            }
            else if (rIdx < rightKeyed.Count)
            {
                if (seen.Add(rightKeyed[rIdx].InternalKey))
                    orderedKeys.Add(rightKeyed[rIdx].InternalKey);
                rIdx++;
            }
            else
            {
                lIdx++;
            }
        }

        var rows = new List<TableDiffRow>(orderedKeys.Count);
        int added = 0, removed = 0, modified = 0;

        foreach (var iKey in orderedKeys)
        {
            bool inLeft = leftMap.TryGetValue(iKey, out var lItem);
            bool inRight = rightMap.TryGetValue(iKey, out var rItem);

            if (inLeft && !inRight)
            {
                removed++;
                rows.Add(new TableDiffRow(
                    DiffLineKind.Removed,
                    $"- {lItem.DisplayKey}",
                    lItem.Cells.Select(v => new TableDiffCell(v, true)).ToList()));
            }
            else if (!inLeft && inRight)
            {
                added++;
                rows.Add(new TableDiffRow(
                    DiffLineKind.Added,
                    $"+ {rItem.DisplayKey}",
                    rItem.Cells.Select(v => new TableDiffCell(v, true)).ToList()));
            }
            else
            {
                var cells = new List<TableDiffCell>(maxCols);
                bool rowChanged = false;
                for (int c = 0; c < maxCols; c++)
                {
                    var lv = lItem.Cells[c];
                    var rv = rItem.Cells[c];
                    if (!string.Equals(lv, rv, StringComparison.Ordinal))
                    {
                        rowChanged = true;
                        cells.Add(new TableDiffCell($"{lv} → {rv}", true));
                    }
                    else
                    {
                        cells.Add(new TableDiffCell(rv, false));
                    }
                }
                if (rowChanged) modified++;
                rows.Add(new TableDiffRow(
                    rowChanged ? DiffLineKind.Modified : DiffLineKind.Unchanged,
                    rowChanged ? $"✎ {rItem.DisplayKey}" : rItem.DisplayKey,
                    cells));
            }
        }

        return new TableDiffSheetResult(sheetName, headers, rows, added, removed, modified);
    }

    private static TableDiffSheetResult CompareByRowIndex(
        string sheetName,
        string[] headers,
        List<string[]> leftData,
        List<string[]> rightData,
        int maxCols)
    {
        int total = Math.Max(leftData.Count, rightData.Count);
        var rows = new List<TableDiffRow>(total);
        int added = 0, removed = 0, modified = 0;

        for (int i = 0; i < total; i++)
        {
            if (i >= rightData.Count)
            {
                removed++;
                rows.Add(new TableDiffRow(DiffLineKind.Removed, $"#{i + 2}", leftData[i].Select(v => new TableDiffCell(v, true)).ToList()));
            }
            else if (i >= leftData.Count)
            {
                added++;
                rows.Add(new TableDiffRow(DiffLineKind.Added, $"#{i + 2}", rightData[i].Select(v => new TableDiffCell(v, true)).ToList()));
            }
            else
            {
                var cells = new List<TableDiffCell>(maxCols);
                bool changed = false;
                for (int c = 0; c < maxCols; c++)
                {
                    var lv = leftData[i][c];
                    var rv = rightData[i][c];
                    if (!string.Equals(lv, rv, StringComparison.Ordinal))
                    {
                        changed = true;
                        cells.Add(new TableDiffCell($"{lv} → {rv}", true));
                    }
                    else
                    {
                        cells.Add(new TableDiffCell(rv, false));
                    }
                }
                if (changed) modified++;
                rows.Add(new TableDiffRow(changed ? DiffLineKind.Modified : DiffLineKind.Unchanged, $"#{i + 2}", cells));
            }
        }

        return new TableDiffSheetResult(sheetName, headers, rows, added, removed, modified);
    }

    private static string[] PadRow(string[] row, int len)
    {
        if (row.Length == len) return row;
        var res = new string[len];
        Array.Copy(row, res, Math.Min(row.Length, len));
        for (int i = row.Length; i < len; i++) res[i] = string.Empty;
        return res;
    }

    // --- Pure .NET OpenXML (.xlsx) Reader ---

    private static IReadOnlyList<SpreadsheetSheet> ParseXlsxWorkbook(string xlsxPath)
    {
        using var fs = new FileStream(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        static ZipArchiveEntry? FindZipEntry(ZipArchive archive, string target)
        {
            var norm = target.Replace('\\', '/').TrimStart('/');
            return archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), norm, StringComparison.OrdinalIgnoreCase));
        }

        // 1. Shared Strings Table (ignore Chinese/Japanese Excel phonetic <rPh> furigana runs)
        var sharedStrings = new List<string>();
        var sstEntry = FindZipEntry(zip, "xl/sharedStrings.xml");
        if (sstEntry is not null)
        {
            using var sStream = sstEntry.Open();
            var sstDoc = XDocument.Load(sStream);
            foreach (var si in sstDoc.Descendants().Where(e => e.Name.LocalName == "si"))
            {
                var text = string.Concat(si.Descendants()
                    .Where(e => e.Name.LocalName == "t" && e.Ancestors().All(a => a.Name.LocalName != "rPh"))
                    .Select(t => t.Value));
                sharedStrings.Add(text);
            }
        }

        // 2. Relationships (rId -> target path)
        var relMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relsEntry = FindZipEntry(zip, "xl/_rels/workbook.xml.rels");
        if (relsEntry is not null)
        {
            using var rStream = relsEntry.Open();
            var relDoc = XDocument.Load(rStream);
            foreach (var rel in relDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
                    relMap[id] = target.Replace('\\', '/').TrimStart('/');
            }
        }

        // 3. Workbook Sheet Definitions
        var sheets = new List<SpreadsheetSheet>();
        var wbEntry = FindZipEntry(zip, "xl/workbook.xml");
        if (wbEntry is null) return sheets;

        using var wbStream = wbEntry.Open();
        var wbDoc = XDocument.Load(wbStream);
        foreach (var sh in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
        {
            var name = sh.Attribute("name")?.Value ?? "Sheet";
            var rId = sh.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
            string entryPath = "xl/worksheets/sheet1.xml";
            if (!string.IsNullOrEmpty(rId) && relMap.TryGetValue(rId, out var target))
                entryPath = target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase) ? target : $"xl/{target}";

            var sheetZipEntry = FindZipEntry(zip, entryPath);
            if (sheetZipEntry is null) continue;

            using var shStream = sheetZipEntry.Open();
            var shDoc = XDocument.Load(shStream);
            var parsedRows = ParseWorksheetXml(shDoc, sharedStrings);
            sheets.Add(new SpreadsheetSheet(name, parsedRows));
        }

        return sheets;
    }

    private static List<string[]> ParseWorksheetXml(XDocument shDoc, List<string> sharedStrings)
    {
        var rows = new List<string[]>();
        foreach (var rowEl in shDoc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cellDict = new Dictionary<int, string>();
            int maxCol = -1;
            int sequentialCol = 0;

            foreach (var c in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var cellRef = c.Attribute("r")?.Value;
                int colIdx = !string.IsNullOrEmpty(cellRef) ? ParseExcelColumnIndex(cellRef) : sequentialCol;
                sequentialCol = colIdx + 1;
                if (colIdx > maxCol) maxCol = colIdx;

                var typeAttr = c.Attribute("t")?.Value;
                string val = string.Empty;

                if (typeAttr == "inlineStr")
                {
                    val = string.Concat(c.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value));
                }
                else
                {
                    var vText = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
                    if (typeAttr == "s" && int.TryParse(vText, out int sstIdx) && sstIdx >= 0 && sstIdx < sharedStrings.Count)
                        val = sharedStrings[sstIdx];
                    else if (typeAttr == "b")
                        val = vText == "1" ? "TRUE" : "FALSE";
                    else
                        val = vText;
                }

                cellDict[colIdx] = val;
            }

            if (maxCol >= 0)
            {
                var arr = new string[maxCol + 1];
                for (int i = 0; i <= maxCol; i++)
                    arr[i] = cellDict.GetValueOrDefault(i) ?? string.Empty;
                rows.Add(arr);
            }
        }
        return rows;
    }

    private static int ParseExcelColumnIndex(string cellRef)
    {
        int col = 0;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
                col = col * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z')
                col = col * 26 + (ch - 'a' + 1);
            else
                break;
        }
        return Math.Max(0, col - 1);
    }

    private static List<string[]> ParseDelimitedText(string content, char delimiter)
    {
        var rows = new List<string[]>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == delimiter)
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                }
                else if (c is '\r' or '\n')
                {
                    if (c == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                        i++;
                    currentRow.Add(field.ToString());
                    field.Clear();
                    if (currentRow.Count > 1 || currentRow[0].Length > 0)
                        rows.Add([.. currentRow]);
                    currentRow.Clear();
                }
                else
                {
                    field.Append(c);
                }
            }
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            rows.Add([.. currentRow]);
        }

        return rows;
    }
}
