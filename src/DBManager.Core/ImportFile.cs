using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace DBManager.Core;

/// <summary>Number is the line or row in the file. Blank cells are null; text that was quoted but empty is "".</summary>
public readonly record struct ImportRow(long Number, string?[] Values);

/// <summary>A table in a file. Can be read more than once, and never holds all of it in memory.</summary>
public interface IImportSource
{
    /// <summary>"Line" or "Row", for messages.</summary>
    string RowLabel { get; }

    /// <summary>Unique names. Made up where the file has none.</summary>
    IReadOnlyList<string> Columns { get; }
    IEnumerable<ImportRow> ReadRows();
}

public static class ImportFile
{
    public static bool IsExcel(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    // Excel keeps its files open, so allow for someone else writing.
    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    internal static List<string> UniqueNames(IReadOnlyList<string?> names)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        for (var i = 0; i < names.Count; i++)
        {
            var name = (names[i] ?? "").ReplaceLineEndings(" ").Trim();
            if (name.Length == 0) name = $"Column{i + 1}";
            if (name.Length > 120) name = name[..120];
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++) candidate = $"{name}_{n}";
            result.Add(candidate);
        }
        return result;
    }

    internal static bool IsBlank(string?[] values) => values.All(string.IsNullOrWhiteSpace);
}

public sealed class CsvSource : IImportSource
{
    private readonly string _path;
    private readonly Encoding _encoding;
    private readonly bool _hasHeader;

    /// <param name="separator">Null works it out from the first line.</param>
    public CsvSource(string path, bool hasHeader, char? separator = null)
    {
        _path = path;
        _hasHeader = hasHeader;
        _encoding = DetectEncoding(path, out var guessed);
        EncodingGuessed = guessed;
        Separator = separator ?? DetectSeparator();
        var first = Records().FirstOrDefault();
        if (first.Values == null) throw new FormatException("The file is empty.");
        Columns = ImportFile.UniqueNames(hasHeader ? first.Values : new string?[first.Values.Length]);
    }

    public string RowLabel => "Line";
    public char Separator { get; }
    public IReadOnlyList<string> Columns { get; }

    /// <summary>True when the file isn't Unicode, so letters outside English may have been read wrongly.</summary>
    public bool EncodingGuessed { get; }

    public IEnumerable<ImportRow> ReadRows()
    {
        foreach (var row in Records().Skip(_hasHeader ? 1 : 0))
        {
            // Usually a separator inside text that should have been in quotes. Carrying on would put values in the wrong columns.
            if (row.Values.Length > Columns.Count && !ImportFile.IsBlank(row.Values[Columns.Count..]))
                throw new FormatException($"Line {row.Number} has {row.Values.Length} values, but there are {Columns.Count} columns. Check its separators and quotes.");
            yield return row;
        }
    }

    private static Encoding DetectEncoding(string path, out bool guessed)
    {
        guessed = false;
        using var file = ImportFile.Open(path);
        var start = new byte[3];
        var read = file.ReadAtLeast(start, 3, throwOnEndOfStream: false);
        if (read >= 2 && ((start[0] == 0xFF && start[1] == 0xFE) || (start[0] == 0xFE && start[1] == 0xFF))) return Encoding.Unicode; // the reader follows the mark
        file.Position = 0;
        try
        {
            using var reader = new StreamReader(file, new UTF8Encoding(false, throwOnInvalidBytes: true));
            var buffer = new char[1 << 16];
            while (reader.Read(buffer, 0, buffer.Length) > 0) { }
            return Encoding.UTF8;
        }
        catch (DecoderFallbackException)
        {
            guessed = true;
            return CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        }
    }

