using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

// Links that create a Boolean, Date or DateTime parameter.
public sealed partial class ControlTests
{
    private const string SinceSource = "customer.since_date";

    // A report whose lines print "Row<number>" with the given prefix, and a Boolean formula to link by.
    private static ReportDocument StampReport(string fixture, string prefix)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, fixture + ".rpt")));
        int details = Enumerable.Range(0, doc.Layout.Sections.Count).First(i => doc.Layout.Sections[i].Name.StartsWith("Details", StringComparison.Ordinal));
        foreach (var old in doc.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToArray())
            doc = ReportDocument.Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id));
        doc = ReportDocument.Open(doc.SetScript(new("", "Marker", "Crystal", "String", $"\"{prefix}\" & ToText({{customer.customer_id}}, 0, \"\")")));
        doc = ReportDocument.Open(doc.SetScript(new("", "Late", "Crystal", "Boolean",
            "If IsNull({customer.since_date}) Then False Else Year({customer.since_date}) >= 2020")));
        return ReportDocument.Open(doc.InsertControl(new("", details, "Field", "Marker", new(0, 0, 2400, 265)) { BindingKind = "Formula", Binding = "@Marker" }));
    }

    private static ReportDocument StampParent(string fixture)
    {
        byte[] child = StampReport(fixture, "Line").SaveDesign(new());
        var doc = StampReport(fixture, "Parent");
        int details = Enumerable.Range(0, doc.Layout.Sections.Count).First(i => doc.Layout.Sections[i].Name.StartsWith("Details", StringComparison.Ordinal));
        return ReportDocument.Open(doc.InsertControl(new("", details, "Subreport", "Lines", new(0, 400, 6000, 600)) { Report = child, ReportName = "Lines" }));
    }

    [Theory]
    [InlineData("Boolean", 2, "0002 00000002 0000 00000002 0001")]
    [InlineData("Date", 4, "0000")]
    [InlineData("DateTime", 8, "0000")]
    public void ANewBooleanDateOrDateTimeLinkParameterHasTheDesignersStoredForm(string type, int width, string values)
    {
        static byte[] Hex(string text) => Convert.FromHexString(text.Replace(" ", ""));
        byte code = type switch { "Boolean" => 8, "Date" => 9, _ => 15 };
        const string name = "Pm-orders.key", link = "crobj://{0A0B0C0D-0000-0000-0000-000000000001}";
        var created = NativeParameterRecord.CreateLink(name, type, 7, link);
        byte[] head = [.. Str(name), code, .. U16(width), .. Hex("00000001 00"), .. Hex("00000000")];
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(head.Length - 4), width);
        bool listed = type == "Boolean";
        byte[] expected =
        [
            .. Frame(113, head), .. U16(7), .. Str(name), // the name doubles as the prompt text
            0, 1,                                         // a link created it
            .. Hex("00000001 00 00FFFF"), code,           // no source field
            .. Hex(values),
            .. new byte[18],                              // no limits
            .. Hex("00000001 00"),                        // no edit mask
            .. Enumerable.Repeat((byte)0xff, 32),         // unused bounds
            0, .. Hex("0000 0000 0000 0001 0000 0000 0000 0001"), // one discrete value that is not nullable
            .. Str(name), .. new byte[8],
            .. listed ? Hex("00000001 00 00000001 00") : [], // the two values have no description
            .. Hex("00 00000001 00"), .. Str(link), .. new byte[4]
        ];
        Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(created.Data()));
        Assert.False(created.Nullable);
    }

    [Theory]
    [InlineData("TemporalStamps", SinceSource, "DateTime")]
    [InlineData("TemporalDates", SinceSource, "Date")]
    [InlineData("TemporalStamps", "@Late", "Boolean")]
    public async Task ALinkCreatesItsBooleanDateOrDateTimeParameterAndSelectsEachParentsRows(string fixture, string source, string type)
    {
        var doc = StampParent(fixture);
        byte[] original = doc.SaveDesign(new());
        var placement = Assert.Single(Subreports(doc));
        // Both editors offer a source for a new parameter by this answer.
        Assert.True(doc.Layout.SubreportLinkFields!.Single(f => f.Source == source).CreatesParameter);

        // The parameter, the link and the selection are one edit, so one undo removes them all.
        byte[] linked = new NativeEdit(doc.Layout.Revision!, SetSubreportLinks: [NewLink(placement.Id, source, source)]).Apply(doc);
        Assert.Equal(original, doc.SaveDesign(new()));
        var saved = ReportDocument.Open(linked);
        var link = Assert.Single(Assert.Single(Subreports(saved)).SubreportLinks!);
        Assert.Equal(("Pm-" + source, source, (bool?)true, source), (link.Parameter, link.Source, link.SelectData, link.SelectionField));
        var parameter = Assert.Single(Child(saved, Subreports(saved)[0]).ParameterDefinitions!);
        Assert.Equal(type, parameter.Definition.Type);
        Assert.False(parameter.CanEdit);
        Assert.Equal(type == "Boolean" ? "false,true" : "", string.Join(",", parameter.Definition.Values.Select(v => v.Value)));
        string scope = "Subdocument " + Subreports(saved)[0].SubreportId![1..];
        Assert.All(PromptSlots(linked, scope).Skip(1), text => Assert.Contains("<Nullable>false</Nullable>", text));
        Assert.Contains("<ValueType>" + type + "</ValueType>", PromptSlots(linked, scope)[0]);
        Assert.Equal(type == "Boolean" ? 2 : 0, Regex.Matches(PromptSlots(linked, scope)[1], "<Row ").Count);
        // An unrelated edit afterwards keeps the parameter and the link.
        Assert.Equal(NativeReportFixture.StreamBytes(linked, scope), NativeReportFixture.StreamBytes(saved.SaveDesign(new()), scope));

        bool day = type == "Date";
        object Row(int id, string? since) => new Dictionary<string, object?> { ["customer.customer_id"] = id, [SinceSource] = since };
        // Lines 11 and 12 share a day and differ in the time. Line 14 has no key, as parent 3.
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { Row(1, day ? "2019-03-04" : "2019-03-04T08:30:15"), Row(2, day ? "2021-11-23" : "2021-11-23T09:41:30"), Row(3, null) },
            subreports = new Dictionary<string, object>
            {
                ["Lines"] = new[] { Row(11, day ? "2019-03-04" : "2019-03-04T08:30:15"), Row(12, day ? "2019-03-05" : "2019-03-04T17:00:00"),
                    Row(13, day ? "2021-11-23" : "2021-11-23T09:41:30"), Row(14, null) }
            }
        });
        var printed = await PrintedReport.RenderAsync(linked, data);
        var first = PrintedReport.ReadPage(printed.Pdf, 1);
        string text = string.Join("\n", Enumerable.Range(1, first.Count).Select(n => PrintedReport.ReadPage(printed.Pdf, n).Text));
        string order = string.Join(" ", Regex.Matches(text, @"(?:Parent|Line)\d+").Select(m => m.Value));
        // Without a key the Boolean formula answers False, so it selects the early lines as parent 1 does.
        Assert.Equal(type == "Boolean" ? "Parent1 Line11 Line12 Line14 Parent2 Line13 Parent3 Line11 Line12 Line14"
            : "Parent1 Line11 Parent2 Line13 Parent3", order);
    }

    [Theory]
    [InlineData("Currency")]
    [InlineData("Time")]
    public void ALinkRefusesACurrencyOrTimeParameterByName(string type)
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        doc = ReportDocument.Open(doc.SetParameter(new("", "Create", Definition: new ParameterDefinition { Name = "Cutoff", Type = type })));
        var error = Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(NewLink(Placement(doc, "ByName").Id, "?Cutoff")));
        Assert.Contains("cannot create a " + type + " link parameter", error.Message);
        Assert.DoesNotContain(doc.Layout.SubreportLinkFields!, f => f.Source == "?Cutoff");
    }
}
