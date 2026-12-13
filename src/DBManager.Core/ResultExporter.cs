using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace DBManager.Core;

public enum ExportFormat { Csv, Xlsx, Json, Insert }

/// <summary>Writes rows already in memory. Nothing is run against the server again.</summary>
public static class ResultExporter
{
    private const int XlsxMaxRows = 1_048_576;
    private const int XlsxMaxCellText = 32_767;

    /// <param name="insertTarget">Table name used for INSERT statements, already quoted.</param>
    public static void Export(Stream output, ExportFormat format, IReadOnlyList<ResultColumn> columns,
        IReadOnlyList<object?[]> rows, ISqlDialect dialect, string insertTarget = "[TableName]", CancellationToken ct = default)
    {
        switch (format)
        {
            case ExportFormat.Csv: WriteCsv(output, columns, rows, ct); break;
            case ExportFormat.Xlsx: WriteXlsx(output, columns, rows, ct); break;
            case ExportFormat.Json: WriteJson(output, columns, rows, ct); break;
            case ExportFormat.Insert: WriteInserts(output, columns, rows, dialect, insertTarget, ct); break;
            default: throw new ArgumentOutOfRangeException(nameof(format));
        }
    }

    private static void WriteCsv(Stream output, IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        // The BOM makes Excel read the file as UTF-8, which matters for Sinhala and Tamil text.
        using var w = new StreamWriter(output, new UTF8Encoding(true), leaveOpen: true) { NewLine = "\r\n" };
        w.WriteLine(string.Join(',', columns.Select(c => Csv(c.Name))));
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0) w.Write(',');
                if (row[i] is null) continue; // empty = NULL; an empty string is written as ""
                var text = ValueFormatter.Format(row[i], columns[i].DataType);
                w.Write(text.Length == 0 ? "\"\"" : Csv(text));
            }
            w.WriteLine();
        }
    }

    private static string Csv(string text) =>
        text.AsSpan().IndexOfAny(",\"\r\n") >= 0 || text.StartsWith(' ') || text.EndsWith(' ')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;

    private static void WriteJson(Stream output, IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        var names = UniqueNames(columns);
        using var w = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        w.WriteStartArray();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            w.WriteStartObject();
            for (var i = 0; i < row.Length; i++)
            {
                w.WritePropertyName(names[i]);
                switch (row[i])
                {
                    case null: w.WriteNullValue(); break;
                    case bool b: w.WriteBooleanValue(b); break;
                    case byte or short or int or long: w.WriteNumberValue(Convert.ToInt64(row[i])); break;
                    case decimal m: w.WriteNumberValue(m); break;
                    case double d: w.WriteNumberValue(d); break;
                    case float f: w.WriteNumberValue(f); break;
                    case var v: w.WriteStringValue(ValueFormatter.Format(v, columns[i].DataType)); break;
                }
            }
            w.WriteEndObject();
            if (w.BytesPending > 1 << 16) w.Flush();
        }
        w.WriteEndArray();
    }

    private static List<string> UniqueNames(IReadOnlyList<ResultColumn> columns)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        for (var i = 0; i < columns.Count; i++)
        {
            var name = columns[i].Name.Length == 0 ? $"Column{i + 1}" : columns[i].Name;
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++) candidate = $"{name}_{n}";
            names.Add(candidate);
        }
        return names;
    }

    private static void WriteInserts(Stream output, IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows,
        ISqlDialect dialect, string target, CancellationToken ct)
    {
        using var w = new StreamWriter(output, new UTF8Encoding(true), leaveOpen: true) { NewLine = "\r\n" };
        var head = $"INSERT INTO {target} ({string.Join(", ", UniqueNames(columns).Select(dialect.Quote))}) VALUES (";
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            w.Write(head);
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0) w.Write(", ");
                w.Write(dialect.Literal(row[i], columns[i].DataType));
            }
            w.WriteLine(");");
        }
    }

    // A minimal workbook: one sheet, inline strings, real numbers and dates. Avoids a multi-megabyte library.
    private static void WriteXlsx(Stream output, IReadOnlyList<ResultColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken ct)
    {
        if (rows.Count + 1 > XlsxMaxRows)
            throw new InvalidOperationException($"Excel allows {XlsxMaxRows - 1:N0} data rows per sheet and this result has {rows.Count:N0}. Export to CSV instead.");
        if (columns.Count > 16_384)
            throw new InvalidOperationException("Excel allows 16,384 columns per sheet. Export to CSV instead.");

        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string pkg = "http://schemas.openxmlformats.org/package/2006";
        const string ct1 = "application/vnd.openxmlformats-officedocument.spreadsheetml";

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, "[Content_Types].xml",
            $"<Types xmlns=\"{pkg}/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            $"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{ct1}.sheet.main+xml\"/>" +
            $"<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"{ct1}.worksheet+xml\"/>" +
            $"<Override PartName=\"/xl/styles.xml\" ContentType=\"{ct1}.styles+xml\"/></Types>");
        Add(zip, "_rels/.rels",
            $"<Relationships xmlns=\"{pkg}/relationships\"><Relationship Id=\"rId1\" Type=\"{rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Add(zip, "xl/workbook.xml",
            $"<workbook xmlns=\"{main}\" xmlns:r=\"{rel}\"><sheets><sheet name=\"Results\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        Add(zip, "xl/_rels/workbook.xml.rels",
            $"<Relationships xmlns=\"{pkg}/relationships\"><Relationship Id=\"rId1\" Type=\"{rel}/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
            $"<Relationship Id=\"rId2\" Type=\"{rel}/styles\" Target=\"styles.xml\"/></Relationships>");
        // Cell styles: 0 general, 1 bold header, 2 date, 3 date and time
        Add(zip, "xl/styles.xml",
            $"<styleSheet xmlns=\"{main}\"><numFmts count=\"2\"><numFmt numFmtId=\"164\" formatCode=\"yyyy\\-mm\\-dd\"/>" +
            "<numFmt numFmtId=\"165\" formatCode=\"yyyy\\-mm\\-dd\\ hh:mm:ss\"/></numFmts>" +
            "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
            "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
            "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"4\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
            "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>" +
            "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
            "<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs></styleSheet>");

        using var sheet = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open();
        using var w = new StreamWriter(sheet, new UTF8Encoding(false));
        w.Write($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"{main}\"><sheetViews><sheetView workbookViewId=\"0\">" +
                "<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews><sheetData><row>");
        foreach (var c in columns) WriteText(w, c.Name, 1);
        w.Write("</row>");
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            w.Write("<row>");
            for (var i = 0; i < row.Length; i++) WriteCell(w, row[i], columns[i].DataType);
            w.Write("</row>");
        }
        w.Write("</sheetData></worksheet>");
    }

    private static void WriteCell(StreamWriter w, object? value, string dataType)
    {
        switch (value)
        {
            case null:
                w.Write("<c/>");
                break;
            case bool b:
                w.Write(b ? "<c t=\"b\"><v>1</v></c>" : "<c t=\"b\"><v>0</v></c>");
                break;
            // Excel keeps 15 significant digits, so longer numbers stay as text to avoid changing them.
            case byte or short or int or long or decimal when DigitCount(value) <= 15:
            case double d when double.IsFinite(d):
            case float f when float.IsFinite(f):
                w.Write("<c><v>");
                w.Write(ValueFormatter.Format(value, dataType));
                w.Write("</v></c>");
                break;
            // Excel's calendar is only reliable from March 1900.
            case DateTime dt when dt >= new DateTime(1900, 3, 1):
                w.Write(dataType.Equals("date", StringComparison.OrdinalIgnoreCase) ? "<c s=\"2\"><v>" : "<c s=\"3\"><v>");
                w.Write(dt.ToOADate().ToString("R", CultureInfo.InvariantCulture));
                w.Write("</v></c>");
                break;
            default:
                WriteText(w, ValueFormatter.Format(value, dataType), 0);
                break;
        }
    }

    private static int DigitCount(object value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture)!.Count(char.IsAsciiDigit);

    private static void WriteText(StreamWriter w, string text, int style)
    {
        if (text.Length > XlsxMaxCellText) text = text[..(XlsxMaxCellText - 14)] + "… [truncated]";
        w.Write(style == 0 ? "<c t=\"inlineStr\"><is><t xml:space=\"preserve\">" : $"<c t=\"inlineStr\" s=\"{style}\"><is><t xml:space=\"preserve\">");
        w.Write(SecurityElement.Escape(RemoveInvalidXml(text)));
        w.Write("</t></is></c>");
    }

    private static string RemoveInvalidXml(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
                sb.Append(text[i]);
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
                sb.Append(text[i]).Append(text[++i]);
        }
        return sb.ToString();
    }

    private static void Add(ZipArchive zip, string name, string xml)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        w.Write(xml);
    }
}
