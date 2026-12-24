using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

// Use Visual Studio's EngineJson and EngineTransport with the desktop worker protocol.
// Requests that would connect to a server stop at the worker's reader.
public sealed class VisualStudioWorkerBoundaryTests : IDisposable
{
    private const string Data = """{"parameters":{"Region":"Øst/Vest"},"rows":[{"amount":150.0300,"due":"2026-03-31"}]}""";
    private static readonly byte[] Template = [0xD0, 0xCF, 0x11, 0xE0, 0, 255];
    private static readonly string Database = Path.Combine(AppContext.BaseDirectory, "PreviewCustomers.sqlite");
    private readonly string folder = Directory.CreateTempSubdirectory("rptstudio-vs-boundary-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    // These five commands belong to the browser editor and VS Code. Visual Studio uses
    // edit-v1 for design changes, commits the returned bytes to disk itself and lists
    // the printers in the Windows print dialog.
    private static readonly string[] OtherClients = ["save", "save-design", "insert-control", "commit-file", "print-queues"];

    private static string[] Inventory()
    {
        var field = typeof(EditorWorker).GetField("Commands", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        var commands = Assert.IsAssignableFrom<IDictionary>(field.GetValue(null));
        return commands.Keys.Cast<string>().ToArray();
    }

    // The first parameter of each theory is the command it exercises. Derive coverage
    // from the actual cases so removing a test or adding a command breaks this check.
    private static string[] Cases() => typeof(VisualStudioWorkerBoundaryTests).GetMethods()
        .Where(m => m.GetCustomAttribute<TheoryAttribute>() is { Skip: null })
        .SelectMany(m => m.GetCustomAttributes<InlineDataAttribute>().SelectMany(row => row.GetData(m)))
        .Select(row => Assert.IsType<string>(row[0])).Distinct(StringComparer.Ordinal).ToArray();

    private static string[] Gaps(IEnumerable<string> inventory, string[] cases) =>
        inventory.Except(OtherClients).Except(cases).Concat(cases.Concat(OtherClients).Except(inventory)).ToArray();

    [Fact]
    public void EveryVisualStudioCommandHasATest()
    {
        var cases = Cases();
        Assert.Empty(cases.Intersect(OtherClients));
        Assert.Empty(Gaps(Inventory(), cases));
    }

    [Fact]
    public void TheCoverageGateNamesAMissingAndAStaleCommand()
    {
        var cases = Cases();
        Assert.Equal(["export-fictional"], Gaps([.. Inventory(), "export-fictional"], cases));
        Assert.Equal(["print-page"], Gaps(Inventory().Where(c => c != "print-page"), cases));
        Assert.Equal(["edit-v1"], Gaps(Inventory(), cases.Where(c => c != "edit-v1").ToArray()));
    }

    private static async Task<(int Exit, byte[] Output, string Error)> RunWorker(string command, byte[] file, byte[]? request,
        byte[]? clockOrigins = null)
    {
        using var input = new MemoryStream();
        await Host.EngineTransport.WriteInputAsync(input, file, request, clockOrigins);
        input.Position = 0;
        using var output = new MemoryStream();
        using var error = new StringWriter();
        int exit = await EditorWorker.Run([command], input, output, error);
        return (exit, output.ToArray(), error.ToString().Trim());
    }

    private static async Task<byte[]> Worker(string command, byte[] file, byte[]? request, byte[]? clockOrigins = null)
    {
        var result = await RunWorker(command, file, request, clockOrigins);
        Assert.True(result.Exit == 0, $"{command} exited with {result.Exit}: {result.Error}");
        Assert.Empty(result.Error);
        return result.Output;
    }

    // For commands that would reach SQL Server or render, stop at the worker's reader with the desktop options.
    // A print job stops there too: a test must never reach a printer.
    private static async Task<EditorProtocol> Framed(byte[] file, byte[] request, bool frameFile = false)
    {
        var input = new MemoryStream();
        await Host.EngineTransport.WriteInputAsync(input, file, request, null, frameFile);
        input.Position = 0;
        return new EditorProtocol(input, Stream.Null, JsonSerializerOptions.Default);
    }

    private static string? Optional(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static byte[] Fixture(string file) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, file));

    private static Task<byte[]> InsertField(byte[] report, string name, string binding, int left, int width) =>
        Worker("edit-v1", report, Host.EngineJson.Serialize(new Host.TemplateWrite
        {
            Revision = ReportDocument.Open(report).Layout.Revision!,
            Insert = new()
            {
                Section = 2, Kind = "Field", Name = name, Binding = binding,
                Bounds = new() { Left = left, Width = width, Height = 240 }
            }
        }));

    [Theory]
    [InlineData("inspect")]
    [InlineData("edit-v1")]
    public async Task TheInspectedRevisionCanSaveANestedLabelEdit(string command)
    {
        byte[] report = ReportDocument.Open(ReportDocument.CreateBlank())
            .InsertControl(new("", 2, "Text", "Caption", new(120, 10, 3100, 240), "Original"));
        var layout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Worker("inspect", report, null));
        Assert.Equal(1, layout.WriteVersion);
        Assert.Equal(ReportDocument.Open(report).Layout.Revision, layout.Revision);
        var caption = Assert.Single(layout.Sections[2].Objects);
        Assert.Equal(("Caption", "Original", 120, 3100), (caption.Name, caption.Text, caption.Bounds.Left, caption.Bounds.Width));
        if (command == "inspect") return;

        const string updated = "Årsrapport Øst/Vest";
        var changes = new Host.TemplateChanges { Labels = { [caption.Id] = updated } };
        byte[] request = Host.EngineJson.Serialize(new Host.TemplateWrite { Revision = layout.Revision!, Changes = changes });
        byte[] saved = await Worker(command, report, request);
        Assert.Equal(updated, Assert.Single(ReportDocument.Open(saved).Layout.Sections[2].Objects).Text);
        var stale = await RunWorker(command, saved, request);
        Assert.Equal(1, stale.Exit);
        Assert.Empty(stale.Output);
        Assert.Contains("different report revision", stale.Error);
    }

