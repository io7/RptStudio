using System.Buffers.Binary;
using System.Text.Json;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class SavedDrillSelectionTests
{
    private static byte[] Customers => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReportCustomer.rpt"));

    private static byte[] ByCity()
    {
        var file = ReportDocument.Open(Customers).SetParameter(new("", "Create", Definition: new() { Name = "City", Type = "String" }));
        int id = ReportDocument.Open(file).Layout.Inputs!.Prompts["City"].Id;
        return SelectRows(SubreportImportTests.WithSavedCity(file, id), "{CReport_Models_Customer.CustomerCity} = {?City}");
    }

    private static byte[] SelectRows(byte[] file, string rule)
    {
        var child = ReportDocument.Open(file);
        var slot = child.Layout.Scripts.Single(s => s.Kind == "Record selection");
        return child.SetScript(new("", slot.Name, "Crystal", "Boolean", rule) { Kind = slot.Kind, Ordinal = slot.Ordinal });
    }

    private static async Task<string[]> Drill(byte[] child, bool linked = false, string? city = null)
    {
        var parent = ReportDocument.Open(Customers);
        if (!linked)
        {
            // Imported prompts can share a numeric ID with an unrelated parent prompt.
            parent = ReportDocument.Open(parent.SetParameter(new("", "Create",
                Definition: new() { Name = "Parent", Type = "String", DefaultValue = "NORTH" })));
        }
        int details = parent.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var report = ReportDocument.Open(parent.InsertControl(new("", details, "Subreport", "Child", new(0, 600, 9000, 600))
            { Report = child, ReportName = "Customers.rpt" }));
        LayoutObject Placement() => report.Layout.Sections[details].Objects.Single(o => o.Name == "Child");
        if (linked)
            report = ReportDocument.Open(report.SetSubreportLink(new(Placement().Id, "City", "CReport_Models_Customer.CustomerCity", "Add")));
        var template = report.SetObjectFormat(new(new("", Placement().FormatIndex!.Value), [new("OnDemand", "true")]));
        var rows = new[] {
            new { CustomerID = 9, CustomerName = "Before", CustomerCity = "NORTH" },
            new { CustomerID = 10, CustomerName = "AtLower", CustomerCity = "LIMA" },
            new { CustomerID = 18, CustomerName = "InRange", CustomerCity = "LIMA" },
            new { CustomerID = 20, CustomerName = "AtUpper", CustomerCity = "SOUTH" }
        };
        var answers = new Dictionary<string, object>();
        if (!linked && city != null) answers.Add("Child", new { City = city });
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new { CustomerID = 1, CustomerName = "Parent", CustomerCity = linked ? city : "NORTH" } },
            subreports = new { Child = rows },
            subreportParameters = answers
        });
        var main = await PrintedReport.RenderAsync(template, input);
        var target = Assert.Single(main.Links).Target;
        if (linked) Assert.Equal(city, target.Parameters["City"]);
        var output = await SubreportPreview.RenderAsync(template, input, [target]);
        if (linked && city == null)
        {
            Assert.Contains(output.Warnings, warning => warning.Contains("City", StringComparison.Ordinal));
            var omitted = await SubreportPreview.RenderAsync(template, input, [target with { Parameters = new() }]);
            Assert.Empty(Names(omitted));
        }
        else Assert.Empty(output.Warnings);
        return Names(output);

        string[] Names(PrintedReport printed)
        {
            string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
            return rows.Select(row => row.CustomerName).Where(text.Contains).ToArray();
        }
    }

    [Fact]
    public async Task ImportedChildKeepsTheSavedRangeAndItsExclusiveEndpoint() =>
        Assert.Equal(["AtLower", "InRange"], await Drill(ControlTests.CreateRangeSample()));

    [Fact]
    public async Task ImportedChildUsesItsSavedCityUnlessOverridden()
    {
        byte[] child = ByCity();
        Assert.Equal(["AtLower", "InRange"], await Drill(child));
        Assert.Equal(["AtUpper"], await Drill(child, city: "SOUTH"));
    }

    [Fact]
    public async Task SavedCityCannotReplaceAMissingParentLink()
    {
        byte[] child = ByCity();
        Assert.Empty(await Drill(child, linked: true));
        Assert.Equal(["Before"], await Drill(child, linked: true, city: "NORTH"));
    }

    [Theory]
    [InlineData("Boolean", 2, "False")]
    [InlineData("Number", 8, "0")]
    public async Task ZeroAndFalseAreSavedAnswers(string type, int width, string expected)
    {
        var file = ReportDocument.Open(Customers).SetParameter(new("", "Create", Definition: new() { Name = "Choice", Type = type }));
        var prompt = ReportDocument.Open(file).Layout.Inputs!.Prompts["Choice"];
        // One discrete current value. Zero and false are both all-zero payloads.
        byte[] value = new byte[13 + width + 8];
        BinaryPrimitives.WriteInt32BigEndian(value, prompt.Id);
        value[4] = prompt.NativeType;
        value[8] = 1;
        BinaryPrimitives.WriteInt32BigEndian(value.AsSpan(9), width);
        using var copy = new MemoryStream();
        copy.Write(file);
        copy.Position = 0;
        using (var root = RootStorage.Open(copy, StorageModeFlags.LeaveOpen))
        using (var stream = root.CreateStream("ReportParametersStream 0l"))
            stream.Write(ContentsCodec.Encode(NativeFieldPool.Frame(49, 0x702, value), NativeReportFixture.StreamBytes(file)));
        var child = SelectRows(copy.ToArray(), "{?Choice} = " + expected + " And {CReport_Models_Customer.CustomerID} = 10");
        Assert.Equal(["AtLower"], await Drill(child));
    }
}
