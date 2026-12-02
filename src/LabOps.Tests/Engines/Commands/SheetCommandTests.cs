using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using LabOps.Engines.Projects;

namespace LabOps.Tests.Engines.Commands;

/// <summary>
/// Reading a collaborator's sheet: `scan` lists its sheets, rows and columns, and `sheet` prints
/// one as CSV for Claude. From LabOps-Projects' tests/test_deidentification.py, less its identifier
/// rules, which LabOps no longer has (sample details are open to everyone with the repository).
/// </summary>
public sealed class SheetCommandTests
{
    [Fact]
    public void A_collaborators_sheet_is_read_under_its_title_rows()
    {
        // The mink metadata's layout: merged group titles over the headers.
        var (headers, rows) = Sheets.SplitRows([["BioTRACK plasma manifest", "", "", "Meta Data"],
                                                ["Sample_ID", "Last Name", "MRN", "Volume"], ["S1", "Doe", "12345678", 50.0]], titles: true);
        headers.ShouldBe(["Sample_ID", "Last Name", "MRN", "Volume"]);
        rows.Count.ShouldBe(1);
    }

    [Fact]
    public void A_first_row_of_data_under_a_mostly_blank_header_row_is_not_taken_for_headers()
    {
        // Data rows hold numbers where headers hold words, and these hold none in a column of them.
        IReadOnlyList<IReadOnlyList<object?>> words = [["Sample_ID", "", ""], ["S1", "Pat Smith", "F"], ["S2", "Lee Wong", "M"]];
        Sheets.SplitRows(words, titles: true).Headers.ShouldBe(["Sample_ID", "", ""]);
        IReadOnlyList<IReadOnlyList<object?>> numbers = [["Sample_ID", "", ""], ["S1", "Pat Smith", "54"], ["S2", "Lee Wong", "61"]];
        Sheets.SplitRows(numbers, titles: true).Headers.ShouldBe(["Sample_ID", "", ""]);
        IReadOnlyList<IReadOnlyList<object?>> mixed = [["Sample_ID", "", ""], ["S1", "Pat Smith", "F"], ["S2", "Lee Wong", "M"], ["S3", "Kim", 54.0]];
        Sheets.SplitRows(mixed, titles: true).Headers.ShouldBe(["Sample_ID", "", ""]);
    }

    [Theory]
    [InlineData("cp1252")]
    [InlineData("utf-16")]
    [InlineData("utf-8-sig")]
    public void Scan_reads_a_csv_as_excel_saves_it(string encoding)
    {
        // Excel's "CSV (Comma delimited)" is Windows-1252 on Windows, and "Unicode Text" UTF-16.
        using var repo = TestRepo.Create();
        var path = Path.Combine(repo.Root, "inbox", "manifest.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encode("Sample_ID,Volume,Contact email\nS1,50 µL,pat@example.org\n", encoding));
        var output = repo.Ok("scan", path);
        ShouldBeJson(output, """{"ok": true, "sheets": [{"sheet": "manifest.csv", "rows": 1, "columns": ["Sample_ID", "Volume", "Contact email"]}]}""");
        ShouldBeJson(repo.Ok("sheet", path)["sheets"]![0]!["rows"], """[["S1", "50 µL", "pat@example.org"]]""");
    }

    [Fact]
    public void Scan_says_how_to_save_a_csv_it_cannot_read()
    {
        using var repo = TestRepo.Create();
        var path = Path.Combine(repo.Root, "inbox", "manifest.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.Unicode.GetBytes("Sample_ID,QC\nS1,FALSE\n"));    // UTF-16 without its mark
        repo.Fails("scan", path)["error"]!.GetValue<string>().ShouldContain("save the file as CSV UTF-8", Case.Sensitive);
    }

    [Fact]
    public void Scan_reads_past_the_size_a_workbook_claims()
    {
        // Some programs write a sheet's size too small; read-only openpyxl would stop there.
        using var repo = TestRepo.Create();
        var path = Path.Combine(repo.Root, "inbox", "manifest.xlsx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteWorkbook(path, StringCells.Inline, new WorkbookSheet("Sheet",
            [["Sample_ID", "QC", "First Name"], ["S1", "FALSE", "Pat"], ["S2", "FALSE", "Lee"], ["S3", "FALSE", "Kim"]],
            Dimension: "A1:B2"));
        var sheet = repo.Ok("scan", path)["sheets"]![0]!;
        ShouldBeJson(sheet["columns"], """["Sample_ID", "QC", "First Name"]""");
        sheet["rows"]!.GetValue<int>().ShouldBe(3);
        repo.Ok("sheet", path)["sheets"]![0]!["total_rows"]!.GetValue<int>().ShouldBe(3);
    }

    [Theory]
    [InlineData(StringCells.Inline)]
    [InlineData(StringCells.Shared)]
    public void Scan_lists_each_sheet_and_flags_nothing(StringCells strings)
    {
        using var repo = TestRepo.Create();
        var path = Path.Combine(repo.Root, "inbox", "manifest.xlsx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteWorkbook(path, strings, new WorkbookSheet("Samples",
        [
            ["Sample Identifier", "Patient Name", "Collection date", "Contact email"],
            ["S001", "Jane Roe", new DateTime(2019, 3, 14), "jane.roe@example.org"],
            ["S002", "John Doe", new DateTime(2019, 4, 2), "john.doe@example.org"],
        ]));

        var result = repo.Run("scan", path);
        result.ExitCode.ShouldBe(0);
        ShouldBeJson(result.Json, """
            {"ok": true, "sheets": [{"sheet": "Samples", "rows": 2, "columns": ["Sample Identifier", "Patient Name", "Collection date", "Contact email"]}]}
            """);
        repo.RunText("scan", path).Stdout.ShouldContain("Samples: 2 rows; columns: Sample Identifier, Patient Name, Collection date, Contact email");
    }