    [Theory]
    [InlineData("new-subreport-clock")]
    [InlineData("save-clocks")]
    [InlineData("preview-clocks")]
    public async Task BothClockFramesPreserveTheOriginOfANewChild(string command)
    {
        byte[] previous = ReportDocument.CreateBlank();
        byte[] report = ReportDocument.Open(previous).InsertControl(new("", 0, "Subreport", "Child", new(0, 0, 3600, 600))
            { CreateSubreport = true, ReportName = "Child report" });
        var request = new Host.TemplateNewClockRequest { Scope = "/1", Created = false };
        var origin = Host.EngineJson.Deserialize<Host.TemplateNewClock>(
            await Worker("new-subreport-clock", report, Host.EngineJson.Serialize(request)));
        Assert.Equal(ReportDocument.Open(report).CaptureNewSubreportClock("/1", null),
            new NewSubreportClock(origin.Scope, origin.Design, origin.Day, origin.Seconds));
        if (command == "new-subreport-clock") return;

        origin.Day = 2_461_380;
        origin.Seconds = 11_918;
        byte[] saved = await Worker(command, report, previous, Host.EngineJson.Serialize(new[] { origin }));
        Assert.Equal(new NewSubreportClock("/1", origin.Design, origin.Day, origin.Seconds),
            ReportDocument.Open(saved).CaptureNewSubreportClock("/1", null));
    }

    [Theory]
    [InlineData("inspect-format")]
    [InlineData("check-object-format")]
    public async Task TheFormatSheetAcceptsAConditionalTooltip(string command)
    {
        byte[] report = Fixture("BasicSyntax.rpt");
        var field = ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName");
        var target = new Host.TemplateFormatTarget { Index = field.FormatIndex!.Value };
        var sheet = Host.EngineJson.Deserialize<Host.TemplatePropertySheet>(
            await Worker("inspect-format", report, Host.EngineJson.Serialize(target)));
        Assert.Contains(sheet.Properties, p => p.Key == "ToolTip" && p.Label.Length > 0);
        if (command == "inspect-format") return;

        var edit = new Host.TemplateObjectFormat
        {
            Target = target,
            Properties = [new() { Key = "ToolTip", Value = "Customer", Formula = "\"Customer \" & CurrentFieldValue", Syntax = "Crystal" }]
        };
        var result = await Worker(command, report, Host.EngineJson.Serialize(edit));
        Assert.Equal("Formula checked.", Host.EngineJson.Deserialize<string>(result));
    }

    // Edit Text Object reads the text, and its answer goes back as it came: a run and a field that are kept, and a new field.
    [Theory]
    [InlineData("inspect-text")]
    [InlineData("edit-v1")]
    public async Task EditTextObjectKeepsTheStoredRunsAndAddsAField(string command)
    {
        byte[] report = Fixture("MixedTextFields.rpt");
        var doc = ReportDocument.Open(report);
        var target = new Host.TemplateTextTarget { Index = TextContentTests.Named(doc, "SizeProbe").FormatIndex!.Value };
        var text = Host.EngineJson.Deserialize<Host.TemplateTextEditor>(await Worker("inspect-text", report, Host.EngineJson.Serialize(target)));
        var runs = Assert.Single(text.Paragraphs).Runs;
        Assert.Equal(TextContentTests.Inspect(doc, "SizeProbe").Paragraphs[0].Runs.Select(r => (r.Text, r.Field, r.Element)), runs.Select(r => (r.Text, r.Field, r.Element)));
        Assert.Contains(text.Fields, f => f is { Kind: "Special", Source: "Page Number" });
        if (command == "inspect-text") return;

        text.Paragraphs[0].Runs = [new() { Font = runs[0].Font, Color = "#000000", Field = "Page Number", FieldKind = "Special" }, .. runs,
            new() { Font = runs[1].Font, Color = runs[1].Color, Field = runs[1].Field, Element = runs[1].Element, Copy = true }];
        byte[] saved = await Worker(command, report, Host.EngineJson.Serialize(new Host.TemplateWrite
        {
            Revision = doc.Layout.Revision!,
            SetTextContent = new() { Index = target.Index, Paragraphs = text.Paragraphs }
        }));
        Assert.Equal(["Page Number", .. runs.Select(r => r.Field), runs[1].Field],
            TextContentTests.Inspect(ReportDocument.Open(saved), "SizeProbe").Paragraphs[0].Runs.Select(r => r.Field));
    }