    private char DetectSeparator()
    {
        using var reader = new StreamReader(ImportFile.Open(_path), _encoding);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (SeparatorLine(line) is { } given) return given;
            var quoted = false;
            var counts = new Dictionary<char, int> { [','] = 0, [';'] = 0, ['\t'] = 0, ['|'] = 0 };
            foreach (var c in line)
            {
                if (c == '"') quoted = !quoted;
                else if (!quoted && counts.ContainsKey(c)) counts[c]++;
            }
            return counts.MaxBy(p => p.Value).Key;
        }
        return ',';
    }

    /// <summary>Excel's own way of naming the separator, as in "sep=;".</summary>
    private static char? SeparatorLine(string line) => line.Length == 5 && line.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) ? line[4] : null;

    private IEnumerable<ImportRow> Records()
    {
        using var reader = new StreamReader(ImportFile.Open(_path), _encoding, true, 1 << 16);
        var buffer = new char[1 << 16];
        int length = 0, position = 0;
        long line = 1;
        var field = new StringBuilder();
        var values = new List<string?>();
        var first = true;

        int Peek()
        {
            if (position == length)
            {
                length = reader.Read(buffer, 0, buffer.Length);
                position = 0;
                if (length == 0) return -1;
            }
            return buffer[position];
        }

        while (Peek() >= 0)
        {
            var start = line;
            values.Clear();
            for (var more = true; more;)
            {
                field.Clear();
                var quoted = Peek() == '"';
                if (quoted)
                {
                    var opened = line;
                    position++;
                    while (true)
                    {
                        var c = Peek();
                        if (c < 0) throw new FormatException($"A quote that opens on line {opened} is never closed.");
                        position++;
                        if (c == '"')
                        {
                            if (Peek() != '"') break;
                            position++;
                        }
                        else if (c == '\n') line++;
                        field.Append((char)c);
                    }
                }
                while (true)
                {
                    var c = Peek();
                    if (c >= 0) position++;
                    if (c == Separator) break;
                    if (c == '\r' && Peek() == '\n') continue;
                    if (c < 0 || c is '\n' or '\r')
                    {
                        line++;
                        more = false;
                        break;
                    }
                    field.Append((char)c);
                }
                values.Add(field.Length == 0 && !quoted ? null : field.ToString());
            }
            var isSeparatorLine = first && values.Count <= 2 && SeparatorLine(string.Join(Separator, values)) != null;
            first = false;
            if (!isSeparatorLine && !(values.Count == 1 && string.IsNullOrWhiteSpace(values[0])) && values.Exists(v => v != null)) yield return new ImportRow(start, [.. values]);
        }
    }
}

/// <summary>Reads one sheet of an .xlsx file. Dates become year-first text and numbers the digits Excel shows.</summary>
public sealed class XlsxSource : IImportSource
{
    private enum CellFormat { Number, Date, Elapsed }

    private readonly string _path, _part;
    private readonly bool _hasHeader, _from1904;
    private readonly List<string> _strings = [];
    private readonly List<CellFormat> _formats = [];

    /// <param name="sheet">Null reads the first sheet.</param>
    public XlsxSource(string path, bool hasHeader, string? sheet = null)
    {
        _path = path;
        _hasHeader = hasHeader;
        using (var zip = Open(path))
        {
            var sheets = ReadSheets(zip, out _from1904);
            Sheets = sheets.ConvertAll(s => s.Name);
            if (sheets.Count == 0) throw new FormatException("The workbook has no sheets with cells.");
            var chosen = sheets.Find(s => s.Name == sheet);
            (Sheet, _part) = chosen.Part != null ? chosen : sheets[0];
            ReadStrings(zip);
            ReadFormats(zip);
        }
        // Notes beside the table still get a column, so nothing is left out without showing it.
        string?[]? header = null;
        var width = 0;
        foreach (var row in Records())
        {
            header ??= row.Values;
            width = Math.Max(width, row.Values.Length);
        }
        if (header == null) throw new FormatException($"Sheet {Sheet} is empty.");
        var names = new string?[width];
        if (hasHeader) header.CopyTo(names, 0);
        Columns = ImportFile.UniqueNames(names);
    }

    public string RowLabel => "Row";
    public IReadOnlyList<string> Sheets { get; }
    public string Sheet { get; }
    public IReadOnlyList<string> Columns { get; }

    public IEnumerable<ImportRow> ReadRows() => Records().Skip(_hasHeader ? 1 : 0);

    private static ZipArchive Open(string path)
    {
        var file = ImportFile.Open(path);
        try { return new ZipArchive(file, ZipArchiveMode.Read); }
        catch (InvalidDataException)
        {
            file.Dispose();
            throw new FormatException("This isn't a readable Excel workbook. It may be damaged or have a password. Open it in Excel and save it as .xlsx without a password.");
        }
    }

