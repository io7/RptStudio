using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Tests;

public sealed class DataSetReportTests
{
    private sealed class ExplodingFormatter : IFormattable
    {
        public int Calls { get; private set; }

        public override string ToString()
        {
            Calls++;
            throw new InvalidOperationException("User formatting code must never be called.");
        }

        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            Calls++;
            throw new InvalidOperationException("User formatting code must never be called.");
        }
    }

    private sealed record LinkedTableSpec(string Name, string Alias, IReadOnlyList<TableColumn> Columns);

    internal static byte[] CreateTwoTableReport(TableJoinType joinType, bool withGroupAndTotals = true, bool withOnDemandSubreport = false)
    {
        var buyers = new LinkedTableSpec("Customer", "Buyers", [
            new("BuyerId", TableColumnType.Integer),
            new("Code", TableColumnType.Text),
            new("Name", TableColumnType.Text),
            new("Region", TableColumnType.Text)
        ]);
        var lines = new LinkedTableSpec("Lines", "Lines", [
            new("LineId", TableColumnType.Integer),
            new("BuyerId", TableColumnType.Integer),
            new("Name", TableColumnType.Text),
            new("Amount", TableColumnType.Decimal)
        ]);

        byte[] baseReport = CreateLinkedTablesBlank([buyers, lines], ("Buyers", "BuyerId", "Lines", "BuyerId", joinType));
        var doc = ReportDocument.Open(baseReport);

        if (withGroupAndTotals)
        {
            doc = ReportDocument.Open(doc.InsertGroup(new("", "Buyers.Region", "Ascending", "Lines.Amount")));
            doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "RegionRunning", "Lines.Amount", "Sum", Reset: new(Group: 1))));
            doc = ReportDocument.Open(doc.InsertRunningTotal(new("", "GrandRunning", "Lines.Amount", "Sum")));
        }

        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var detailFields = new List<(string Binding, int Left, int Width, string? Kind)>
        {
            ("Buyers.Code", 0, 1200, null),
            ("Buyers.Name", 1300, 2100, null),
            ("Lines.Name", 3500, 2100, null),
            ("Lines.Amount", 5700, 1400, null)
        };
        if (withGroupAndTotals)
        {
            detailFields.Add(("#RegionRunning", 7200, 1400, "Running total"));
            detailFields.Add(("#GrandRunning", 8700, 1400, "Running total"));
        }

        foreach (var (binding, left, width, kind) in detailFields)
        {
            doc = ReportDocument.Open(doc.InsertControl(new("", details, "Field", "F" + left, new(left, 0, width, 240))
            {
                Binding = binding,
                BindingKind = kind
            }));
        }

        if (withOnDemandSubreport)
        {
            byte[] child = ReportDocument.CreateBlank();
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
            doc = ReportDocument.Open(doc.InsertControl(new("", footer, "Subreport", "AuditTrail", new(0, 0, 2600, 240)) { Report = child }));
            var placement = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
            return doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        }

        return doc.SaveDesign(new());
    }

    private static byte[] CreateLinkedTablesBlank(
        IReadOnlyList<LinkedTableSpec> tables,
        (string SourceAlias, string SourceColumn, string TargetAlias, string TargetColumn, TableJoinType JoinType) link)
    {
        const int Graph = 1, Source = 2, Connection = 3;
        var driverProperties = new (string Name, object Value)[]
        {
            ("Quote Prefix", ""), ("Quote Suffix", ""),
            ("Can Open Data Files", true), ("Can Attach To Rowsets", true)
        };

        static byte[] Record(byte tag, int schema, byte[] body)
        {
            for (int i = 0; i < body.Length; i++) body[i] ^= tag;
            return schema == 0
                ? [0xd8, tag, ..Int32(body.Length), ..body]
                : [0xf8, tag, ..UInt16(schema), ..Int32(body.Length), ..body];
        }

        static byte[] Property(int id, string name, object value)
        {
            (int type, int kind, byte[] bytes) = value switch
            {
                bool flag => (11, 8, UInt16(flag ? 65535 : 0)),
                string text => (8, 11, String(text)),
                int number => (19, 5, Int32(number)),
                _ => throw new InvalidOperationException("Unknown query property type.")
            };
            var cell = Record(12, 0, [..Int32(0), ..UInt16(type), ..bytes]);
            var variant = Record(11, 0, [..Int32(0), ..cell]);
            return Record(9, 0x0901, [..Int32(id), ..String(name), ..String(name), ..String(""),
                ..variant, ..Int32(kind), ..Int32(id == Connection ? 33 : 19), ..Int32(0)]);
        }

        int nextId = Connection + 1;
        using var properties = new MemoryStream();
        foreach (var (name, value) in driverProperties) properties.Write(Property(nextId++, name, value));
        var login = Property(Connection, "Internal Connection ID", Guid.NewGuid().ToString("B").ToUpperInvariant());

        var tableIds = new List<int>();
        var allColumns = new List<SchemaColumn>();
        var columnIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var tableBytes = new MemoryStream();
        using var declarationBytes = new MemoryStream();

        foreach (var spec in tables)
        {
            int tableId = nextId++;
            tableIds.Add(tableId);
            using var fields = new MemoryStream();
            foreach (var col in spec.Columns)
            {
                int colId = nextId++;
                var (type, length) = col.Type switch
                {
                    TableColumnType.Text => (11, 131070),
                    TableColumnType.Integer => (4, 4),
                    TableColumnType.Number => (6, 8),
                    TableColumnType.Decimal => (16, 16),
                    _ => throw new ArgumentException("Unsupported column type.")
                };
                var schemaCol = new SchemaColumn(colId, spec.Alias, col.Name, type, length);
                allColumns.Add(schemaCol);
                columnIds[$"{spec.Alias}.{col.Name}"] = colId;

                fields.Write(Record(4, 0x0905, [
                    ..Int32(colId), ..String(col.Name), ..String(col.Name),
                    ..Int32(type), ..Int32(length), ..Int32(type == 11 ? 2 : 0),
                    ..Int32(0), ..Int32(1), 0, 0, 1, ..Int32(0)
                ]));

                NativeDatabaseFields.StorageType storage = type switch
                {
                    16 => new(6, 8, 8),
                    11 => new(11, 255, length),
                    _ => new((byte)type, (ushort)length, length)
                };
                declarationBytes.Write(DatabaseDeclaration(new(schemaCol, storage, 6)));
            }

            tableBytes.Write(Record(3, 0x0905, [
                ..Int32(tableId), ..String(spec.Name), ..String(""), ..String(spec.Name), ..Int32(0),
                ..Int32(1), ..String(spec.Alias), ..Int32(0), ..Int32(spec.Columns.Count), ..fields.ToArray(),
                ..new byte[8], ..Int32(1), 0, ..Int32(1), 0, ..Int32(1), 0, ..Int32(1), 0,
                ..Int32(0), ..Int32(1), 0, ..Int32(0)
            ]));
        }

        int joinCode = link.JoinType switch
        {
            TableJoinType.Inner => 1,
            TableJoinType.LeftOuter => 2,
            TableJoinType.RightOuter => 3,
            TableJoinType.FullOuter => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(link))
        };
        int linkId = nextId++;
        var linkRecord = Record(10, 0x0901, [
            ..Int32(linkId),
            ..Int32(columnIds[$"{link.SourceAlias}.{link.SourceColumn}"]),
            ..Int32(columnIds[$"{link.TargetAlias}.{link.TargetColumn}"]),
            ..Int32(4), // Equal
            ..Int32(joinCode),
            ..Int32(1)
        ]);

        var sourceRecord = Record(2, 0x0902, [
            ..Int32(Source), ..String("crdb_adoplus.dll"), ..String("ADO.NET (XML)"), ..String("NewDataSet"),
            ..Int32(1), ..login, ..Int32(driverProperties.Length), ..properties.ToArray(),
            ..Int32(tables.Count), ..tableBytes.ToArray(), ..new byte[12]
        ]);
        var graph = Record(1, 0x0902, [..Int32(Graph), ..Int32(1), ..sourceRecord, ..Int32(1), ..linkRecord, ..new byte[8]]);
        byte[] qePayload = [..graph, ..Record(30, 0, Int32(0))];

        byte[] blankBytes = ReportDocument.CreateBlank();
        var blank = ReportDocument.Open(blankBytes);
        byte[] rootContents;
        byte[] qeHeader = new byte[38];
        using (var ms = new MemoryStream(blankBytes, writable: false))
        using (var cf = RootStorage.Open(ms, StorageModeFlags.LeaveOpen))
        {
            using (var c = cf.OpenStream("Contents"))
            {
                rootContents = new byte[c.Length];
                c.ReadExactly(rootContents);
            }
            using (var q = cf.OpenStream("QESession"))
                q.ReadExactly(qeHeader);
        }

        byte[] payload = ContentsCodec.Decode(rootContents);
        byte[] envelope = rootContents[..34];
        var records = Majorsilence.Crystal.Parser.Chunks.TslvReader.ReadAll(payload);
        var connector = records.Single(r => r.Tag == 351);
        int connectorEnd = connector.StreamOffset + 8 + connector.Data.Length;
        var next = records.First(r => r.Tag == 112);

        var dbFields = NativeDatabaseFields.Read(payload, records, [], []);
        byte[] declared = dbFields.AppendDeclaration(payload, allColumns.Count - 1, declarationBytes.ToArray(), next.StreamOffset);

        using var connectorBody = new MemoryStream();
        connectorBody.Write(UInt16((ushort)tableIds.Count));
        foreach (int id in tableIds) connectorBody.Write(Int32(id));
        connectorBody.Write(connector.Data.AsSpan(2));
        byte[] framedConnector = Frame(351, connectorBody.ToArray());
        byte[] updatedPayload = [..declared.AsSpan(0, connector.StreamOffset), ..framedConnector, ..declared.AsSpan(connectorEnd)];

        using var output = new MemoryStream();
        output.Write(blankBytes);
        output.Position = 0;
        using (var cf = RootStorage.Open(output, StorageModeFlags.Transacted | StorageModeFlags.LeaveOpen))
        {
            using (var q = cf.OpenStream("QESession"))
            {
                byte[] encodedQe = ContentsCodec.EncodeQuerySession(qePayload, qeHeader);
                q.SetLength(0);
                q.Position = 0;
                q.Write(encodedQe);
            }
            using (var c = cf.OpenStream("Contents"))
            {
                byte[] encodedContents = ContentsCodec.Encode(updatedPayload, envelope);
                c.SetLength(0);
                c.Position = 0;
                c.Write(encodedContents);
            }
            cf.Commit();
        }
        return output.ToArray();
    }

    private static DataSet BuildProductCatalogDataSet()
    {
        var ds = new DataSet("Catalog");

        var product = ds.Tables.Add("product");
        product.Columns.Add("product_id", typeof(int));
        product.Columns.Add("name", typeof(string));
        product.Columns.Add("sku", typeof(string));
        product.Columns.Add("supplier_id", typeof(int));
        product.Columns.Add("category_id", typeof(int));
        product.Columns.Add("uom_id", typeof(int));
        product.Columns.Add("is_active", typeof(string));
        product.Columns.Add("is_hazardous", typeof(string));
        product.Columns.Add("currency_code", typeof(string));
        product.Columns.Add("unit_price", typeof(decimal));
        product.Columns.Add("image", typeof(string));
        product.Columns.Add("description", typeof(string));
        product.Columns.Add("weight_kg", typeof(decimal));

        const string imgA = "iVBORw0KGgoAAAANSUhEUgAAABgAAAAQCAIAAACDRijCAAAAHElEQVR4nGO8Ku/KQA3ARBVTRg0aNWjUoBFsEADgCQFZX2Y9nAAAAABJRU5ErkJggg==";
        const string imgB = "iVBORw0KGgoAAAANSUhEUgAAABgAAAAQCAIAAACDRijCAAAAHElEQVR4nGNkn1XMQA3ARBVTRg0aNWjUoBFsEAA2hwE0VRATiwAAAABJRU5ErkJggg==";

        product.Rows.Add(1, "Fir Desk", "DESK-A", 20, 40, 7, "1", "0", "USD", 180m, imgA);
        product.Rows.Add(2, "Linen Chair", "CHAIR-B", 10, 40, 7, "1", "0", "USD", 95m, imgB);
        product.Rows.Add(3, "Unmatched Stool", "STOOL-X", 99, 40, 7, "1", DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);

        var supplier = ds.Tables.Add("supplier");
        supplier.Columns.Add("supplier_id", typeof(int));
        supplier.Columns.Add("name", typeof(string));
        supplier.Columns.Add("logo", typeof(string));
        supplier.Rows.Add(10, "Cedar Supply", imgA);
        supplier.Rows.Add(20, "Birch Works", imgB);

        var catClass = ds.Tables.Add("cat_class");
        catClass.Columns.Add("category_id", typeof(int));
        catClass.Columns.Add("parent_id", typeof(int));
        catClass.Columns.Add("name", typeof(string));
        catClass.Rows.Add(40, 30, "Furniture");

        var catGroup = ds.Tables.Add("cat_group");
        catGroup.Columns.Add("category_id", typeof(int));
        catGroup.Columns.Add("parent_id", typeof(int));
        catGroup.Columns.Add("name", typeof(string));
        catGroup.Rows.Add(30, 25, "Interior");

        var catDivision = ds.Tables.Add("cat_division");
        catDivision.Columns.Add("category_id", typeof(int));
        catDivision.Columns.Add("name", typeof(string));
        catDivision.Rows.Add(25, "Home");

        var uom = ds.Tables.Add("uom");
        uom.Columns.Add("uom_id", typeof(int));
        uom.Columns.Add("code", typeof(string));
        uom.Columns.Add("name", typeof(string));
        uom.Rows.Add(7, "EA", "Each");

        return ds;
    }

    private static string[] PdfLines(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var lines = new List<string>();
        foreach (var page in document.GetPages())
        {
            foreach (var line in page.Letters
                .GroupBy(l => Math.Round(l.StartBaseLine.Y, 1))
                .OrderByDescending(g => g.Key))
            {
                string text = string.Concat(line.OrderBy(l => l.StartBaseLine.X).Select(l => l.Value)).Trim();
                if (text.Length > 0) lines.Add($"{page.Number}: {text}");
            }
        }
        return [.. lines];
    }

    private static void AssertSamePrint(PrintedReport expected, PrintedReport actual)
    {
        Assert.Equal(expected.Warnings, actual.Warnings);
        Assert.Equal(expected.TableGuide, actual.TableGuide);
        Assert.Equal(expected.Ranges.Count, actual.Ranges.Count);
        Assert.Equal(expected.Links.Count, actual.Links.Count);
        for (int i = 0; i < expected.Links.Count; i++)
        {
            Assert.Equal(expected.Links[i].Page, actual.Links[i].Page);
            Assert.Equal(expected.Links[i].Caption, actual.Links[i].Caption);
            Assert.Equal(expected.Links[i].Target.Section, actual.Links[i].Target.Section);
            Assert.Equal(expected.Links[i].Target.Placement, actual.Links[i].Target.Placement);
            Assert.Equal(expected.Links[i].Target.Parameters, actual.Links[i].Target.Parameters);
        }

        using var expectedPdf = PdfDocument.Open(expected.Pdf);
        using var actualPdf = PdfDocument.Open(actual.Pdf);
        Assert.Equal(expectedPdf.NumberOfPages, actualPdf.NumberOfPages);
        Assert.Equal(PdfLines(expected.Pdf), PdfLines(actual.Pdf));
        for (int page = 1; page <= expectedPdf.NumberOfPages; page++)
        {
            var ePage = PrintedReport.ReadPage(expected.Pdf, page);
            var aPage = PrintedReport.ReadPage(actual.Pdf, page);
            Assert.Equal(ePage.Text, aPage.Text);
            Assert.Equal(ePage.Image, aPage.Image);
        }
    }

    [Fact, Culture("en-US")]
    public async Task SixTableProductCatalogInnerJoinMatchesTablesJsonInEnglish()
    {
        byte[] template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        using var ds = BuildProductCatalogDataSet();
        using var expectedJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));

        var fromJson = await PrintedReport.RenderAsync(template, expectedJson.RootElement);
        var fromDataSet = await DataSetReport.RenderAsync(template, ds);

        Assert.Empty(fromDataSet.Warnings);
        Assert.Contains("product.supplier_id = supplier.supplier_id (Inner)", fromDataSet.TableGuide);
        AssertSamePrint(fromJson, fromDataSet);

        // Verify baseline-anchored rows so swapped suppliers or aliases cannot hide behind flat text searches.
        using var pages = PdfDocument.Open(fromDataSet.Pdf);
        var words = pages.GetPage(1).GetWords().ToList();
        string PrintedRow(string sku)
        {
            var anchor = words.Single(w => w.Text == sku);
            return string.Join(" ", words.Where(w => Math.Abs(w.BoundingBox.Bottom - anchor.BoundingBox.Bottom) < 2)
                .OrderBy(w => w.BoundingBox.Left).Select(w => w.Text));
        }
        Assert.Contains("Birch Works", PrintedRow("DESK-A"));
        Assert.Contains("Cedar Supply", PrintedRow("CHAIR-B"));
        string fullText = string.Join(" ", words.Select(w => w.Text));
        Assert.Contains("Fir Desk", fullText);
        Assert.Contains("Linen Chair", fullText);
        Assert.DoesNotContain("Unmatched Stool", fullText);
    }

    [Fact, Culture("nb-NO")]
    public async Task SixTableProductCatalogInnerJoinMatchesTablesJsonInNorwegian()
    {
        byte[] template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        using var ds = BuildProductCatalogDataSet();
        ds.Locale = CultureInfo.GetCultureInfo("nb-NO");
        foreach (DataTable t in ds.Tables) t.Locale = CultureInfo.GetCultureInfo("nb-NO");
        using var expectedJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));

        var fromJson = await PrintedReport.RenderAsync(template, expectedJson.RootElement);
        var fromDataSet = await DataSetReport.RenderAsync(template, ds);

        Assert.Empty(fromDataSet.Warnings);
        AssertSamePrint(fromJson, fromDataSet);
    }

    [Fact, Culture("en-US")]
    public async Task LeftOuterJoinWithMultipleMatchesUnmatchedRowsCentsUnicodeAndOnDemandLinkMatchesLedgerAndTablesJson()
    {
        await VerifyLeftOuterJoinAsync("en-US");
    }

    [Fact, Culture("nb-NO")]
    public async Task LeftOuterJoinMatchesTablesJsonInNorwegianLocale()
    {
        await VerifyLeftOuterJoinAsync("nb-NO");
    }

    private static async Task VerifyLeftOuterJoinAsync(string cultureName)
    {
        byte[] template = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: true, withOnDemandSubreport: true);
        var parsed = RptParser.Parse(new MemoryStream(template));
        Assert.True(parsed.Success);
        Assert.Empty(parsed.Warnings);
        var savedLink = Assert.Single(parsed.Report!.TableLinks);
        Assert.Equal(TableJoinType.LeftOuter, savedLink.JoinType);
        Assert.Equal("Buyers", savedLink.SourceTable);
        Assert.Equal("Lines", savedLink.TargetTable);

        using var ds = new DataSet("OrdersSet") { Locale = CultureInfo.GetCultureInfo(cultureName) };
        var buyers = ds.Tables.Add("Buyers");
        buyers.Columns.Add("BuyerId", typeof(int));
        buyers.Columns.Add("Code", typeof(string));
        buyers.Columns.Add("Name", typeof(string));
        buyers.Columns.Add("Region", typeof(string));

        // 4 buyers: 2 matches (B01), 0 matches (B02), 1 match (B03), DBNull key (B04 -> unmatched)
        buyers.Rows.Add(10, "B01", "Ålesund AS", "Nord");
        buyers.Rows.Add(20, "B02", "Øst Unmatched", "Nord");
        buyers.Rows.Add(30, "B03", "Sør \"Fjord\" 'ÆØÅ'", "Sør");
        buyers.Rows.Add(DBNull.Value, "B04", "Null Key", "Sør");

        var lines = ds.Tables.Add("Lines");
        lines.Columns.Add("LineId", typeof(int));
        lines.Columns.Add("BuyerId", typeof(int));
        lines.Columns.Add("Name", typeof(string));
        lines.Columns.Add("Amount", typeof(decimal));

        lines.Rows.Add(1, 10, "Cable", 313.90m);
        lines.Rows.Add(2, 10, "Lamp", 194.42m);
        lines.Rows.Add(3, 30, "Credit", -715.97m);
        lines.Rows.Add(4, 999, "Orphan Line", 500.00m); // right-side orphan dropped by LeftOuter
        lines.Rows.Add(5, DBNull.Value, "Null Buyer Line", 99.00m); // NULL != NULL

        const string jsonText = """
            {
              "tables": {
                "Buyers": [
                  {"BuyerId": 10, "Code": "B01", "Name": "Ålesund AS", "Region": "Nord"},
                  {"BuyerId": 20, "Code": "B02", "Name": "Øst Unmatched", "Region": "Nord"},
                  {"BuyerId": 30, "Code": "B03", "Name": "Sør \"Fjord\" 'ÆØÅ'", "Region": "Sør"},
                  {"BuyerId": null, "Code": "B04", "Name": "Null Key", "Region": "Sør"}
                ],
                "Lines": [
                  {"LineId": 1, "BuyerId": 10, "Name": "Cable", "Amount": 313.90},
                  {"LineId": 2, "BuyerId": 10, "Name": "Lamp", "Amount": 194.42},
                  {"LineId": 3, "BuyerId": 30, "Name": "Credit", "Amount": -715.97},
                  {"LineId": 4, "BuyerId": 999, "Name": "Orphan Line", "Amount": 500.00},
                  {"LineId": 5, "BuyerId": null, "Name": "Null Buyer Line", "Amount": 99.00}
                ]
              }
            }
            """;

        using var expectedJson = JsonDocument.Parse(jsonText);
        var fromJson = await PrintedReport.RenderAsync(template, expectedJson.RootElement);
        var fromDataSet = await DataSetReport.RenderAsync(template, ds);

        Assert.Empty(fromDataSet.Warnings);
        Assert.Single(fromDataSet.Links);
        Assert.Contains("Buyers.BuyerId = Lines.BuyerId (LeftOuter)", fromDataSet.TableGuide);
        AssertSamePrint(fromJson, fromDataSet);

        // Independent ledger verification:
        // Group Nord:
        //   B01 | Ålesund AS | Cable | 313.90 | RegionRunning 313.90 | GrandRunning 313.90
        //   B01 | Ålesund AS | Lamp  | 194.42 | RegionRunning 508.32 | GrandRunning 508.32
        //   B02 | Øst Unmatched | (null) | (null) | RegionRunning 508.32 | GrandRunning 508.32
        // Group Sør:
        //   B03 | Sør "Fjord" 'ÆØÅ' | Credit | -715.97 | RegionRunning -715.97 | GrandRunning -207.65
        //   B04 | Null Key | (null) | (null) | RegionRunning -715.97 | GrandRunning -207.65
        var linesOut = PdfLines(fromDataSet.Pdf);
        string fullText = string.Join("\n", linesOut);
        Assert.DoesNotContain("Orphan Line", fullText);
        Assert.DoesNotContain("Null Buyer Line", fullText);

        string Fmt(decimal v) => v.ToString("N2", CultureInfo.InvariantCulture);

        int idxB01Cable = Array.FindIndex(linesOut, l => l.Contains("B01") && l.Contains("Cable"));
        int idxB01Lamp = Array.FindIndex(linesOut, l => l.Contains("B01") && l.Contains("Lamp"));
        int idxB02 = Array.FindIndex(linesOut, l => l.Contains("B02") && l.Contains("Øst Unmatched"));
        int idxB03 = Array.FindIndex(linesOut, l => l.Contains("B03") && l.Contains("Credit"));
        int idxB04 = Array.FindIndex(linesOut, l => l.Contains("B04") && l.Contains("Null Key"));

        Assert.True(idxB01Cable >= 0 && idxB01Cable < idxB01Lamp && idxB01Lamp < idxB02 && idxB02 < idxB03 && idxB03 < idxB04,
            $"Unexpected row order:\n{fullText}");
        Assert.Contains(Fmt(313.90m), linesOut[idxB01Cable]);
        Assert.Contains(Fmt(194.42m), linesOut[idxB01Lamp]);
        Assert.Contains(Fmt(508.32m), linesOut[idxB01Lamp]);
        Assert.Contains(Fmt(508.32m), linesOut[idxB02]);
        Assert.Contains(Fmt(-715.97m), linesOut[idxB03]);
        Assert.Contains(Fmt(-207.65m), linesOut[idxB03]);
        Assert.Contains(Fmt(-207.65m), linesOut[idxB04]);
    }

    [Fact, InvariantCulture]
    public async Task EmptyRightTableAndAllDeletedRowsPreserveLeftOuterRowsAndDropInnerJoinRows()
    {
        byte[] outerTemplate = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: false);
        byte[] innerTemplate = CreateTwoTableReport(TableJoinType.Inner, withGroupAndTotals: false);

        using var ds = new DataSet();
        var buyers = ds.Tables.Add("Buyers");
        buyers.Columns.Add("BuyerId", typeof(int));
        buyers.Columns.Add("Code", typeof(string));
        buyers.Columns.Add("Name", typeof(string));
        buyers.Columns.Add("Region", typeof(string));
        buyers.Rows.Add(1, "B1", "Nordic Buyer", "Nord");

        var lines = ds.Tables.Add("Lines");
        lines.Columns.Add("LineId", typeof(int));
        lines.Columns.Add("BuyerId", typeof(int));
        lines.Columns.Add("Name", typeof(string));
        lines.Columns.Add("Amount", typeof(decimal));

        using var emptyLinesJson = JsonDocument.Parse("""{"tables":{"Buyers":[{"BuyerId":1,"Code":"B1","Name":"Nordic Buyer","Region":"Nord"}],"Lines":[]}}""");

        // Outer join keeps unmatched left row when right table has 0 rows; inner join produces 0 rows.
        var outerFromJson = await PrintedReport.RenderAsync(outerTemplate, emptyLinesJson.RootElement);
        var outerFromDs = await DataSetReport.RenderAsync(outerTemplate, ds);
        Assert.Empty(outerFromDs.Warnings);
        AssertSamePrint(outerFromJson, outerFromDs);
        Assert.Contains("Nordic Buyer", PrintedReport.ReadPage(outerFromDs.Pdf, 1).Text);

        var innerFromJson = await PrintedReport.RenderAsync(innerTemplate, emptyLinesJson.RootElement);
        var innerFromDs = await DataSetReport.RenderAsync(innerTemplate, ds);
        Assert.Empty(innerFromDs.Warnings);
        AssertSamePrint(innerFromJson, innerFromDs);
        Assert.DoesNotContain("Nordic Buyer", PrintedReport.ReadPage(innerFromDs.Pdf, 1).Text);

        // All rows Deleted in right table behaves identically to an empty right table.
        var deletedLine = lines.Rows.Add(9, 1, "Deleted Line", 42.00m);
        lines.AcceptChanges();
        deletedLine.Delete();
        var outerDeleted = await DataSetReport.RenderAsync(outerTemplate, ds);
        AssertSamePrint(outerFromJson, outerDeleted);
        Assert.Equal(DataRowState.Deleted, deletedLine.RowState);
        Assert.Equal("Deleted Line", deletedLine["Name", DataRowVersion.Original]);
    }

    [Fact, InvariantCulture]
    public async Task UsesSavedReportJoinNotDataSetRelationsAndPreservesAllCallerState()
    {
        byte[] template = CreateTwoTableReport(TableJoinType.Inner, withGroupAndTotals: false);
        byte[] templateSnapshot = (byte[])template.Clone();

        using var ds = new DataSet("CallerSet")
        {
            Namespace = "urn:caller:ns",
            Locale = CultureInfo.GetCultureInfo("nb-NO"),
            CaseSensitive = false
        };
        ds.ExtendedProperties["OwnerTag"] = "keep-me";

        var buyers = ds.Tables.Add("Buyers");
        buyers.Namespace = "urn:caller:buyers";
        var pk = buyers.Columns.Add("BuyerId", typeof(int));
        buyers.Columns.Add("Code", typeof(string));
        buyers.Columns.Add("Name", typeof(string));
        buyers.Columns.Add("Region", typeof(string));
        var altKey = buyers.Columns.Add("AltId", typeof(int));
        buyers.PrimaryKey = [pk];
        buyers.Constraints.Add(new UniqueConstraint("UQ_AltId", altKey));

        var lines = ds.Tables.Add("Lines");
        lines.Namespace = "urn:caller:lines";
        lines.Columns.Add("LineId", typeof(int));
        lines.Columns.Add("BuyerId", typeof(int));
        lines.Columns.Add("Name", typeof(string));
        lines.Columns.Add("Amount", typeof(decimal));
        var altFk = lines.Columns.Add("AltBuyerId", typeof(int));

        // Add a DataSet.Relation on DIFFERENT columns (AltId -> AltBuyerId) than the report's link (BuyerId -> BuyerId).
        var relation = ds.Relations.Add("ConflictingRel", altKey, altFk, createConstraints: true);

        var rUnchanged = buyers.Rows.Add(1, "B1", "Alpha", "Nord", 100);
        var rDeleted = buyers.Rows.Add(2, "B2", "DeletedBuyer", "Nord", 200);
        var rModified = buyers.Rows.Add(3, "B3", "BeforeEdit", "Sør", 300);
        var l1 = lines.Rows.Add(10, 1, "MatchedByReportLink", 12.50m, 300); // AltBuyerId points to Buyer 3, BuyerId points to Buyer 1!
        var l2 = lines.Rows.Add(11, 2, "MatchesDeletedBuyer", 99.00m, 100);
        var l3 = lines.Rows.Add(12, 3, "BeforeLineEdit", 5.00m, 100);
        ds.AcceptChanges();

        rDeleted.Delete();
        rModified["Name"] = "AfterEdit";
        rModified.RowError = "buyer-error";
        rModified.SetColumnError("Name", "col-error");
        l3["Name"] = "AfterLineEdit";
        l3["Amount"] = 7.75m;
        var rAdded = buyers.Rows.Add(4, "B4", "AddedBuyer", "Vest", 400);
        var lAdded = lines.Rows.Add(13, 4, "AddedLine", 1.25m, 400);

        // Open pending edit on unchanged row: must read Proposed value without calling EndEdit.
        rUnchanged.BeginEdit();
        rUnchanged["Name"] = "ProposedAlpha";

        var printed = await DataSetReport.RenderAsync(template, ds);
        Assert.Empty(printed.Warnings);

        var outLines = PdfLines(printed.Pdf);
        string text = string.Join("\n", outLines);
        // Report link joined BuyerId=1 ("ProposedAlpha") to Line 10 ("MatchedByReportLink"), NOT via AltId/ConflictingRel!
        Assert.Contains(outLines, l => l.Contains("B1") && l.Contains("ProposedAlpha") && l.Contains("MatchedByReportLink") && l.Contains("12.50"));
        Assert.Contains(outLines, l => l.Contains("B3") && l.Contains("AfterEdit") && l.Contains("AfterLineEdit") && l.Contains("7.75"));
        Assert.Contains(outLines, l => l.Contains("B4") && l.Contains("AddedBuyer") && l.Contains("AddedLine") && l.Contains("1.25"));
        Assert.DoesNotContain("DeletedBuyer", text);
        Assert.DoesNotContain("MatchesDeletedBuyer", text);
        Assert.DoesNotContain("BeforeEdit", text);
        Assert.DoesNotContain("BeforeLineEdit", text);

        // Assert zero mutation of DataSet, tables, constraints, relations, versions, states, errors, pending edits, or template.
        Assert.Equal(templateSnapshot, template);
        Assert.Equal("CallerSet", ds.DataSetName);
        Assert.Equal("urn:caller:ns", ds.Namespace);
        Assert.Equal("nb-NO", ds.Locale.Name);
        Assert.Equal("keep-me", ds.ExtendedProperties["OwnerTag"]);
        Assert.Same(relation, Assert.Single(ds.Relations.Cast<DataRelation>()));
        Assert.Equal("urn:caller:buyers", buyers.Namespace);
        Assert.Equal("urn:caller:lines", lines.Namespace);
        Assert.Equal([pk], buyers.PrimaryKey);
        Assert.Contains(buyers.Constraints.Cast<Constraint>(), c => c.ConstraintName == "UQ_AltId");
        Assert.Contains(lines.Constraints.Cast<Constraint>(), c => c is ForeignKeyConstraint fk && fk.ConstraintName == "ConflictingRel");
        Assert.Equal(4, buyers.Rows.Count);
        Assert.Equal(DataRowState.Unchanged, rUnchanged.RowState);
        Assert.True(rUnchanged.HasVersion(DataRowVersion.Proposed));
        Assert.Equal("Alpha", rUnchanged["Name", DataRowVersion.Current]);
        Assert.Equal("ProposedAlpha", rUnchanged["Name", DataRowVersion.Proposed]);
        Assert.Equal(DataRowState.Deleted, rDeleted.RowState);
        Assert.Equal("DeletedBuyer", rDeleted["Name", DataRowVersion.Original]);
        Assert.Equal(DataRowState.Modified, rModified.RowState);
        Assert.Equal("BeforeEdit", rModified["Name", DataRowVersion.Original]);
        Assert.Equal("AfterEdit", rModified["Name", DataRowVersion.Current]);
        Assert.Equal("buyer-error", rModified.RowError);
        Assert.Equal("col-error", rModified.GetColumnError("Name"));
        Assert.Equal(DataRowState.Added, rAdded.RowState);
        Assert.Equal(DataRowState.Added, lAdded.RowState);
        rUnchanged.CancelEdit();
    }

    [Fact]
    public async Task RejectsDuplicateNamesNamespacesInvalidNamesAliasesAndQualifiedMismatchesWithoutMutation()
    {
        byte[] outerTemplate = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: false);
        byte[] catalogTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));

        // 1. Null arguments
        using var empty = new DataSet();
        await Assert.ThrowsAsync<ArgumentNullException>(() => DataSetReport.RenderAsync(null!, empty));
        await Assert.ThrowsAsync<ArgumentNullException>(() => DataSetReport.RenderAsync(outerTemplate, null!));

        // 2. Case-only collision in CaseSensitive DataSet
        using (var dupCase = new DataSet { CaseSensitive = true })
        {
            var t1 = dupCase.Tables.Add("Buyers");
            var t2 = dupCase.Tables.Add("buyers");
            t1.Columns.Add("BuyerId", typeof(int));
            t2.Columns.Add("BuyerId", typeof(int));
            var r = t1.Rows.Add(1);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, dupCase));
            Assert.Contains("buyers", err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(DataRowState.Added, r.RowState);
        }

        // 3. Same table name in different namespaces
        using (var dupNs = new DataSet())
        {
            var t1 = new DataTable("Buyers", "urn:ns1");
            var t2 = new DataTable("Buyers", "urn:ns2");
            dupNs.Tables.Add(t1);
            dupNs.Tables.Add(t2);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, dupNs));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
            Assert.Equal("urn:ns1", t1.Namespace);
            Assert.Equal("urn:ns2", t2.Namespace);
        }

        // 4. Case-only collision across different namespaces
        using (var dupBoth = new DataSet())
        {
            dupBoth.Tables.Add(new DataTable("Buyers", "urn:ns1"));
            dupBoth.Tables.Add(new DataTable("buyers", "urn:ns2"));
            await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, dupBoth));
        }

        // 5. Blank/whitespace and invalid UTF-16 table names
        using (var blankName = new DataSet())
        {
            var t = blankName.Tables.Add("Temp");
            t.TableName = "   ";
            await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, blankName));
        }
        foreach (string badTable in new[] { "Buyers\uD800", "Buyers\uDC00" })
        {
            using var badUtf16 = new DataSet();
            badUtf16.Tables.Add(badTable);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, badUtf16));
            Assert.Contains("UTF-16", err.Message, StringComparison.Ordinal);
            Assert.Equal(badTable, badUtf16.Tables[0].TableName);
        }

        // 6. Underlying DB table name ("Customer") instead of saved alias ("Buyers") -> rejected
        using (var wrongAlias = new DataSet())
        {
            wrongAlias.Tables.Add("Customer");
            wrongAlias.Tables.Add("Lines");
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, wrongAlias));
            Assert.Contains("Customer", err.Message, StringComparison.Ordinal);
        }

        // 7. Qualified table name ("dbo.product") or real name ("category") instead of saved alias ("cat_class") -> rejected
        using (var qualifiedTable = BuildProductCatalogDataSet())
        {
            qualifiedTable.Tables["product"]!.TableName = "dbo.product";
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, qualifiedTable));
            Assert.Contains("dbo.product", err.Message, StringComparison.Ordinal);
        }
        using (var realCategory = BuildProductCatalogDataSet())
        {
            realCategory.Tables["cat_class"]!.TableName = "category";
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, realCategory));
            Assert.Contains("category", err.Message, StringComparison.Ordinal);
        }

        // 8. Qualified link column ("Buyers.BuyerId" instead of "BuyerId") -> rejected
        using (var qualifiedLinkCol = new DataSet())
        {
            var b = qualifiedLinkCol.Tables.Add("Buyers");
            b.Columns.Add("Buyers.BuyerId", typeof(int));
            b.Rows.Add(1);
            qualifiedLinkCol.Tables.Add("Lines");
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, qualifiedLinkCol));
            Assert.Contains("BuyerId", err.Message, StringComparison.Ordinal);
        }

        // 9. Duplicate/blank/invalid UTF-16 column names inside a zero-row table -> rejected
        using (var badCol = new DataSet())
        {
            var b = badCol.Tables.Add("Buyers");
            b.CaseSensitive = true;
            b.Columns.Add("Name", typeof(string));
            b.Columns.Add("name", typeof(string));
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, badCol));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
        }
    }

    [Fact, InvariantCulture]
    public async Task MissingOrExtraTablesNeverFallBackToSavedRows()
    {
        string savedOrdersPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/test-inputs/SavedOrders.rpt"));
        Assert.True(File.Exists(savedOrdersPath), $"Missing staged fixture at {savedOrdersPath}. Run node tools/get-saved-rows-fixture.cjs --inputs.");
        byte[] savedTemplate = File.ReadAllBytes(savedOrdersPath);
        var parsed = RptParser.Parse(new MemoryStream(savedTemplate)).Report!;
        string alias = Assert.Single(PrintData.TableAliases(parsed));

        // 1. Empty DataSet -> throws, never falls back to saved rows.
        using (var empty = new DataSet())
        {
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(savedTemplate, empty));
            Assert.Contains(alias, err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Extra unknown table -> throws, never falls back.
        using (var extra = new DataSet())
        {
            extra.Tables.Add(alias);
            extra.Tables.Add("UnexpectedExtra");
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(savedTemplate, extra));
            Assert.Contains("UnexpectedExtra", err.Message, StringComparison.Ordinal);
        }

        // 3. Explicit empty table -> prints 0 rows, not the saved rows embedded in SavedOrders.rpt.
        using var savedPreview = JsonDocument.Parse("{}");
        var withSaved = await PrintedReport.RenderAsync(savedTemplate, savedPreview.RootElement, useSavedRows: true);
        Assert.True(withSaved.SavedRowCount > 0);
        using var emptyTablesJson = JsonDocument.Parse("{\"tables\":" + JsonSerializer.Serialize(new Dictionary<string, object[]> { [alias] = [] }) + "}");
        var emptyFromJson = await PrintedReport.RenderAsync(savedTemplate, emptyTablesJson.RootElement);
        using var explicitEmpty = new DataSet();
        explicitEmpty.Tables.Add(alias);
        var emptyFromDs = await DataSetReport.RenderAsync(savedTemplate, explicitEmpty);
        AssertSamePrint(emptyFromJson, emptyFromDs);
        Assert.NotEqual(PdfLines(withSaved.Pdf), PdfLines(emptyFromDs.Pdf));
    }

    [Fact]
    public async Task RejectsUnsupportedColumnAndProviderTypesWithoutCallingFormatters()
    {
        byte[] template = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: false);
        byte[] templateCopy = (byte[])template.Clone();

        var toxic = new ExplodingFormatter();
        using (var ds = new DataSet())
        {
            var buyers = ds.Tables.Add("Buyers");
            buyers.Columns.Add("BuyerId", typeof(int));
            buyers.Rows.Add(1);

            var lines = ds.Tables.Add("Lines");
            lines.Columns.Add("BadCol", typeof(ExplodingFormatter));
            var row = lines.Rows.Add(toxic);

            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(template, ds));
            Assert.Contains("Lines", err.Message, StringComparison.Ordinal);
            Assert.Contains("BadCol", err.Message, StringComparison.Ordinal);
            Assert.Equal(0, toxic.Calls);
            Assert.Equal(templateCopy, template);
            Assert.Equal(DataRowState.Added, row.RowState);
        }

        foreach (var badType in new[] { typeof(object), typeof(Guid), typeof(DateTimeOffset), typeof(TimeSpan), typeof(byte[]), typeof(char), typeof(SqlString), typeof(SqlDecimal), typeof(SqlInt32) })
        {
            using var ds = new DataSet();
            var t = ds.Tables.Add("Buyers");
            t.Columns.Add("Bad", badType);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(template, ds));
            Assert.Contains("Bad", err.Message, StringComparison.Ordinal);
        }

        // Non-finite float/double and invalid UTF-16 string cell value
        using (var badDouble = new DataSet())
        {
            var b = badDouble.Tables.Add("Buyers");
            b.Columns.Add("BuyerId", typeof(double));
            b.Rows.Add(double.NaN);
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(template, badDouble));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
            Assert.Contains("BuyerId", err.Message, StringComparison.Ordinal);
        }
        using (var badSurrogate = new DataSet())
        {
            var b = badSurrogate.Tables.Add("Buyers");
            b.Columns.Add("Name", typeof(string));
            b.Rows.Add("\uD800");
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(template, badSurrogate));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
            Assert.Contains("Name", err.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task EnforcesSingleCumulativeCellAndByteBudgetsAndRejectsOversizedJoinsAndSchemas()
    {
        byte[] outerTemplate = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: false);

        // 1. Cumulative active cell budget across two tables (1,100,000 + 1,000,000 = 2,100,000 > 2,000,000).
        using (var tooManyCells = new DataSet())
        {
            var t1 = tooManyCells.Tables.Add("Buyers");
            var t2 = tooManyCells.Tables.Add("Lines");
            for (int c = 0; c < 1000; c++)
            {
                t1.Columns.Add("C" + c, typeof(bool));
                t2.Columns.Add("C" + c, typeof(bool));
            }
            for (int r = 0; r < 1100; r++) t1.Rows.Add();
            for (int r = 0; r < 1000; r++) t2.Rows.Add();

            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, tooManyCells));
            Assert.Contains("two million cells", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Cumulative 8 MiB UTF-8 byte budget across two tables (5 MiB + 4 MiB = 9 MiB > 8 MiB).
        using (var tooLargeBytes = new DataSet())
        {
            string oneMeg = new('A', 1024 * 1024);
            var t1 = tooLargeBytes.Tables.Add("Buyers");
            t1.Columns.Add("Name", typeof(string));
            for (int i = 0; i < 5; i++) t1.Rows.Add(oneMeg);

            var t2 = tooLargeBytes.Tables.Add("Lines");
            t2.Columns.Add("Name", typeof(string));
            for (int i = 0; i < 4; i++) t2.Rows.Add(oneMeg);

            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, tooLargeBytes));
            Assert.Contains("8 MiB", err.Message, StringComparison.Ordinal);
        }

        // 3. Container overhead + table keys count toward the 8 MiB budget (exact boundary check).
        using (var keyOverhead = new DataSet())
        {
            // Fill nearly 8 MiB in a single table so {"tables":{"...":...}} pushes total over 8 MiB.
            var t = keyOverhead.Tables.Add("Buyers");
            t.Columns.Add("A", typeof(string));
            // Raw array for 1 row of {"A":"..."} is [{"A":"..."}] = 10 + payloadLen bytes.
            // With {"tables":{"Buyers":...}} wrapper (+22 bytes), payloadLen = 8 MiB - 20 fits flat array (8 MiB - 10)
            // but exceeds 8 MiB with the DataSet container overhead (+12 bytes over limit).
            int payloadLen = TablePrintInput.MaxJsonBytes - 20;
            t.Rows.Add(new string('X', payloadLen));

            using (var flat = TablePrintInput.FromTable(t))
                Assert.True(flat.RootElement.GetRawText().Length <= TablePrintInput.MaxJsonBytes);

            var err = Assert.Throws<ArgumentException>(() => TablePrintInput.FromDataSet(keyOverhead));
            Assert.Contains("8 MiB", err.Message, StringComparison.Ordinal);
        }

        // 4. Many empty tables with long names exceed the 8 MiB UTF-8 budget.
        using (var manyEmptyTables = new DataSet())
        {
            string pad = new('T', 86_000);
            for (int i = 0; i < 100; i++)
                manyEmptyTables.Tables.Add($"{i:D3}_{pad}");

            var err = Assert.Throws<ArgumentException>(() => TablePrintInput.FromDataSet(manyEmptyTables));
            Assert.Contains("8 MiB", err.Message, StringComparison.Ordinal);
        }

        // 5. Deleted rows do not count toward the two-million active cell budget.
        using (var deletedNotCounted = new DataSet())
        {
            var t1 = deletedNotCounted.Tables.Add("Buyers");
            var t2 = deletedNotCounted.Tables.Add("Lines");
            for (int c = 0; c < 1000; c++)
            {
                t1.Columns.Add("C" + c, typeof(bool));
                t2.Columns.Add("C" + c, typeof(bool));
            }
            for (int r = 0; r < 1100; r++) t1.Rows.Add();
            for (int r = 0; r < 1000; r++) t2.Rows.Add();
            deletedNotCounted.AcceptChanges();
            for (int r = 1; r < t1.Rows.Count; r++) t1.Rows[r].Delete();
            for (int r = 1; r < t2.Rows.Count; r++) t2.Rows[r].Delete();

            using var ok = TablePrintInput.FromDataSet(deletedNotCounted);
            Assert.Equal(1, ok.RootElement.GetProperty("tables").GetProperty("Buyers").GetArrayLength());
            Assert.Equal(1, ok.RootElement.GetProperty("tables").GetProperty("Lines").GetArrayLength());
        }

        // 6. Joined output explosion (> 2,000,000 cells after join from tiny inputs: 1,000 x 1,000 x 4 columns = 4M cells).
        using (var joinExplosion = new DataSet())
        {
            var b = joinExplosion.Tables.Add("Buyers");
            b.Columns.Add("BuyerId", typeof(int));
            var l = joinExplosion.Tables.Add("Lines");
            l.Columns.Add("BuyerId", typeof(int));
            for (int i = 0; i < 1000; i++)
            {
                b.Rows.Add(1);
                l.Rows.Add(1);
            }
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, joinExplosion));
            Assert.Contains("two million cells", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 7. Rejected schemas: invalid report bytes and OLAP grid report.
        using (var simple = new DataSet())
        {
            simple.Tables.Add("Buyers");
            byte[] invalidBytes = [1, 2, 3, 4];
            byte[] invalidCopy = (byte[])invalidBytes.Clone();
            await Assert.ThrowsAsync<InvalidDataException>(() => DataSetReport.RenderAsync(invalidBytes, simple));
            Assert.Equal(invalidCopy, invalidBytes);

            byte[] olap = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "OlapGrid.rpt"));
            await Assert.ThrowsAsync<InvalidDataException>(() => DataSetReport.RenderAsync(olap, simple));
        }
    }

    [Fact]
    public void ExactCellSemanticsMatchDataTableReportAcrossSupportedTypesAndSurrogatePairs()
    {
        using var ds = new DataSet();
        var t = ds.Tables.Add("Entry");
        t.Columns.Add("Text", typeof(string));
        t.Columns.Add("Flag", typeof(bool));
        t.Columns.Add("Big", typeof(long));
        t.Columns.Add("Amount", typeof(decimal));
        t.Columns.Add("FloatVal", typeof(double));
        t.Columns.Add("Stamp", typeof(DateTime));
        t.Columns.Add("Day", typeof(DateOnly));
        t.Columns.Add("Clock", typeof(TimeOnly));
        t.Rows.Add("A\U0001F389B", true, long.MaxValue, -12.30m, -0.0,
            new DateTime(2025, 10, 1, 6, 5, 7, 125, DateTimeKind.Utc),
            new DateOnly(2025, 10, 1),
            new TimeOnly(9, 41, 30));

        using var fromTable = TablePrintInput.FromTable(t);
        using var fromSet = TablePrintInput.FromDataSet(ds);
        Assert.Equal(fromTable.RootElement.GetRawText(), fromSet.RootElement.GetProperty("tables").GetProperty("Entry").GetRawText());
    }

    [Fact, InvariantCulture]
    public async Task RejectsTableQualifiedColumnNamesWhileAllowingUnrelatedLiteralDots()
    {
        byte[] catalogTemplate = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        byte[] catalogSnapshot = (byte[])catalogTemplate.Clone();
        byte[] outerTemplate = CreateTwoTableReport(TableJoinType.LeftOuter, withGroupAndTotals: false);

        // 1. Observed silent-loss case: non-link "product.name" in "product" (with caller state preservation).
        using (var ds = BuildProductCatalogDataSet())
        {
            var product = ds.Tables["product"]!;
            product.Columns["name"]!.ColumnName = "product.name";
            var supplier = ds.Tables["supplier"]!;
            var rel = ds.Relations.Add("ProdSupp", supplier.Columns["supplier_id"]!, product.Columns["supplier_id"]!, createConstraints: false);
            product.AcceptChanges();
            var first = product.Rows[0];
            first["sku"] = "DESK-EDITED";
            first.RowError = "keep-err";
            first.BeginEdit();
            first["sku"] = "DESK-PROPOSED";

            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, ds));
            Assert.Contains("product", err.Message, StringComparison.Ordinal);
            Assert.Contains("product.name", err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);

            // Caller state and template bytes remain untouched on failure.
            Assert.Equal(catalogSnapshot, catalogTemplate);
            Assert.Equal("product.name", product.Columns[1].ColumnName);
            Assert.Same(rel, Assert.Single(ds.Relations.Cast<DataRelation>()));
            Assert.Equal(DataRowState.Modified, first.RowState);
            Assert.True(first.HasVersion(DataRowVersion.Proposed));
            Assert.Equal("DESK-A", first["sku", DataRowVersion.Original]);
            Assert.Equal("DESK-EDITED", first["sku", DataRowVersion.Current]);
            Assert.Equal("DESK-PROPOSED", first["sku", DataRowVersion.Proposed]);
            Assert.Equal("keep-err", first.RowError);
            first.CancelEdit();
        }

        // 2. Alias from another supplied table ("supplier.name" inside "product", and "Lines.Name" inside "Buyers").
        using (var ds = BuildProductCatalogDataSet())
        {
            ds.Tables["product"]!.Columns["name"]!.ColumnName = "supplier.name";
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, ds));
            Assert.Contains("product", err.Message, StringComparison.Ordinal);
            Assert.Contains("supplier.name", err.Message, StringComparison.Ordinal);
            Assert.Contains("supplier", err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }
        using (var ds = new DataSet())
        {
            var b = ds.Tables.Add("Buyers");
            b.Columns.Add("BuyerId", typeof(int));
            b.Columns.Add("Lines.Name", typeof(string));
            b.Rows.Add(1, "Spoofed");
            var l = ds.Tables.Add("Lines");
            l.Columns.Add("BuyerId", typeof(int));
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, ds));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
            Assert.Contains("Lines.Name", err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Duplicate with the bare column ("name" and "product.name" both present in "product").
        using (var ds = BuildProductCatalogDataSet())
        {
            var product = ds.Tables["product"]!;
            product.Columns.Add("product.name", typeof(string));
            product.Rows[0]["product.name"] = "Duplicate";
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, ds));
            Assert.Contains("product", err.Message, StringComparison.Ordinal);
            Assert.Contains("product.name", err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Case variants ("PRODUCT.Name" and "SUPPLIER.name").
        foreach (string variant in new[] { "PRODUCT.Name", "SUPPLIER.name" })
        {
            using var ds = BuildProductCatalogDataSet();
            ds.Tables["product"]!.Columns["name"]!.ColumnName = variant;
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, ds));
            Assert.Contains("product", err.Message, StringComparison.Ordinal);
            Assert.Contains(variant, err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 5. Zero-row table with qualified column name (both own alias and another table's alias).
        foreach (string qualified in new[] { "Buyers.Name", "Lines.Name" })
        {
            using var ds = new DataSet();
            var b = ds.Tables.Add("Buyers");
            b.Columns.Add(qualified, typeof(string));
            ds.Tables.Add("Lines");
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(outerTemplate, ds));
            Assert.Contains("Buyers", err.Message, StringComparison.Ordinal);
            Assert.Contains(qualified, err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 6. Qualified link column ("product.supplier_id") still rejected.
        using (var ds = BuildProductCatalogDataSet())
        {
            ds.Tables["product"]!.Columns["supplier_id"]!.ColumnName = "product.supplier_id";
            var err = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(catalogTemplate, ds));
            Assert.Contains("product.supplier_id", err.Message, StringComparison.Ordinal);
            Assert.Contains("supplier_id", err.Message, StringComparison.Ordinal);
        }

        // 7. Table alias containing a dot ("dbo.Orders") rejects "dbo.Orders.Total" (and case variant)
        //    but does NOT reject unrelated literal dotted column "v1.total" or "dbo.total".
        using (var dottedAlias = new DataSet())
        {
            var orders = dottedAlias.Tables.Add("dbo.Orders");
            orders.Columns.Add("DBO.ORDERS.Total", typeof(decimal));
            var err = Assert.Throws<ArgumentException>(() => TablePrintInput.FromDataSet(dottedAlias));
            Assert.Contains("dbo.Orders", err.Message, StringComparison.Ordinal);
            Assert.Contains("DBO.ORDERS.Total", err.Message, StringComparison.Ordinal);
            Assert.Contains("bare", err.Message, StringComparison.OrdinalIgnoreCase);
        }
        using (var dottedAliasOther = new DataSet())
        {
            dottedAliasOther.Tables.Add("dbo.Orders");
            var lines = dottedAliasOther.Tables.Add("Lines");
            lines.Columns.Add("dbo.Orders.Total", typeof(decimal));
            var err = Assert.Throws<ArgumentException>(() => TablePrintInput.FromDataSet(dottedAliasOther));
            Assert.Contains("Lines", err.Message, StringComparison.Ordinal);
            Assert.Contains("dbo.Orders.Total", err.Message, StringComparison.Ordinal);
        }

        // 8. Control: unrelated literal column names containing dots remain accepted in ToJson and RenderAsync.
        using (var literalDot = BuildProductCatalogDataSet())
        {
            var product = literalDot.Tables["product"]!;
            product.Columns.Add("v1.0", typeof(string));
            product.Columns.Add("price.usd", typeof(decimal));
            product.Rows[0]["v1.0"] = "revA";
            product.Rows[0]["price.usd"] = 180m;

            using var json = TablePrintInput.FromDataSet(literalDot);
            Assert.Equal("revA", json.RootElement.GetProperty("tables").GetProperty("product")[0].GetProperty("v1.0").GetString());
            Assert.Equal(180m, json.RootElement.GetProperty("tables").GetProperty("product")[0].GetProperty("price.usd").GetDecimal());

            var rendered = await DataSetReport.RenderAsync(catalogTemplate, literalDot);
            Assert.Empty(rendered.Warnings);
            string text = PrintedReport.ReadPage(rendered.Pdf, 1).Text;
            Assert.Contains("Fir Desk", text);
            Assert.Contains("Linen Chair", text);
        }
    }

    [Fact]
    public async Task PrintsGroupedSubreportFromOneDataSetMatchingJson()
    {
        byte[] template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawingsSubreport.rpt"));
        byte[] snapshot = [.. template];

        using var ds = new DataSet("GroupedCustomers");
        var customer = ds.Tables.Add("customer");
        customer.Columns.Add("account_code", typeof(string));
        customer.Columns.Add("name", typeof(string));
        customer.Columns.Add("country", typeof(string));
        customer.Columns.Add("tier", typeof(string));
        customer.Columns.Add("credit_limit", typeof(decimal));
        customer.Rows.Add("A01", "Alpha Supply", "Norway", "Key", 100.00m);
        customer.Rows.Add("B02", "Birch Trading", "Norway", "Standard", 50.00m);
        customer.Rows.Add("C03", "Cedar Works", "Sweden", "Key", -25.00m);

        var fromDataSet = await DataSetReport.RenderAsync(template, ds);
        Assert.Empty(fromDataSet.Warnings);
        Assert.Equal(snapshot, template);

        using var jsonDoc = JsonDocument.Parse("""
        {
          "tables": {
            "customer": [
              {"account_code":"A01","name":"Alpha Supply","country":"Norway","tier":"Key","credit_limit":100.00},
              {"account_code":"B02","name":"Birch Trading","country":"Norway","tier":"Standard","credit_limit":50.00},
              {"account_code":"C03","name":"Cedar Works","country":"Sweden","tier":"Key","credit_limit":-25.00}
            ]
          },
          "subreports": {
            "/1": {
              "tables": {
                "customer": [
                  {"account_code":"A01","name":"Alpha Supply","country":"Norway","tier":"Key","credit_limit":100.00},
                  {"account_code":"B02","name":"Birch Trading","country":"Norway","tier":"Standard","credit_limit":50.00},
                  {"account_code":"C03","name":"Cedar Works","country":"Sweden","tier":"Key","credit_limit":-25.00}
                ]
              }
            }
          }
        }
        """);
        var fromJson = await PrintedReport.RenderAsync(template, jsonDoc.RootElement);
        Assert.Empty(fromJson.Warnings);

        var dsPage = PrintedReport.ReadPage(fromDataSet.Pdf, 1);
        var jsonPage = PrintedReport.ReadPage(fromJson.Pdf, 1);
        Assert.Equal(jsonPage.Count, dsPage.Count);
        Assert.Equal(jsonPage.Text, dsPage.Text);
        Assert.Contains("Alpha Supply", dsPage.Text);
        Assert.Contains("100.00", dsPage.Text);
        Assert.Contains("50.00", dsPage.Text);
        Assert.Contains("-25.00", dsPage.Text);
    }

    [Fact]
    public async Task PrintsDistinctParentAndSubreportTablesFromOneDataSetAndRejectsMissingOrExtraTables()
    {
        var childDoc = ReportDocument.Open(ReportDocument.CreateFromTable("ChildItem", [
            new("ItemId", TableColumnType.Integer),
            new("Description", TableColumnType.Text),
            new("Amount", TableColumnType.Decimal)
        ]));
        int childDetails = childDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        childDoc = ReportDocument.Open(childDoc.InsertControl(new("", childDetails, "Field", "ItemDesc", new(0, 0, 2600, 240))
            { Binding = "ChildItem.Description" }));
        byte[] childTemplate = childDoc.InsertControl(new("", childDetails, "Field", "ItemAmt", new(2700, 0, 1400, 240))
            { Binding = "ChildItem.Amount" });

        var parentDoc = ReportDocument.Open(ReportDocument.CreateFromTable("ParentAcct", [
            new("AcctId", TableColumnType.Integer),
            new("AcctName", TableColumnType.Text)
        ]));
        int parentDetails = parentDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        parentDoc = ReportDocument.Open(parentDoc.InsertControl(new("", parentDetails, "Field", "AcctLabel", new(0, 0, 3000, 240))
            { Binding = "ParentAcct.AcctName" }));
        int footer = parentDoc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] combined = parentDoc.InsertControl(new("", footer, "Subreport", "ChildDetails", new(0, 0, 6000, 1200))
        {
            Report = childTemplate
        });

        using var ds = new DataSet("ParentAndChild");
        var parents = ds.Tables.Add("ParentAcct");
        parents.Columns.Add("AcctId", typeof(int));
        parents.Columns.Add("AcctName", typeof(string));
        parents.Rows.Add(1, "Nordic Timber");

        var items = ds.Tables.Add("ChildItem");
        items.Columns.Add("ItemId", typeof(int));
        items.Columns.Add("Description", typeof(string));
        items.Columns.Add("Amount", typeof(decimal));
        items.Rows.Add(10, "Pine Beam", 425.50m);
        items.Rows.Add(11, "Oak Plank", 190.25m);

        var fromDataSet = await DataSetReport.RenderAsync(combined, ds);
        Assert.Empty(fromDataSet.Warnings);
        string text = PrintedReport.ReadPage(fromDataSet.Pdf, 1).Text;
        Assert.Contains("Nordic Timber", text);
        Assert.Contains("Pine Beam", text);
        Assert.Contains("Oak Plank", text);

        // Equivalent JSON produces identical page count and text.
        using var jsonDoc = JsonDocument.Parse("""
        {
          "tables": { "ParentAcct": [{"AcctId":1,"AcctName":"Nordic Timber"}] },
          "subreports": {
            "ChildDetails": {
              "tables": {
                "ChildItem": [
                  {"ItemId":10,"Description":"Pine Beam","Amount":425.50},
                  {"ItemId":11,"Description":"Oak Plank","Amount":190.25}
                ]
              }
            }
          }
        }
        """);
        var fromJson = await PrintedReport.RenderAsync(combined, jsonDoc.RootElement);
        Assert.Equal(PrintedReport.ReadPage(fromJson.Pdf, 1).Text, text);

        // Missing child table is rejected (no silent fallback to saved rows).
        using var missingChild = new DataSet();
        missingChild.Tables.Add(parents.Copy());
        var missingErr = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(combined, missingChild));
        Assert.Contains("ChildItem", missingErr.Message, StringComparison.Ordinal);

        // Unknown extra table is rejected.
        using var extraTable = ds.Copy();
        extraTable.Tables.Add("StrayTable").Columns.Add("Id", typeof(int));
        var extraErr = await Assert.ThrowsAsync<ArgumentException>(() => DataSetReport.RenderAsync(combined, extraTable));
        Assert.Contains("StrayTable", extraErr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrintsExplicitSubreportDataSetOverridesAndEnforcesCombinedBudgets()
    {
        byte[] template = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        using var fixtureJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")));

        using var mainDs = new DataSet("Main");
        var mainCust = mainDs.Tables.Add("CReport_Models_Customer");
        mainCust.Columns.Add("CustomerID", typeof(int));
        mainCust.Columns.Add("CustomerName", typeof(string));
        mainCust.Columns.Add("CustomerCity", typeof(string));
        mainCust.Columns.Add("CustomerBalance", typeof(decimal));
        mainCust.Columns.Add("CustomerCountry", typeof(string));
        mainCust.Columns.Add("CustomerEmail", typeof(string));
        mainCust.Rows.Add(1, "ParentA", "CityA", 10m);
        mainCust.Rows.Add(2, "ParentB", "CityB", 20m);

        using var childDs = new DataSet("OrderLines");
        var childCust = childDs.Tables.Add("CReport_Models_Customer");
        childCust.Columns.Add("CustomerID", typeof(int));
        childCust.Columns.Add("CustomerName", typeof(string));
        childCust.Columns.Add("CustomerCity", typeof(string));
        childCust.Columns.Add("CustomerBalance", typeof(decimal));
        childCust.Columns.Add("CustomerCountry", typeof(string));
        childCust.Columns.Add("CustomerEmail", typeof(string));
        childCust.Rows.Add(11, "LineOne", "ParentA", 1m);
        childCust.Rows.Add(12, "LineTwo", "ParentA", 2m);
        childCust.Rows.Add(13, "LineAlt", "CityA", 3m);
        childCust.Rows.Add(14, "Orphan", "Absent", 4m);

        var fromDataSet = await DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet> { ["OrderLines"] = childDs });
        var fromJson = await PrintedReport.RenderAsync(template, fixtureJson.RootElement);
        Assert.Empty(fromDataSet.Warnings);
        Assert.Equal(PrintedReport.ReadPage(fromJson.Pdf, 1).Text, PrintedReport.ReadPage(fromDataSet.Pdf, 1).Text);

        // Unknown subreport key throws ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet> { ["NoSuchChild"] = childDs }));

        // Invalid subreport DataSet throws ArgumentException before parsing an invalid template.
        using var badChild = new DataSet();
        badChild.Tables.Add("Bad").Columns.Add("Obj", typeof(object));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync("not-an-rpt"u8.ToArray(), mainDs, new Dictionary<string, DataSet> { ["OrderLines"] = badChild }));

        // Combined 8 MiB JSON limit across main and subreport is enforced.
        using var bigMain = new DataSet();
        var bm = bigMain.Tables.Add("CReport_Models_Customer");
        bm.Columns.Add("CustomerName", typeof(string));
        bm.Rows.Add(new string('A', 4_500_000));
        using var bigChild = new DataSet();
        var bc = bigChild.Tables.Add("CReport_Models_Customer");
        bc.Columns.Add("CustomerName", typeof(string));
        bc.Rows.Add(new string('B', 4_500_000));
        var sizeErr = await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync(template, bigMain, new Dictionary<string, DataSet> { ["OrderLines"] = bigChild }));
        Assert.Contains("8 MiB", sizeErr.Message, StringComparison.Ordinal);

        // Combined 2,000,000-cell limit across main and subreport is enforced.
        using var wideMain = new DataSet();
        var wm = wideMain.Tables.Add("CReport_Models_Customer");
        wm.Columns.Add("CustomerName", typeof(string));
        for (int i = 0; i < 1_100_000; i++) wm.Rows.Add("x");
        using var wideChild = new DataSet();
        var wc = wideChild.Tables.Add("CReport_Models_Customer");
        wc.Columns.Add("CustomerName", typeof(string));
        for (int i = 0; i < 1_000_000; i++) wc.Rows.Add("y");
        var cellErr = await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync(template, wideMain, new Dictionary<string, DataSet> { ["OrderLines"] = wideChild }));
        Assert.Contains("two million cells", cellErr.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SiblingPlacementsSharingScopeSupportIndividualOverridesAndDefaultRouting()
    {
        static DataSet MakeCustomerDataSet(string label, params (int Id, string Name, string City, decimal Balance)[] rows)
        {
            var ds = new DataSet(label);
            var t = ds.Tables.Add("CReport_Models_Customer");
            t.Columns.Add("CustomerID", typeof(int));
            t.Columns.Add("CustomerName", typeof(string));
            t.Columns.Add("CustomerCity", typeof(string));
            t.Columns.Add("CustomerBalance", typeof(decimal));
            t.Columns.Add("CustomerCountry", typeof(string));
            t.Columns.Add("CustomerEmail", typeof(string));
            foreach (var r in rows) t.Rows.Add(r.Id, r.Name, r.City, r.Balance);
            return ds;
        }

        byte[] linked = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.rpt"));
        byte[] named = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SubreportNames.rpt"));

        using var mainDs = MakeCustomerDataSet("Main",
            (1, "ParentA", "CityA", 10m),
            (2, "ParentB", "CityB", 20m));
        using var byNameDs = MakeCustomerDataSet("ByName",
            (11, "NameOnlyRow", "ParentA", 1m));
        using var byCityDs = MakeCustomerDataSet("ByCity",
            (12, "CityOnlyRow", "CityA", 2m));

        // Distinct overrides for sibling placements sharing scope /7.
        var bothDistinct = await DataSetReport.RenderAsync(linked, mainDs, new Dictionary<string, DataSet>
        {
            ["ByName"] = byNameDs,
            ["ByCity"] = byCityDs
        });
        Assert.Empty(bothDistinct.Warnings);
        string bothText = PrintedReport.ReadPage(bothDistinct.Pdf, 1).Text;
        Assert.Contains("NameOnlyRow", bothText);
        Assert.Contains("CityOnlyRow", bothText);

        // Overriding only one sibling still routes the other sibling from the default DataSet.
        using var mainWithCityMatch = MakeCustomerDataSet("MainPlus",
            (1, "ParentA", "CityA", 10m),
            (3, "DefaultCityRow", "CityA", 30m));
        var partial = await DataSetReport.RenderAsync(linked, mainWithCityMatch, new Dictionary<string, DataSet>
        {
            ["ByName"] = byNameDs
        });
        Assert.Empty(partial.Warnings);
        string partialText = PrintedReport.ReadPage(partial.Pdf, 1).Text;
        Assert.Contains("NameOnlyRow", partialText);
        Assert.Contains("DefaultCityRow", partialText);

        // Second placement of shared scope /7 in SubreportNames.rpt ("By_Map") can be overridden by name.
        using var namedOverrideDs = MakeCustomerDataSet("ByMap",
            (77, "MapOverride", "CityA", 9m));
        var secondNamed = await DataSetReport.RenderAsync(named, mainWithCityMatch, new Dictionary<string, DataSet>
        {
            ["By_Map"] = namedOverrideDs
        });
        Assert.Empty(secondNamed.Warnings);
        string namedText = PrintedReport.ReadPage(secondNamed.Pdf, 1).Text;
        Assert.Contains("77", namedText);
        Assert.Contains("ParentA", namedText);
    }

    [Fact]
    public async Task AmbiguousOverrideKeyAcrossDistinctSubreportScopesIsRejected()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        var doc = ReportDocument.Open(basic);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] withFirst = doc.InsertControl(new("", footer, "Subreport", "TotalsOne", new(0, 0, 4000, 600))
        {
            Report = basic,
            ReportName = "Totals"
        });
        var doc2 = ReportDocument.Open(withFirst);
        int footer2 = doc2.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] template = doc2.InsertControl(new("", footer2, "Subreport", "TotalsTwo", new(4200, 0, 4000, 600))
        {
            Report = basic,
            ReportName = "Totals"
        });

        static DataSet MakeCust(string name)
        {
            var ds = new DataSet();
            var t = ds.Tables.Add("customer");
            t.Columns.Add("name", typeof(string));
            t.Columns.Add("account_code", typeof(string));
            t.Columns.Add("tier", typeof(string));
            t.Columns.Add("credit_limit", typeof(decimal));
            t.Rows.Add(name, "A1", "T", 10m);
            return ds;
        }

        using var mainDs = MakeCust("MainCust");
        using var childOne = MakeCust("ChildOne");
        using var childTwo = MakeCust("ChildTwo");

        var err = await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet> { ["Totals"] = childOne }));
        Assert.Contains("multiple subreports", err.Message, StringComparison.OrdinalIgnoreCase);

        var scoped = await DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet>
        {
            ["/1"] = childOne,
            ["/2"] = childTwo
        });
        Assert.Empty(scoped.Warnings);
        string text = PrintedReport.ReadPage(scoped.Pdf, 1).Text;
        Assert.Contains("ChildOne", text);
        Assert.Contains("ChildTwo", text);

        static object[] Rows(string name) =>
            [new { name, account_code = "A1", tier = "T", credit_limit = 10m }];
        static JsonElement Preview(Dictionary<string, object> subreports) =>
            JsonSerializer.SerializeToElement(new { rows = Rows("MainCust"), subreports });

        var byScope = await PrintedReport.RenderAsync(template, Preview(new()
        {
            ["/1"] = Rows("ChildOne"),
            ["/2"] = Rows("ChildTwo")
        }));
        Assert.Empty(byScope.Warnings);
        Assert.Equal(text, PrintedReport.ReadPage(byScope.Pdf, 1).Text);

        var ambiguous = Preview(new() { ["totals.RPT"] = Rows("ChildOne") });
        var ambiguousError = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(template, ambiguous));
        Assert.Contains("multiple subreports", ambiguousError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/1", ambiguousError.Message);
        Assert.Contains("/2", ambiguousError.Message);
    }

    [Fact]
    public async Task ExplicitOverrideAllowsDefaultDataSetToKeepOverriddenChildTableAlias()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        byte[] catalog = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        var doc = ReportDocument.Open(basic);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] template = doc.InsertControl(new("", footer, "Subreport", "CatalogChild", new(0, 0, 10400, 2400))
        {
            Report = catalog,
            ReportName = "CatalogChild"
        });

        using var mainDs = new DataSet("Combined");
        var customer = mainDs.Tables.Add("customer");
        customer.Columns.Add("name", typeof(string));
        customer.Columns.Add("account_code", typeof(string));
        customer.Columns.Add("tier", typeof(string));
        customer.Columns.Add("credit_limit", typeof(decimal));
        customer.Rows.Add("MainCust", "A1", "T", 10m);

        // Keep a saved alias belonging only to the overridden child inside mainDs.
        var defaultProduct = mainDs.Tables.Add("product");
        defaultProduct.Columns.Add("product_id", typeof(int));
        defaultProduct.Columns.Add("name", typeof(string));
        defaultProduct.Rows.Add(99, "DEFAULT-PROD");

        using var overrideDs = BuildProductCatalogDataSet();
        overrideDs.Tables["product"]!.Rows[0]["name"] = "OVERRIDE-PROD";

        // Keeping the child's saved alias ('product') in mainDs must not throw when CatalogChild is explicitly overridden.
        var rendered = await DataSetReport.RenderAsync(template, mainDs, new Dictionary<string, DataSet> { ["CatalogChild"] = overrideDs });
        Assert.Empty(rendered.Warnings);
        string text = string.Join("\n", PdfLines(rendered.Pdf));
        Assert.Contains("OVERRIDE-PROD", text);
        Assert.DoesNotContain("DEFAULT-PROD", text);
    }

    [Fact]
    public async Task JsonEnvelopeLimitRefusesOversizedDataSetBeforeParsingTemplate()
    {
        using var ds = new DataSet();
        var t = ds.Tables.Add("Buyers");
        t.Columns.Add("A", typeof(string));
        // The table array alone fits under 8 MiB, while {"tables":{"Buyers":[{"A":"..."}]}} exceeds 8 MiB.
        t.Rows.Add(new string('x', TablePrintInput.MaxJsonBytes - 20));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            DataSetReport.RenderAsync("not-an-rpt"u8.ToArray(), ds));
        Assert.Contains("8 MiB", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnDemandSubreportDoesNotRequireTablesInDefaultDataSet()
    {
        byte[] basic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        byte[] catalog = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ProductCatalog.rpt"));
        var doc = ReportDocument.Open(basic);
        int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer");
        byte[] withSub = doc.InsertControl(new("", footer, "Subreport", "LazyCatalog", new(0, 0, 6000, 600))
        {
            Report = catalog,
            ReportName = "LazyCatalog"
        });
        var doc2 = ReportDocument.Open(withSub);
        var subObj = doc2.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "LazyCatalog");
        byte[] template = doc2.SetObjectFormat(new(new("", subObj.FormatIndex!.Value), [new("OnDemand", "true")]));

        using var mainDs = new DataSet("MainOnly");
        var customer = mainDs.Tables.Add("customer");
        customer.Columns.Add("name", typeof(string));
        customer.Columns.Add("account_code", typeof(string));
        customer.Columns.Add("tier", typeof(string));
        customer.Columns.Add("credit_limit", typeof(decimal));
        customer.Rows.Add("MainCust", "A1", "T", 10m);

        var rendered = await DataSetReport.RenderAsync(template, mainDs);
        Assert.Empty(rendered.Warnings);
        Assert.Contains("MainCust", PrintedReport.ReadPage(rendered.Pdf, 1).Text);
    }
}