    // The Chart tool places a bar chart; the Chart Expert then sets its type and second value.
    // The file reopens with both, as the other editor reads it.
    [Fact]
    public async Task AChartPlacedAndEditedWithVisualStudiosRequestsReopensWithItsTypeAndFields()
    {
        var doc = ChartAuthoringTests.Sales();
        byte[] report = doc.SaveDesign(new());
        int header = ChartAuthoringTests.Section(doc, "Report header");
        byte[] placed = await Worker("edit-v1", report, Host.EngineJson.Serialize(new Host.TemplateWrite
        {
            Revision = doc.Layout.Revision!,
            Insert = new() { Section = header, Kind = "Chart", Name = "Chart1", Bounds = new() { Left = 0, Top = 0, Width = 5760, Height = 2880 } }
        }));
        var layout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Worker("inspect", placed, null));
        var chart = Assert.Single(layout.Sections[header].Objects, o => o.Kind == "Chart");
        Assert.True(chart.HasChartExpert);
        var target = new Host.TemplateFormatTarget { Index = chart.FormatIndex!.Value, ChartExpert = true };
        var sheet = Host.EngineJson.Deserialize<Host.TemplatePropertySheet>(
            await Worker("inspect-format", placed, Host.EngineJson.Serialize(target))).Properties.ToDictionary(p => p.Key);
        Assert.Equal(("Bar", "choice"), (sheet["ChartType"].Value, sheet["ChartType"].Input));
        Assert.Equal(("Sales.Quarter", "Data"), (sheet["ChartCategory"].Value, sheet["ChartCategory"].Tab));
        Assert.Equal("Sales.Actual", sheet["ChartValue1"].Value);