    private static XmlReader Xml(ZipArchive zip, string part) =>
        XmlReader.Create((zip.GetEntry(part) ?? throw new FormatException("The workbook is damaged: a part of it is missing.")).Open(), new XmlReaderSettings { CloseInput = true });

    private static List<(string Name, string Part)> ReadSheets(ZipArchive zip, out bool from1904)
    {
        from1904 = false;
        var targets = new Dictionary<string, string>();
        using (var x = Xml(zip, "xl/_rels/workbook.xml.rels"))
            while (x.Read())
                if (x.NodeType == XmlNodeType.Element && x.LocalName == "Relationship" && x.GetAttribute("Type")?.EndsWith("/worksheet", StringComparison.Ordinal) == true)
                {
                    var target = x.GetAttribute("Target") ?? "";
                    targets[x.GetAttribute("Id") ?? ""] = target.StartsWith('/') ? target[1..] : "xl/" + target;
                }
        var sheets = new List<(string, string)>();
        using (var x = Xml(zip, "xl/workbook.xml"))
            while (x.Read())
            {
                if (x.NodeType != XmlNodeType.Element) continue;
                if (x.LocalName == "workbookPr") from1904 = x.GetAttribute("date1904") is "1" or "true";
                if (x.LocalName != "sheet") continue;
                var name = x.GetAttribute("name") ?? "";
                string? id = null;
                while (x.MoveToNextAttribute()) if (x is { LocalName: "id", Prefix.Length: > 0 }) id = x.Value;
                if (id != null && targets.TryGetValue(id, out var part)) sheets.Add((name, part));
            }
        return sheets;
    }