    [Theory]
    [InlineData(StringCells.Inline)]
    [InlineData(StringCells.Shared)]
    public void Sheet_prints_a_workbook_as_csv(StringCells strings)
    {
        using var repo = TestRepo.Create();
        var path = Path.Combine(repo.Root, "inbox", "two.xlsx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteWorkbook(path, strings, new WorkbookSheet("First", [["Sample", "Value"], ["A", 1.0]]), new WorkbookSheet("Second", [["Other"]]));
        var output = repo.Ok("sheet", path, "--sheet", "First");
        ShouldBeJson(output["sheets"], """[{"sheet": "First", "headers": ["Sample", "Value"], "rows": [["A", "1"]], "total_rows": 1}]""");
    }

    // -- helpers --------------------------------------------------------------------------------

    private static void ShouldBeJson(JsonNode? actual, string expected) =>
        JsonNode.DeepEquals(actual, JsonNode.Parse(expected)).ShouldBeTrue($"{actual?.ToJsonString()} is not {expected}");

    /// <summary>Text as Python's str.encode writes it: "utf-16" and "utf-8-sig" put the byte-order mark first.</summary>
    private static byte[] Encode(string text, string encoding) => encoding switch
    {
        "cp1252" => CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(text),
        "utf-16" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)],
        "utf-8-sig" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)],
        _ => throw new ArgumentException($"no encoding {encoding}", nameof(encoding)),
    };

    /// <summary>Where a workbook keeps its text; the engine reads either.</summary>
    public enum StringCells
    {
        /// <summary>In each cell (t="inlineStr"), as openpyxl 3.1 saves every string: the Python tests' workbooks.</summary>
        Inline,

        /// <summary>In the shared-string table (t="s"), as Excel saves them.</summary>
        Shared,
    }

    /// <summary>One worksheet: its rows, and the size it claims (the real one when not given).</summary>
    private sealed record WorkbookSheet(string Name, object[][] Rows, string? Dimension = null);

    /// <summary>
    /// An .xlsx in the parts the engine reads, its text in each cell or in a shared-string table
    /// (see <see cref="StringCells"/>). A number is in its shortest round-trip form, which for the
    /// whole numbers here is what openpyxl's "%.16g" writes (1.0 is 1), and a datetime is its
    /// serial number in the "yyyy-mm-dd h:mm:ss" format, as openpyxl writes one.
    /// </summary>
    private static void WriteWorkbook(string path, StringCells strings, params WorkbookSheet[] sheets)
    {
        XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        XNamespace rels = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string RelType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.";

        var shared = strings == StringCells.Shared;
        var table = new List<string>();
        XElement Cell(object value, int column, int row)
        {
            var cell = new XElement(main + "c", new XAttribute("r", $"{(char)('A' + column)}{row}"));
            switch (value)
            {
                case string s when !shared:
                    cell.Add(new XAttribute("t", "inlineStr"), new XElement(main + "is", new XElement(main + "t", s)));
                    break;
                case string s:
                    var index = table.IndexOf(s);
                    if (index < 0)
                    {
                        index = table.Count;
                        table.Add(s);
                    }

                    cell.Add(new XAttribute("t", "s"), new XElement(main + "v", index));
                    break;
                case DateTime d:
                    cell.Add(new XAttribute("s", 1), new XElement(main + "v", Number((d - new DateTime(1899, 12, 30)).TotalDays)));
                    break;
                default:
                    cell.Add(new XElement(main + "v", Number(Convert.ToDouble(value, CultureInfo.InvariantCulture))));
                    break;
            }

            return cell;
        }

        static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Part(string name, XElement root)
        {
            using var stream = zip.CreateEntry(name).Open();
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root).Save(stream);
        }

        for (var i = 0; i < sheets.Length; i++)
        {
            var rows = sheets[i].Rows;
            var size = $"A1:{(char)('A' + rows.Max(row => row.Length) - 1)}{rows.Length}";
            Part($"xl/worksheets/sheet{i + 1}.xml", new XElement(main + "worksheet",
                new XElement(main + "dimension", new XAttribute("ref", sheets[i].Dimension ?? size)),
                new XElement(main + "sheetData", rows.Select((row, y) => new XElement(main + "row", new XAttribute("r", y + 1),
                    row.Select((value, x) => Cell(value, x, y + 1)))))));
        }

        // openpyxl writes no table at all when its strings are inline, so neither is there one here.
        if (shared)
        {
            Part("xl/sharedStrings.xml", new XElement(main + "sst", new XAttribute("uniqueCount", table.Count),
                table.Select(s => new XElement(main + "si", new XElement(main + "t", s)))));
        }

        Part("xl/styles.xml", new XElement(main + "styleSheet",
            new XElement(main + "numFmts", new XAttribute("count", 1),
                new XElement(main + "numFmt", new XAttribute("numFmtId", 164), new XAttribute("formatCode", "yyyy-mm-dd h:mm:ss"))),
            new XElement(main + "cellXfs", new XAttribute("count", 2),
                new XElement(main + "xf", new XAttribute("numFmtId", 0)),
                new XElement(main + "xf", new XAttribute("numFmtId", 164), new XAttribute("applyNumberFormat", 1)))));
        Part("xl/workbook.xml", new XElement(main + "workbook", new XAttribute(XNamespace.Xmlns + "r", r),
            new XElement(main + "sheets", sheets.Select((s, i) => new XElement(main + "sheet",
                new XAttribute("name", s.Name), new XAttribute("sheetId", i + 1), new XAttribute(r + "id", $"rId{i + 1}"))))));
        Part("xl/_rels/workbook.xml.rels", new XElement(rels + "Relationships",
            sheets.Select((_, i) => Relationship(rels, $"rId{i + 1}", RelType + "worksheet", $"worksheets/sheet{i + 1}.xml"))
                .Append(Relationship(rels, $"rId{sheets.Length + 1}", RelType + "styles", "styles.xml")),
            shared ? Relationship(rels, $"rId{sheets.Length + 2}", RelType + "sharedStrings", "sharedStrings.xml") : null));
        Part("_rels/.rels", new XElement(rels + "Relationships", Relationship(rels, "rId1", RelType + "officeDocument", "xl/workbook.xml")));
        Part("[Content_Types].xml", new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Override(types, "/xl/workbook.xml", ContentType + "sheet.main+xml"),
            sheets.Select((_, i) => Override(types, $"/xl/worksheets/sheet{i + 1}.xml", ContentType + "worksheet+xml")),
            Override(types, "/xl/styles.xml", ContentType + "styles+xml"),
            shared ? Override(types, "/xl/sharedStrings.xml", ContentType + "sharedStrings+xml") : null));

        static XElement Relationship(XNamespace rels, string id, string type, string target) =>
            new(rels + "Relationship", new XAttribute("Id", id), new XAttribute("Type", type), new XAttribute("Target", target));

        static XElement Override(XNamespace types, string part, string contentType) =>
            new(types + "Override", new XAttribute("PartName", part), new XAttribute("ContentType", contentType));
    }
}