        byte[] edited = await Worker("edit-v1", placed, Host.EngineJson.Serialize(new Host.TemplateWrite
        {
            Revision = layout.Revision!,
            SetObjectFormat = new()
            {
                Target = target,
                Properties = [new() { Key = "ChartType", Value = "Doughnut" }, new() { Key = "ChartValue2", Value = "Sales.Planned" }]
            }
        }));
        var stored = ReportDocument.Open(edited).Layout.Sections[header].Objects.Single(o => o.Kind == "Chart").Chart!;
        Assert.Equal(("Doughnut", 4, 40), (stored.Type!.Name, stored.StyleCode, stored.Subtype));
        Assert.Equal(["Sales.Actual", "Sales.Planned"], stored.Data!.Values.Select(v => v.Field.Name));
        Assert.Equal(["Sales.Quarter"], stored.Data.Categories.Select(c => c.Name));
    }

    [Theory]
    [InlineData("check-suppress")]
    [InlineData("check-format")]
    public async Task FormulaChecksPreserveTheTargetAndExpression(string command)
    {
        bool suppress = command == "check-suppress";
        byte[] report = Fixture(suppress ? "ProductCatalog.rpt" : "ConditionalFormatDialects.rpt");
        string id = suppress ? ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects)
            .Single(o => o.Name == "Text9").Id : ":385#FontColor";
        string formula = suppress ? "{product.is_hazardous} = \"1\"" : "if {@IsUnderperformer} then crBlue else RGB(0, 128, 0)";
        var request = new Host.SuppressCheckRequest { Id = id, Formula = formula };
        Assert.Equal(formula, Host.EngineJson.Deserialize<string>(await Worker(command, report, Host.EngineJson.Serialize(request))));
    }

    [Theory]
    [InlineData("check-script")]
    public async Task TheScriptRequestKeepsExplicitFalseAndAnAbsentOrdinal(string command)
    {
        var script = new Host.TemplateScript { Name = "RegionName", Text = "\"Øst/Vest\"", ResultType = "String", DefaultValuesForNulls = false };
        byte[] request = Host.EngineJson.Serialize(script);
        var change = (await Framed([], request)).Request().Read<ScriptChange>();
        Assert.Null(change.Ordinal);
        Assert.False(change.DefaultValuesForNulls);
        Assert.Equal(script.Text, change.Text);
        Assert.Equal("Formula checked.", Host.EngineJson.Deserialize<string>(await Worker(command, Fixture("BasicSyntax.rpt"), request)));
    }

    [Theory]
    [InlineData("preview-grid")]
    [InlineData("preview-row")]
    public async Task PreviewRepliesKeepTheirNestedRowsAndValues(string command)
    {
        if (command == "preview-grid")
        {
            byte[] report = Fixture("InvoiceAging.rpt");
            var grid = ReportDocument.Open(report).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
            const string data = """{"reportDate":"2026-03-01","rows":[{"due_date":"2026-03-17","name":"East","amount_gross":15,"invoice_id":1}]}""";
            var request = new Host.PreviewRequest { Id = grid.Id, Data = data, Measure = 0 };
            var result = Host.EngineJson.Deserialize<Host.PreviewTable>(await Worker(command, report, Host.EngineJson.Serialize(request)));
            Assert.Contains("East", result.Headers);
            Assert.Equal("15.00", result.Rows[^1][^1]);
            return;
        }

        byte[] template = Fixture("BasicSyntax.rpt");
        var row = new Host.PreviewRequest { Data = """{"customer.tier":"Strategic","customer.credit_limit":90000}""" };
        var preview = Host.EngineJson.Deserialize<Host.TemplateRow>(await Worker(command, template, Host.EngineJson.Serialize(row)));
        Assert.Contains(preview.Sections.SelectMany(s => s.Objects), o => o.Text == "Top tier");
    }

    [Fact]
    public async Task GridPreviewFollowsTheSelectedPlacementAcrossPendingParagraphEdits()
    {
        var original = ReportDocument.Open(Fixture("ComponentGallery.rpt"));
        var items = original.Layout.Sections.SelectMany(s => s.Objects).ToList();
        var grid = items.Single(o => o.Name == "Pivot");
        var caption = items.Single(o => o.Name == "Text1");
        byte[] edited = original.SaveDesign(new DesignChanges { Labels = { [caption.Id] = "One\nTwo\nThree" } });
        var after = ReportDocument.Open(edited).Layout.Sections.SelectMany(s => s.Objects).ToList();
        Assert.NotNull(grid.FormatIndex);
        Assert.NotEqual(grid.Id, after.Single(o => o.Name == grid.Name).Id);
        Assert.Null(after.Single(o => o.Id == grid.Id).CrossTab);
        const string data = """[{"Work.Team":"Red","Work.Date":"2026-09-01","Work.Hours":3},{"Work.Team":"Red","Work.Date":"2026-09-02","Work.Hours":9}]""";
        var request = new Host.PreviewRequest { Id = grid.Id, FormatIndex = grid.FormatIndex, Data = data, Measure = null };
        var result = Host.EngineJson.Deserialize<Host.PreviewTable>(await Worker("preview-grid", edited, Host.EngineJson.Serialize(request)));
        Assert.Equal(new[] { "Total", "12", "12" }, result.Rows[^1]);
    }

    [Fact]
    public async Task GridPreviewUsesTheChildPlacementEvenWhenTheParentHasTheSameGridIndex()
    {
        byte[] template = Fixture("InvoiceAging.rpt");
        var report = ReportDocument.Open(ReportDocument.Open(template).InsertControl(
            new("", 0, "Subreport", "Embedded", new(0, 0, 3000, 720)) { ReportName = "Child", Report = template }));
        var child = Assert.Single(report.Layout.Subreports);
        var objects = child.Layout.Sections.SelectMany(s => s.Objects).ToList();
        var caption = objects.Single(o => o.Name == "Text1");
        var grid = objects.Single(o => o.Name == "CrossTab1");
        Assert.Equal(report.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == grid.Name).FormatIndex, grid.FormatIndex);
        var changes = new DesignChanges
        {
            Labels = { [caption.Id] = "One\nTwo" },
            Grids = { [grid.Id] = grid.CrossTab!.Options with { RowGrandTotals = false } }
        };
        byte[] edited = report.SaveDesign(changes);
        const string data = """[{"@AgingBucket":"Current","name":"East","invoice_id":1,"amount_gross":15}]""";
        var request = new Host.PreviewRequest { Id = grid.Id, FormatIndex = grid.FormatIndex, Data = data, Measure = 0 };
        var result = Host.EngineJson.Deserialize<Host.PreviewTable>(await Worker("preview-grid", edited, Host.EngineJson.Serialize(request)));
        Assert.Equal(new[] { "Total", "15.00" }, result.Rows[^1]);

        // An invalid placement must never fall back to the parent's ID or the old record.
        request.FormatIndex = -1;
        var malformed = await RunWorker("preview-grid", report.SaveDesign(new DesignChanges()), Host.EngineJson.Serialize(request));
        Assert.NotEqual(0, malformed.Exit);
        Assert.Contains("cross-tab", malformed.Error);
        request.FormatIndex = grid.FormatIndex;
        var missing = await RunWorker("preview-grid", template, Host.EngineJson.Serialize(request));
        Assert.NotEqual(0, missing.Exit);
        Assert.Contains("cross-tab", missing.Error);
    }

    [Theory]
    [InlineData("review-upgrade")]
    [InlineData("upgrade-copy")]
    public async Task LegacyConversionUsesTheReviewedRevisionAndTheSelectedDestination(string command)
    {
        string original = Path.Combine(folder, "Ordre Å.rpt");
        string target = Path.Combine(folder, "Ny ordre.rpt");
        byte[] bytes = new Legacy85.LegacyArchiveWriter(recordSearch: "True").Report();
        File.WriteAllBytes(original, bytes);
        var review = Host.EngineJson.Deserialize<Host.UpgradeReview>(
            await Worker("review-upgrade", [], Host.EngineJson.Serialize(original)));
        Assert.True(review.HasLosses);
        Assert.Contains("search formula", review.Detail);
        Assert.Equal(ReportDocument.Open(bytes).Layout.Revision, review.Revision);
        Assert.False(File.Exists(target));
        if (command == "review-upgrade") return;
        var request = new Host.UpgradeRequest
        {
            Source = original, Target = target, Revision = review.Revision, AcceptLosses = true
        };
        var output = await Worker(command, [], Host.EngineJson.Serialize(request));
        Assert.True(Host.EngineJson.Deserialize<bool>(output));
        Assert.Null(ReportDocument.Open(File.ReadAllBytes(target)).Layout.LegacyArchive);
        Assert.Equal(bytes, File.ReadAllBytes(original));
    }

    [Theory]
    [InlineData("new-report")]
    public async Task ANewReportIsCreatedAtThePathVisualStudioSends(string command)
    {
        string target = Path.Combine(folder, "Månedsrapport & salg.rpt");
        var output = await Worker(command, [], Host.EngineJson.Serialize(target));
        Assert.True(Host.EngineJson.Deserialize<bool>(output));
        Assert.True(File.Exists(target));
        Assert.NotEmpty(ReportDocument.Open(File.ReadAllBytes(target)).Layout.Revision ?? "");
    }

    [Theory]
    [InlineData("print-job")]
    public async Task APrintJobCarriesTheDialogsChoicesAndStopsWhenItsInputCloses(string command)
    {
        Assert.Equal(Host.EngineTransport.PrintJob, command);
        byte[] settings = [0, 255, 62, 63, 1], pdf = [.. "%PDF-1.4"u8, 0, 255];
        var protocol = await Framed(pdf, Host.EngineJson.Serialize(new Host.PrintJobRequest
        {
            Printer = @"\\server\Øst/Vest", Title = "Kunder på A4", Pages = "2-3", Copies = 2, Collate = true, FitToPage = true,
            Settings = Convert.ToBase64String(settings)
        }), frameFile: true);
        var job = protocol.Request().Change<PrintJob>();
        Assert.Equal((@"\\server\Øst/Vest", "Kunder på A4", "2-3", 2, true, true),
            (job.Printer, job.Title, job.Pages, job.Copies, job.Collate, job.FitToPage));
        Assert.Equal(settings, job.Settings);
        Assert.Equal(pdf, protocol.PdfFrame());
        using var stop = protocol.StopWhenInputCloses();
        Assert.True(stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)));

        var plain = (await Framed(pdf, Host.EngineJson.Serialize(new Host.PrintJobRequest { Printer = "Office", Title = "", Copies = 1 }), true))
            .Request().Change<PrintJob>();
        Assert.Equal((null, null, false, false), (plain.Pages, plain.Settings, plain.Collate, plain.FitToPage));
        var outcome = Host.EngineJson.Deserialize<Host.PrintJobOutcome>(JsonSerializer.SerializeToUtf8Bytes(new PrintOutcome("problem", "Øverste skuff er tom.")));
        Assert.Equal(("problem", "Øverste skuff er tom."), (outcome.State, outcome.Message));
    }

    [Theory]
    [InlineData("sqlite-schema")]
    [InlineData("new-sqlite-report")]
    [InlineData("print-sqlite")]
    [InlineData("print-page")]
    public async Task ASqliteReportTravelsFromSchemaToPreviewPage(string last)
    {
        // ReportPackage reads the schema of the chosen file.
        var schema = Host.EngineJson.Deserialize<Host.SqliteSchema>(
            await Worker("sqlite-schema", [], Host.EngineJson.Serialize(Database)));
        var expected = SqliteReportSource.Inspect(Database);
        Assert.Equal(expected.Skipped, schema.Skipped);
        Assert.Equal(expected.Tables.Select(t => (t.Name, t.Skipped)), schema.Tables.Select(t => (t.Name, t.Skipped)));
        Assert.Equal(expected.Tables.SelectMany(t => t.Columns).Select(c => (c.Name, c.Type)),
            schema.Tables.SelectMany(t => t.Columns).Select(c => (c.Name, c.Type)));
        // SQLite has no server fields. They stay unset, so the creation request below does not send them back.
        Assert.All(schema.Tables, t => Assert.Equal((0, (string?)null, false), (t.Id, t.Schema, t.IsView)));
        Assert.All(schema.Tables.SelectMany(t => t.Columns), c => Assert.Null(c.SqlType));
        if (last == "sqlite-schema") return;

        // TemplateView.ChooseSqliteFields copies the chosen host columns. ReportPackage then sets the target.
        var table = Assert.Single(schema.Tables);
        Assert.Equal("customer", table.Name);
        var creation = new Host.SqliteCreation
        {
            Database = Database, Table = table.Name,
            Columns = table.Columns.Where(c => c.Name is "name" or "credit_limit" or "tier").ToArray()
        };
        Assert.Equal(3, creation.Columns.Length);
        creation.Target = Path.Combine(folder, "Kunder Øst & Vest.rpt");
        var created = await Worker("new-sqlite-report", [], Host.EngineJson.Serialize(creation));
        Assert.True(Host.EngineJson.Deserialize<bool>(created));
        byte[] report = File.ReadAllBytes(creation.Target);
        Assert.Equal(new[] { "customer.credit_limit", "customer.name", "customer.tier" },
            ReportDocument.Open(report).Layout.DatabaseFields.Order(StringComparer.Ordinal));
        if (last == "new-sqlite-report") return;

        report = await InsertField(report, "Customer", "customer.name", 0, 3200);
        report = await InsertField(report, "Credit", "customer.credit_limit", 3600, 2100);
        var print = Host.PrintRequest.ForReport("{}", new(), Database, false, null);
        Assert.Equal("print-sqlite", print.Command);
        var printed = await Worker(print.Command, report, print.Payload);
        var snapshot = Host.EngineJson.Deserialize<Host.PrintSnapshot>(printed);
        using (var sent = JsonDocument.Parse(printed))
        {
            var root = sent.RootElement;
            Assert.Equal(root.GetProperty("Pdf").GetBytesFromBase64(), Convert.FromBase64String(snapshot.Pdf));
            Assert.Equal(root.GetProperty("Warnings").EnumerateArray().Select(w => w.GetString() ?? ""), snapshot.Warnings);
            Assert.Equal(root.GetProperty("TableGuide").GetString(), snapshot.TableGuide);
            Assert.Equal(Optional(root, "RefreshedData"), snapshot.RefreshedData);
            Assert.Equal(Optional(root, "RefreshMessage"), snapshot.RefreshMessage);
            Assert.Null(Optional(root, "SavedRowsMessage"));
            Assert.Null(snapshot.SavedRowsMessage);
            Assert.Equal(root.GetProperty("Links").GetArrayLength(), snapshot.Links.Length);
            Assert.Equal(root.GetProperty("Ranges").GetArrayLength(), snapshot.Ranges.Length);
        }
        byte[] pdf = Convert.FromBase64String(snapshot.Pdf);
        Assert.Equal("%PDF-"u8.ToArray(), pdf[..5]);
        var local = PrintedReport.ReadPage(pdf, 1);
        Assert.Contains("Alpha", local.Text);
        Assert.Contains("50.00", local.Text);
        if (last == "print-sqlite") return;

        // PrintPreviewView sends the page number as the request and the PDF as the file.
        var shown = await Worker("print-page", pdf, Host.EngineJson.Serialize(1));
        var page = Host.EngineJson.Deserialize<Host.PrintPage>(shown);
        Assert.Equal((1, local.Count, local.Text), (page.Number, page.Count, page.Text));
        byte[] image = Convert.FromBase64String(page.Image);
        using var reply = JsonDocument.Parse(shown);
        Assert.Equal(reply.RootElement.GetProperty("Image").GetBytesFromBase64(), image);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, image[..4]);
    }

    // Negative control for the payload checks: a member the worker contract lacks is rejected
    // through the same path, and the report is not created.
    [Fact]
    public async Task AFieldTheWorkerDoesNotKnowIsRejectedBeforeAnyFileIsWritten()
    {
        var creation = new Host.SqliteCreation
        {
            Database = Database, Table = "customer", Target = Path.Combine(folder, "Avvist.rpt"),
            Columns = [new() { Name = "name", Type = "Text", SqlType = "TEXT" }]
        };
        byte[] request = Host.EngineJson.Serialize(creation);
        Assert.Contains("\"SqlType\":\"TEXT\"", Encoding.UTF8.GetString(request));
        var result = await RunWorker("new-sqlite-report", [], request);
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains("SqlType", result.Error);
        Assert.Contains("SqliteReportColumn", result.Error);
        Assert.False(File.Exists(creation.Target));
    }

    private static Host.SqlServerSelection Selection(string? orderBy) => new()
    {
        Connection = new() { Server = @"tcp:fictional-sql01\LEDGER,1433", Database = "Regnskap/Øst" },
        Table = new()
        {
            Id = 31, Schema = "billing", Name = "Open orders", IsView = true, Skipped = 2,
            Columns = [new() { Name = "Amount due", Type = "Currency", SqlType = "money" }, new() { Name = "Kunde", Type = "Text", SqlType = "nvarchar" }]
        },
        OrderBy = orderBy
    };

    private static void AssertSelection(SqlServerSelection actual, string? orderBy)
    {
        Assert.Equal(new SqlServerDatabase(@"tcp:fictional-sql01\LEDGER,1433", "Regnskap/Øst"), actual.Connection);
        var table = actual.Table;
        Assert.Equal((31, "billing", "Open orders", true, 2), (table.Id, table.Schema, table.Name, table.IsView, table.Skipped));
        Assert.Equal([new SqlServerColumn("Amount due", "Currency", "money"), new("Kunde", "Text", "nvarchar")], table.Columns);
        Assert.Equal(orderBy, actual.OrderBy);
    }

    [Theory]
    [InlineData("sqlserver-schema")]
    public async Task TheSqlServerCatalogRequestAndReplyKeepEveryField(string command)
    {
        var connection = new Host.SqlServerDatabase { Server = @"tcp:fictional-sql01\LEDGER,1433", Database = "Regnskap/Øst" };
        var protocol = await Framed([], Host.EngineJson.Serialize(connection));
        // Reject an unexpected member in the real handler before the catalog can be queried.
        var invalid = await RunWorker(command, [], """{"Unexpected":true}"""u8.ToArray());
        Assert.Equal(1, invalid.Exit);
        Assert.Contains("Unexpected", invalid.Error);
        // FileCommands.SqlServerSchema reads the request this way, then connects.
        Assert.Equal(new SqlServerDatabase(@"tcp:fictional-sql01\LEDGER,1433", "Regnskap/Øst"), protocol.Request().Change<SqlServerDatabase>());

        SqlServerObject[] catalog =
        [
            new(31, "billing", "Open orders", true, [new("Amount due", "Currency", "money"), new("Kunde", "Text", "nvarchar")], 2),
            new(1205, "dbo", "Kunder/Øst", false, [new("Kundenr", "Integer", "int")], 0)
        ];
        using var reply = new MemoryStream();
        new EditorProtocol(Stream.Null, reply, JsonSerializerOptions.Default).Json(catalog);
        var tables = Host.EngineJson.Deserialize<Host.DatabaseTable[]>(reply.ToArray());
        Assert.Equal(catalog.Length, tables.Length);
        for (int i = 0; i < catalog.Length; i++)
        {
            Assert.Equal((catalog[i].Id, catalog[i].Schema, catalog[i].Name, catalog[i].IsView, catalog[i].Skipped),
                (tables[i].Id, tables[i].Schema, tables[i].Name, tables[i].IsView, tables[i].Skipped));
            Assert.Equal(catalog[i].Columns.Select(c => (c.Name, c.Type, c.SqlType)), tables[i].Columns.Select(c => (c.Name, c.Type, c.SqlType ?? "")));
        }
        Assert.Equal("billing.Open orders  ·  View", tables[0].Label);
        Assert.Equal("dbo.Kunder/Øst  ·  Table", tables[1].Label);
    }

    // TemplateView.ParameterLists sends the dialog's rows and one source. The reply replaces the rows.
    [Theory]
    [InlineData("parameter-list")]
    public async Task TheParameterListRequestKeepsTheRowsAndTheSource(string command)
    {
        var request = new Host.TemplateParameterListRequest
        {
            Type = "String", Current = [new() { Value = "A01", Description = "Strategic" }, new() { Value = "Z99" }],
            Source = new() { Sqlite = Database, Table = "customer", ValueColumn = "account_code", LabelColumn = "tier" }
        };
        var result = Host.EngineJson.Deserialize<Host.TemplateParameterListResult>(await Worker(command, [], Host.EngineJson.Serialize(request)));
        Assert.Equal([("A01", "Strategic"), ("Z99", null), ("B02", "Key"), ("C03", "Strategic")], result.Values.Select(v => (v.Value, v.Description)));
        Assert.Equal("Added 2 values from customer.account_code. 1 value was in the list already.", result.Message);

        // The SQL Server source carries the chosen object as the catalog sent it. FileCommands.ParameterList reads it this way, then connects.
        request.Replace = true;
        request.DefaultValue = "B02";
        request.MinLength = 2;
        request.MaxLength = 8;
        request.Source = new()
        {
            SqlServer = new() { Server = @"tcp:fictional-sql01\LEDGER,1433", Database = "Regnskap/Øst" }, ValueColumn = "Kundenr", LabelColumn = "Navn",
            Object = new() { Id = 1205, Schema = "dbo", Name = "Kunder/Øst", Columns = [new() { Name = "Kundenr", Type = "Text", SqlType = "nvarchar" }, new() { Name = "Navn", Type = "Text", SqlType = "nvarchar" }] }
        };
        var sent = (await Framed([], Host.EngineJson.Serialize(request))).Request().Change<ParameterListRequest>();
        Assert.Equal(("String", true, "B02"), (sent.Type, sent.Replace, sent.DefaultValue));
        Assert.Equal((2, 8, null, null), (sent.MinLength, sent.MaxLength, sent.MinValue, sent.MaxValue));
        Assert.Equal([new("A01", "Strategic"), new ParameterListValue("Z99", null)], sent.Current!);
        Assert.Equal(new SqlServerDatabase(@"tcp:fictional-sql01\LEDGER,1433", "Regnskap/Øst"), sent.Source.SqlServer);
        Assert.Equal((1205, "dbo", "Kunder/Øst", false, 0), (sent.Source.Object!.Id, sent.Source.Object.Schema, sent.Source.Object.Name, sent.Source.Object.IsView, sent.Source.Object.Skipped));
        Assert.Equal([new SqlServerColumn("Kundenr", "Text", "nvarchar"), new("Navn", "Text", "nvarchar")], sent.Source.Object.Columns);
        Assert.Equal(("Kundenr", "Navn"), (sent.Source.ValueColumn, sent.Source.LabelColumn));
        Assert.Null(sent.Source.Sqlite ?? sent.Source.Csv ?? sent.Source.Table);

        // A member the contract lacks is refused before any source is read.
        var invalid = await RunWorker(command, [], """{"Type":"String","Source":{"Sqlite":"x.sqlite","Password":"x"}}"""u8.ToArray());
        Assert.Equal(1, invalid.Exit);
        Assert.Contains("Password", invalid.Error);
    }

    [Theory]
    [InlineData("new-sqlserver-report", null)]
    [InlineData("new-sqlserver-report", "Amount due")]
    public async Task TheSqlServerCreationKeepsTheSelectionAndTarget(string command, string? orderBy)
    {
        string target = Path.Combine(folder, "Åpne ordre.rpt");
        // EngineClient.CreateSqlServerReportAsync wraps the selection like this.
        var request = Host.EngineJson.Serialize(new Host.SqlServerCreation { Selection = Selection(orderBy), Target = target });
        var creation = (await Framed([], request)).Request().Change<SqlServerCreation>();
        Assert.Equal(target, creation.Target);
        AssertSelection(creation.Selection, orderBy);

        // The real handler accepts the same shape and stops at the target check, before it opens a connection.
        var relative = Host.EngineJson.Serialize(new Host.SqlServerCreation { Selection = Selection(orderBy), Target = "Åpne ordre.rpt" });
        var refused = await RunWorker(command, [], relative);
        Assert.Equal((1, "Choose a full path ending in .rpt for the new report."), (refused.Exit, refused.Error));
        Assert.False(File.Exists(target));
    }

    // PrintParameters reads each range with ParameterInterval.FromJson: four names in any case, null for an open end.
    private static void AssertRanges(JsonElement ranges)
    {
        var entry = Assert.Single(ranges.EnumerateObject());
        Assert.Equal("Amount/Due", entry.Name);
        var values = entry.Value.EnumerateArray()
            .Select(v => v.EnumerateObject().ToDictionary(p => p.Name.ToLowerInvariant(), p => p.Value)).ToArray();
        Assert.Equal(2, values.Length);
        var names = new HashSet<string> { "lower", "upper", "includelower", "includeupper" };
        Assert.All(values, v => Assert.Subset(names, v.Keys.ToHashSet()));
        Assert.Equal(("3.50", JsonValueKind.Null, true, false),
            (values[0]["lower"].GetString(), values[0]["upper"].ValueKind, values[0]["includelower"].GetBoolean(), values[0]["includeupper"].GetBoolean()));
        Assert.Equal((JsonValueKind.Null, "7", false, true),
            (values[1]["lower"].ValueKind, values[1]["upper"].GetString(), values[1]["includelower"].GetBoolean(), values[1]["includeupper"].GetBoolean()));
    }

    [Theory]
    [InlineData("print-report")]
    [InlineData("print-with-ranges")]
    [InlineData("print-saved")]
    [InlineData("print-sqlite")]
    [InlineData("print-sqlserver")]
    public async Task PrintOptionsDecodeAsThePrintCommandsReadThem(string command)
    {
        var ranges = new Dictionary<string, Host.PrintInterval[]>();
        if (command != "print-report")
            ranges["Amount/Due"] = [new() { Lower = "3.50", IncludeLower = true }, new() { Upper = "7", IncludeUpper = true }];
        string? sqlite = command == "print-sqlite" ? Path.Combine(folder, "Kunder Øst.sqlite") : null;
        var server = command == "print-sqlserver" ? Selection("Amount due") : null;
        var request = Host.PrintRequest.ForReport(Data, ranges, sqlite, command == "print-saved", server);
        Assert.Equal(command, request.Command);
        var protocol = await Framed(Template, request.Payload);

        if (command == "print-sqlserver")
        {
            // PrintCommands.SqlServer
            var reader = protocol.Request(EditorProtocol.ServerLimit);
            Assert.Equal(Template, protocol.Template());
            var sql = reader.Change<SqlServerPrint>();
            AssertSelection(sql.Selection, "Amount due");
            Assert.Equal(Data, sql.Data.GetRawText());
            AssertRanges(sql.Ranges);
            return;
        }

        // PrintCommands.Print
        var payload = protocol.Request(command == "print-report" ? EditorProtocol.EditLimit : EditorProtocol.PreviewLimit);
        Assert.Equal(Template, protocol.Template());
        var root = payload.Read<JsonElement>();
        if (command == "print-report")
        {
            Assert.Equal(Data, root.GetRawText());
            return;
        }
        Assert.Equal(sqlite == null ? 2 : 3, root.EnumerateObject().Count());
        Assert.Equal(Data, root.GetProperty("data").GetRawText());
        if (sqlite != null) Assert.Equal(sqlite, root.GetProperty("path").GetString());
        AssertRanges(root.GetProperty("ranges"));
    }

    [Theory]
    [InlineData("print-subreport", true)]
    [InlineData("print-subreport", false)]
    public async Task TheDrilldownPathDecodesAsTheSubreportPreviewReadsIt(string command, bool saved)
    {
        Host.PrintSubreportTarget[] path =
        [
            new() { Section = 7, Placement = 1, Parameters = new() { ["Region"] = "Øst/Vest", ["Amount"] = null } },
            new() { Section = 11, Placement = 4, StartedAtUnixSeconds = 1774951200, Parameters = new() { ["Invoice"] = "F-2026-0042" } }
        ];
        var request = Host.PrintRequest.ForSubreport(Data, path, saved);
        Assert.Equal(command, request.Command);
        var protocol = await Framed(Template, request.Payload);

        // PrintCommands.Subreport
        var reader = protocol.Request(EditorProtocol.PreviewLimit);
        Assert.Equal(Template, protocol.Template());
        var drill = reader.Read<SubreportPreviewRequest>();
        Assert.Equal(saved, drill.SavedSelection);
        Assert.Equal(Data, drill.Data.GetRawText());
        Assert.Equal(2, drill.Path.Length);
        Assert.Equal((7, 1, (long?)null), (drill.Path[0].Section, drill.Path[0].Placement, drill.Path[0].StartedAtUnixSeconds));
        Assert.Equal(new Dictionary<string, string?> { ["Region"] = "Øst/Vest", ["Amount"] = null }, drill.Path[0].Parameters);
        Assert.Equal((11, 4, (long?)1774951200), (drill.Path[1].Section, drill.Path[1].Placement, drill.Path[1].StartedAtUnixSeconds));
        Assert.Equal(new Dictionary<string, string?> { ["Invoice"] = "F-2026-0042" }, drill.Path[1].Parameters);
    }

    [Fact]
    public async Task InspectCarriesHistoricalHorizontalEndsAtTopToVisualStudio()
    {
        var layout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Worker("inspect", Fixture("SpanningLines.rpt"), null));
        var hSpan = layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "HSpan");
        Assert.Equal((2, true, false), (hSpan.Stroke!.EndSection, hSpan.Stroke.EndsAtTop, hSpan.Stroke.Rising));

        var groupLayout = Host.EngineJson.Deserialize<Host.TemplateLayout>(await Worker("inspect", Fixture("GroupDrawings.rpt"), null));
        var guide = groupLayout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupGuide");
        var frame = groupLayout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "GroupFrame");
        Assert.True(guide.Stroke!.EndsAtTop);
        Assert.False(frame.Stroke!.EndsAtTop);
    }
}
