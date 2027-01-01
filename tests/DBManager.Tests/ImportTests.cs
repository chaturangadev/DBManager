using System.IO;
using System.IO.Compression;
using System.Text;
using DBManager.Core;
using DBManager.SqlServer;

namespace DBManager.Tests;

public sealed class ImportFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "DBManagerTest_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => File.Delete(_path);

    private CsvSource Csv(string text, bool header = true, char? separator = null, Encoding? encoding = null)
    {
        File.WriteAllText(_path, text, encoding ?? new UTF8Encoding(false));
        return new CsvSource(_path, header, separator);
    }

    private static string Show(IImportSource source) =>
        string.Join("\n", source.ReadRows().Select(r => $"{r.Number}:{string.Join("|", r.Values.Select(v => v == null ? "NULL" : $"[{v}]"))}"));

    [Fact]
    public void Csv_keeps_quotes_line_breaks_and_line_numbers()
    {
        var csv = Csv("Id,Name,Note\r\n1,\"a,\"\"b\"\"\r\nසිංහල\",\"\"\r\n\r\n,,\r\n2,தமிழ் 5\" pipe,\r\n3");
        Assert.Equal(["Id", "Name", "Note"], csv.Columns);
        Assert.Equal("2:[1]|[a,\"b\"\r\nසිංහල]|[]\n6:[2]|[தமிழ் 5\" pipe]|NULL\n7:[3]", Show(csv));
        Assert.Equal(Show(csv), Show(csv)); // it is read twice: to check, then to write
    }

    [Theory]
    [InlineData("a;b,c;d\n1;2;3", ';')]
    [InlineData("a\tb\n1\t2", '\t')]
    [InlineData("a|b\n1|2", '|')]
    [InlineData("\"a;b;c;d\",b\n1,2", ',')]
    [InlineData("sep=;\na;b\n1;2", ';')]
    [InlineData("sep=,\na,b\n1,2", ',')]
    public void Csv_finds_the_separator(string text, char separator)
    {
        var csv = Csv(text);
        Assert.Equal(separator, csv.Separator);
        Assert.Equal("1", csv.ReadRows().Single().Values[0]);
        Assert.DoesNotContain(csv.Columns, c => c.StartsWith("sep", StringComparison.Ordinal));
    }

    [Fact]
    public void Csv_names_every_column_once()
    {
        Assert.Equal(["A", "a_2", "Column3", "A_2_2"], Csv("A,a,,A_2\n1,2,3,4").Columns);
        var bare = Csv("1,2\n3,4", header: false);
        Assert.Equal(["Column1", "Column2"], bare.Columns);
        Assert.Equal(2, bare.ReadRows().Count());
    }

    [Fact]
    public void Csv_refuses_rows_that_would_shift()
    {
        Assert.StartsWith("Line 3 has 3 values", Assert.Throws<FormatException>(() => Show(Csv("a,b\n1,2\n1,2,3"))).Message);
        Assert.Equal("2:[1]|[2]|NULL", Show(Csv("a,b\n1,2,"))); // a stray separator at the end is harmless
        Assert.Contains("line 2", Assert.Throws<FormatException>(() => Show(Csv("a,b\n\"1,2\n3,4"))).Message);
        Assert.Throws<FormatException>(() => Csv(""));
    }

    [Fact]
    public void Csv_reads_other_encodings()
    {
        Assert.Equal("2:[සිං]", Show(Csv("a\nසිං", encoding: Encoding.Unicode)));
        Assert.Equal("2:[සිං]", Show(Csv("a\nසිං", encoding: Encoding.BigEndianUnicode)));
        Assert.Equal("a", Csv("a\nසිං", encoding: new UTF8Encoding(true)).Columns[0]);
        var old = Csv("a\ncafé", encoding: Encoding.Latin1);
        Assert.True(old.EncodingGuessed);
        Assert.Equal("2:[café]", Show(old));
    }

    [Theory]
    [InlineData(ExportFormat.Csv)]
    [InlineData(ExportFormat.Xlsx)]
    public void Reads_what_the_app_exports(ExportFormat format)
    {
        ResultColumn[] columns = [new("Id", "int", typeof(int)), new("Name", "nvarchar", typeof(string)), new("At", "datetime", typeof(DateTime)),
            new("Day", "date", typeof(DateTime)), new("Big", "bigint", typeof(long)), new("Price", "decimal", typeof(decimal)), new("Ok", "bit", typeof(bool))];
        object?[][] rows = [[1, "a,\"b\"\nසිංහල", new DateTime(2025, 1, 2, 3, 4, 5), new DateTime(2025, 1, 2), 1234567890123456789L, 12.3m, true], [2, null, null, null, 5L, 0.1m, false]];
        using (var file = File.Create(_path)) ResultExporter.Export(file, format, columns, rows, new TsqlDialect());
        IImportSource source = format == ExportFormat.Csv ? new CsvSource(_path, true) : new XlsxSource(_path, true);
        Assert.Equal(columns.Select(c => c.Name), source.Columns);
        var read = source.ReadRows().ToList();
        Assert.Equal(2, read.Count);
        Assert.Equal("a,\"b\"\nසිංහල", read[0].Values[1]!.ReplaceLineEndings("\n"));
        Assert.Null(read[1].Values[1]);
        Assert.Equal("1234567890123456789", read[0].Values[4]);
        var kinds = ImportAnalysis.Of(source, default).Columns.Select(c => c.Kind(DateOrder.YearFirst));
        Assert.Equal([ImportKind.Integer, ImportKind.Text, ImportKind.DateTime, ImportKind.Date, ImportKind.Integer, ImportKind.Decimal], kinds.Take(6));
    }

    private XlsxSource Xlsx(string cells, bool header = false, string date1904 = "0", string? sheet = null)
    {
        const string ns = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        using (var zip = ZipFile.Open(_path, ZipArchiveMode.Create))
        {
            void Part(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
            Part("xl/workbook.xml", $"<workbook {ns} xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><workbookPr date1904=\"{date1904}\"/><sheets><sheet name=\"One\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"දෙක\" sheetId=\"2\" r:id=\"rId2\"/></sheets></workbook>");
            Part("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://x/worksheet\" Target=\"worksheets/a.xml\"/><Relationship Id=\"rId2\" Type=\"http://x/worksheet\" Target=\"/xl/worksheets/b.xml\"/></Relationships>");
            Part("xl/sharedStrings.xml", $"<sst {ns}><si><t>plain</t></si><si><r><t xml:space=\"preserve\">two </t></r><r><rPr><b/></rPr><t>parts</t></r><rPh sb=\"0\" eb=\"1\"><t>guide</t></rPh></si><si/></sst>");
            Part("xl/styles.xml", $"<styleSheet {ns}><numFmts><numFmt numFmtId=\"164\" formatCode=\"[$-409]dd\\-mmm\\-yyyy;@\"/><numFmt numFmtId=\"165\" formatCode=\"&quot;day&quot; 0.00\"/><numFmt numFmtId=\"166\" formatCode=\"[h]:mm:ss\"/><numFmt numFmtId=\"167\" formatCode=\"[Red]#,##0\"/></numFmts>"
                + "<cellStyleXfs><xf numFmtId=\"14\"/></cellStyleXfs><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"164\"/><xf numFmtId=\"165\"/><xf numFmtId=\"166\"/><xf numFmtId=\"167\"/><xf numFmtId=\"22\"/></cellXfs></styleSheet>");
            Part("xl/worksheets/a.xml", $"<worksheet {ns}><sheetData>{cells}</sheetData></worksheet>");
            Part("xl/worksheets/b.xml", $"<worksheet {ns}><sheetData><row r=\"1\"><c r=\"A1\"><v>2</v></c></row></sheetData></worksheet>");
        }
        return new XlsxSource(_path, header, sheet);
    }

    [Fact]
    public void Xlsx_reads_every_kind_of_cell()
    {
        var x = Xlsx("""
            <row r="2"><c r="A2" t="s"><v>0</v></c><c r="C2" t="s"><v>1</v></c><c r="D2" t="s"><v>2</v></c><c r="E2" t="b"><v>1</v></c><c r="F2" t="str"><f>A1</f><v>calc</v></c><c r="G2" t="inlineStr"><is><t>in</t></is></c></row>
            <row r="3"/>
            <row r="4"><c r="A4" s="1"><v>45658</v></c><c r="B4" s="2"><v>45658</v></c><c r="C4" s="6"><v>45658.5</v></c><c r="D4" s="1"><v>0.75</v></c><c r="E4" s="4"><v>1.5</v></c><c r="F4" s="3"><v>12.300000000000001</v></c><c r="G4" s="5"><v>1234</v></c></row>
            <row><c><v>0.1</v></c><c/><c><v>1E-3</v></c><c s="1"/><c><v>771234567890123</v></c></row>
            """);
        Assert.Equal(["One", "දෙක"], x.Sheets);
        Assert.Equal("2:[plain]|NULL|[two parts]|NULL|[TRUE]|[calc]|[in]\n"
            + "4:[2025-01-01]|[2025-01-01]|[2025-01-01 12:00:00]|[18:00:00]|[36:00:00]|[12.3]|[1234]\n"
            + "5:[0.1]|NULL|[0.001]|NULL|[771234567890123]", Show(x));
    }

    [Fact]
    public void Xlsx_handles_1904_dates_early_dates_and_sheets()
    {
        Assert.Equal("1:[2025-01-01]", Show(Xlsx("<row r=\"1\"><c r=\"A1\" s=\"1\"><v>44196</v></c></row>", date1904: "1")));
        File.Delete(_path);
        Assert.Equal("1:[1900-01-01]|[1900-03-01]", Show(Xlsx("<row r=\"1\"><c r=\"A1\" s=\"1\"><v>1</v></c><c r=\"B1\" s=\"1\"><v>61</v></c></row>")));
        File.Delete(_path);
        Assert.Equal("1:[2]", Show(Xlsx("", sheet: "දෙක")));
        File.Delete(_path);
        // Values past the named columns still show up.
        Assert.Equal(["plain", "Column2"], Xlsx("<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c></row><row r=\"2\"><c r=\"B2\"><v>1</v></c></row>", header: true).Columns);
        File.WriteAllText(_path, "not a zip");
        Assert.Throws<FormatException>(() => new XlsxSource(_path, true));
    }

    [Theory]
    [InlineData("int", "1", "-25")]
    [InlineData("bigint", "1234567890")]
    [InlineData("decimal(20,0)", "12345678901234567890")]
    [InlineData("decimal(18,2)", "1", "2.5")]
    [InlineData("decimal(18,4)", "1.2345")]
    [InlineData("nvarchar(50)", "0771234567", "1")] // would lose its zero
    [InlineData("nvarchar(50)", "+94771234567")]
    [InlineData("nvarchar(50)", "12,50")]
    [InlineData("float", "1.5E+10", "2")]
    [InlineData("bit", "TRUE", "false")]
    [InlineData("int", "1", "0")]
    [InlineData("date", "2025-01-02")]
    [InlineData("datetime2", "2025-01-02", "2025-01-02 10:30")]
    [InlineData("date", "31/12/2025", "01/02/2025")]
    [InlineData("date", "12/31/2025", "01/02/2025")]
    [InlineData("nvarchar(50)", "03/04/2025")] // day or month first?
    [InlineData("nvarchar(50)", "31/12/2025", "12/31/2025")]
    [InlineData("time", "10:30")]
    [InlineData("uniqueidentifier", "6F9619FF-8B86-D011-B42D-00C04FC964FF")]
    [InlineData("nvarchar(50)", "1", "x")]
    [InlineData("nvarchar(255)", "")]
    public void Suggests_types_that_fit_every_value(string expected, params string[] values)
    {
        var analysis = ImportAnalysis.Of(Csv("a,b\n" + string.Concat(values.Select(v => $"\"{v}\",x\n"))), default);
        var server = new SqlServerProvider().CreateServer(new ConnectionProfile { Server = "none" });
        Assert.Equal(expected, server.Import.SuggestType(analysis.Columns[0], analysis.Dates));
        Assert.Equal(values[0] == "03/04/2025", analysis.DatesUnclear);
    }
}
