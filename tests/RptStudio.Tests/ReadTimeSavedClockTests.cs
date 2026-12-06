using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ReadTimeSavedClockTests
{
    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Crystal", true)]
    [InlineData("Basic", false)]
    [InlineData("Basic", true)]
    public async Task SavedClockAndRetrievedNumberSurviveNamedCallers(string syntax, bool namedClock)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
        void Set(string name, string language, string type, string source)
        {
            var doc = ReportDocument.Open(bytes);
            var field = doc.Layout.Scripts.SingleOrDefault(s => s.Kind == "Formula field" && s.Name == name);
            bytes = doc.SetScript(new("", name, language, type, source) { Ordinal = field?.Ordinal });
        }

        bool basic = syntax == "Basic";
        string assign = basic ? "Formula = " : "";
        Set("ReadId", syntax, "Number", basic
            ? "WhileReadingRecords\nFormula = {customer.credit_limit}"
            : "WhileReadingRecords; {customer.credit_limit}");
        string clock = "ModificationDate";
        if (namedClock)
        {
            Set("StoredCutoff", syntax, "Date", assign + clock);
            clock = "{@StoredCutoff}";
        }
        // SAP reads July 24, 2026 from the public BasicSyntax report's native header.
        string condition = $"Year({clock}) = 2026 And Month({clock}) = 7 And Day({clock}) = 24";
        Set("StampedId", syntax, "Number", basic
            ? $"If {condition} Then\nFormula = {{@ReadId}}\nElse\nFormula = {{@ReadId}} + 100\nEnd If"
            : $"If {condition} Then {{@ReadId}} Else {{@ReadId}} + 100");
        Set("NamedId", syntax, "Number", assign + "{@StampedId}");
        Set("BasicHello", "Crystal", "String",
            """If {@NamedId} = 31 Then "JulyA" Else If {@NamedId} = 72 Then "JulyB" Else "WrongClock" """);

        using var data = JsonDocument.Parse("""
            {"reportDate":"2050-09-08","rows":[{"customer.name":"Alder","customer.tier":"A","customer.credit_limit":31},
                                               {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":72}]}
            """);
        var printed = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("JulyA", text);
        Assert.Contains("JulyB", text);
        Assert.DoesNotContain("WrongClock", text);
    }
}