    private void ReadStrings(ZipArchive zip)
    {
        if (zip.GetEntry("xl/sharedStrings.xml") == null) return;
        using var x = Xml(zip, "xl/sharedStrings.xml");
        while (x.Read())
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "si") _strings.Add(ReadText(x));
    }

    /// <summary>Joins the pieces of formatted text, without the pronunciation guides some languages add.</summary>
    private static string ReadText(XmlReader x)
    {
        if (x.IsEmptyElement) return "";
        var depth = x.Depth;
        var text = new StringBuilder();
        var more = x.Read();
        while (more && x.Depth > depth)
        {
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "rPh") { x.Skip(); continue; }
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "t") { text.Append(x.ReadElementContentAsString()); continue; }
            more = x.Read();
        }
        return text.ToString();
    }

    private void ReadFormats(ZipArchive zip)
    {
        if (zip.GetEntry("xl/styles.xml") == null) return;
        var custom = new Dictionary<int, string>();
        var inCells = false;
        using var x = Xml(zip, "xl/styles.xml");
        while (x.Read())
        {
            if (x.LocalName == "cellXfs") inCells = x.NodeType == XmlNodeType.Element;
            if (x.NodeType != XmlNodeType.Element) continue;
            if (x.LocalName == "numFmt" && int.TryParse(x.GetAttribute("numFmtId"), out var id)) custom[id] = x.GetAttribute("formatCode") ?? "";
            if (!inCells || x.LocalName != "xf") continue;
            _ = int.TryParse(x.GetAttribute("numFmtId"), out var format);
            _formats.Add(custom.TryGetValue(format, out var code) ? Classify(code)
                : format is >= 14 and <= 22 or >= 27 and <= 36 or 45 or 47 or >= 50 and <= 58 ? CellFormat.Date : format == 46 ? CellFormat.Elapsed : CellFormat.Number);
        }
    }

    private static CellFormat Classify(string code)
    {
        for (var i = 0; i < code.Length; i++)
        {
            switch (char.ToLowerInvariant(code[i]))
            {
                case '"': i = code.IndexOf('"', i + 1) is var end and >= 0 ? end : code.Length; break;
                case '\\' or '_' or '*': i++; break; // the next character is shown as it is
                case '[':
                    if (i + 1 < code.Length && char.ToLowerInvariant(code[i + 1]) is 'h' or 'm' or 's' && code.AsSpan(i + 1).IndexOf(']') is 1 or 2) return CellFormat.Elapsed;
                    i = code.IndexOf(']', i) is var close and >= 0 ? close : code.Length;
                    break;
                case ';': return CellFormat.Number; // the rest is for negative numbers and text
                case 'd' or 'm' or 'y' or 'h' or 's': return CellFormat.Date;
                case 'g': return CellFormat.Number; // General
            }
        }
        return CellFormat.Number;
    }

    private IEnumerable<ImportRow> Records()
    {
        using var zip = Open(_path);
        using var x = Xml(zip, _part);
        long number = 0;
        var values = new List<string?>();
        var more = x.Read();
        while (more)
        {
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "row")
            {
                number = long.TryParse(x.GetAttribute("r"), out var r) ? r : number + 1;
                values.Clear();
                if (!x.IsEmptyElement)
                {
                    var depth = x.Depth;
                    more = x.Read();
                    while (more && x.Depth > depth)
                    {
                        if (x.NodeType == XmlNodeType.Element && x.LocalName == "c") ReadCell(x, values);
                        else more = x.Read();
                    }
                }
                while (values.Count > 0 && string.IsNullOrWhiteSpace(values[^1])) values.RemoveAt(values.Count - 1);
                if (values.Count > 0) yield return new ImportRow(number, [.. values]);
            }
            more = x.Read();
        }
    }

    /// <summary>Leaves the reader just after the cell.</summary>
    private void ReadCell(XmlReader x, List<string?> values)
    {
        var column = values.Count;
        if (x.GetAttribute("r") is { } reference)
        {
            var c = 0;
            foreach (var letter in reference.TakeWhile(char.IsAsciiLetter)) c = c * 26 + (char.ToUpperInvariant(letter) - 'A' + 1);
            if (c is > 0 and <= 16_384) column = c - 1;
        }
        while (values.Count <= column) values.Add(null);
        var type = x.GetAttribute("t") ?? "n";
        _ = int.TryParse(x.GetAttribute("s"), out var style);
        string? value = null;
        if (x.IsEmptyElement) { x.Read(); return; }
        var depth = x.Depth;
        var more = x.Read();
        while (more && x.Depth > depth)
        {
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "v") { value = x.ReadElementContentAsString(); continue; }
            if (x.NodeType == XmlNodeType.Element && x.LocalName == "is") value = ReadText(x);
            more = x.Read();
        }
        x.Read();
        if (value == null) return;
        values[column] = type switch
        {
            "s" => int.TryParse(value, out var i) && i >= 0 && i < _strings.Count ? _strings[i] : null,
            "b" => value == "1" ? "TRUE" : "FALSE",
            "str" or "inlineStr" or "e" => value,
            "d" => value.Replace('T', ' ').TrimEnd('Z'),
            _ => Number(value, style < _formats.Count ? _formats[style] : CellFormat.Number),
        };
        if (values[column]?.Length == 0) values[column] = null;
    }

    private string Number(string text, CellFormat format)
    {
        var c = CultureInfo.InvariantCulture;
        if (!double.TryParse(text, NumberStyles.Float, c, out var number) || !double.IsFinite(number)) return text;
        if (format == CellFormat.Elapsed && number >= 1)
        {
            var seconds = (long)Math.Round(number * 86_400);
            return string.Create(c, $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}");
        }
        if (format != CellFormat.Number && number >= 0)
        {
            if (number < 1) return DateTime.FromOADate(number).ToString("HH:mm:ss.FFF", c);
            // Excel counts a 29 February 1900 that never existed, so earlier days are one off.
            var day = _from1904 ? number + 1462 : number < 60 ? number + 1 : number;
            if (day < 2_958_466) return DateTime.FromOADate(day) is var date && date.TimeOfDay == TimeSpan.Zero ? date.ToString("yyyy-MM-dd", c) : date.ToString("yyyy-MM-dd HH:mm:ss.FFF", c);
        }
        if (text.All(char.IsAsciiDigit)) return text;
        // Files hold 12.3 as 12.300000000000001. A decimal keeps the 15 digits that Excel shows.
        return Math.Abs(number) is 0 or (>= 1e-10 and < 1e27) ? ((decimal)number).ToString(c) : number.ToString("R", c);
    }
}
