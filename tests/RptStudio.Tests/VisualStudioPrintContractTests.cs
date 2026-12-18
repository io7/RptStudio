using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using Xunit;
using Host = RptStudio.VisualStudio;

namespace RptStudio.Tests;

public sealed class VisualStudioPrintContractTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrintRepliesKeepRefreshTextInTheExpectedJsonDialect(bool web)
    {
        const string rows = """{"tables":{"Demo":[{"Label":"Øst + vest / <demo> & \"quoted\""}]}}""";
        using var output = new MemoryStream();
        var protocol = new EditorProtocol(Stream.Null, output, web ? JsonSerializerOptions.Web : JsonSerializerOptions.Default);
        protocol.Json(new PrintedReport([1, 2, 3], []) { RefreshedData = rows });
        if (web)
        {
            using var response = JsonDocument.Parse(output.ToArray());
            Assert.Equal(rows, response.RootElement.GetProperty("refreshedData").GetString());
            Assert.Equal("AQID", response.RootElement.GetProperty("pdf").GetString());
        }
        else
        {
            var response = Host.EngineJson.Deserialize<Host.PrintSnapshot>(output.ToArray());
            Assert.Equal(rows, response.RefreshedData);
            Assert.Equal("AQID", response.Pdf);
        }
    }

    [Fact]
    public void RefreshFitsTheWorkerPipeWhenTheSourceContainsManyPlusSigns()
    {
        // SQL refresh preserves the original JSON. A plus is one input byte but
        // the default HTML-safe JSON encoder writes a six-byte escape for it.
        const int mib = 1024 * 1024;
        string rows = "{\"tables\":{\"Demo\":[{\"Label\":\"" + new string('+', 5 * mib) + "\"}]}}";
        using var output = new MemoryStream(72 * mib);
        var protocol = new EditorProtocol(Stream.Null, output, JsonSerializerOptions.Default);
        protocol.Json(new PrintedReport(new byte[31 * mib], []) { RefreshedData = rows });
        Assert.InRange(output.Length, 41L * mib, 64L * mib);
    }

    private const string Data = """{"parameters":{"City":"Ås"},"rows":[{"amount":150.0300}]}""";

    [Fact]
    public void OrdinaryPrintPassesThroughTheOriginalUtf8()
    {
        var request = Host.PrintRequest.ForReport(" \n" + Data, new(), null, false, null);
        Assert.Equal("print-report", request.Command);
        Assert.Equal(Encoding.UTF8.GetBytes(" \n" + Data), request.Payload);
    }

    [Theory]
    [InlineData(null, false, "print-with-ranges")]
    [InlineData(null, true, "print-saved")]
    [InlineData(@"C:\Demos\A & B.db", false, "print-sqlite")]
    public void ARangeIsADictionaryEntryAndOnlySqliteAddsAPath(string? file, bool saved, string command)
    {
        var ranges = new Dictionary<string, Host.PrintInterval[]>
        {
            ["A/B"] = [new() { Lower = "3.50", IncludeLower = true }, new() { Upper = "7", IncludeUpper = true }]
        };
        var request = Host.PrintRequest.ForReport(Data, ranges, file, saved, null);
        Assert.Equal(command, request.Command);
        using var document = JsonDocument.Parse(request.Payload);
        var root = document.RootElement;
        Assert.Equal(file == null ? 2 : 3, root.EnumerateObject().Count());
        if (file != null) Assert.Equal(file, root.GetProperty("path").GetString());
        Assert.Equal(Data, root.GetProperty("data").GetRawText());
        var values = root.GetProperty("ranges").GetProperty("A/B").Deserialize<ParameterInterval[]>();
        Assert.NotNull(values);
        Assert.Equal([new ParameterInterval("3.50", null, true, false), new(null, "7", false, true)], values);
    }

    [Fact]
    public void ServerSelectionUsesTheWorkerShapeAndStaysOutsideTheRows()
    {
        var selection = new Host.SqlServerSelection
        {
            Connection = new() { Server = "fictional", Database = "Catalog" },
            Table = new()
            {
                Id = 31, Name = "Open orders", Schema = "billing", IsView = true,
                Columns = [new() { Name = "amount", Type = "Currency", SqlType = "money" }]
            },
            OrderBy = "amount"
        };
        var request = Host.PrintRequest.ForReport(Data, new(), null, false, selection);
        Assert.Equal("print-sqlserver", request.Command);
        using var document = JsonDocument.Parse(request.Payload);
        var root = document.RootElement;
        Assert.Equal(3, root.EnumerateObject().Count());
        Assert.Equal(Data, root.GetProperty("data").GetRawText());
        Assert.Empty(root.GetProperty("ranges").EnumerateObject());
        var actual = root.GetProperty("selection").Deserialize<SqlServerSelection>(NativeEdit.JsonOptions(false))!;
        Assert.Equal(new SqlServerDatabase("fictional", "Catalog"), actual.Connection);
        Assert.Equal((31, "billing", "Open orders", true), (actual.Table.Id, actual.Table.Schema, actual.Table.Name, actual.Table.IsView));
        Assert.Equal(new SqlServerColumn("amount", "Currency", "money"), Assert.Single(actual.Table.Columns));
        Assert.Equal("amount", actual.OrderBy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DrilldownSendsTheOrderedPathAndOnlyRequestsSavedSelectionWhenNeeded(bool saved)
    {
        var request = Host.PrintRequest.ForSubreport(Data, [
            new() { Section = 7, Placement = 1, Parameters = new() { ["Region"] = "A/ø", ["Amount"] = null } },
            new() { Section = 11, Placement = 4, StartedAtUnixSeconds = 1710930100 }
        ], saved);
        Assert.Equal("print-subreport", request.Command);
        using var document = JsonDocument.Parse(request.Payload);
        var root = document.RootElement;
        Assert.Equal(Data, root.GetProperty("Data").GetRawText());
        Assert.Equal(saved, root.TryGetProperty("SavedSelection", out var flag));
        if (saved) Assert.True(flag.GetBoolean());
        var path = root.GetProperty("Path").Deserialize<SubreportTarget[]>()!;
        Assert.Equal(2, path.Length);
        Assert.Equal((7, 1), (path[0].Section, path[0].Placement));
        Assert.Equal("A/ø", path[0].Parameters["Region"]);
        Assert.Null(path[0].Parameters["Amount"]);
        Assert.Null(path[0].StartedAtUnixSeconds);
        Assert.Equal(1710930100L, path[1].StartedAtUnixSeconds);
    }

    [Fact]
    public void TheHostCanReadTheWorkersPdfLinksRangesAndSavedRowMessage()
    {
        var result = new PrintedReport([2, 5, 9], ["example"])
        {
            SavedRowCount = 30, RefreshedData = Data,
            Links = [new(1, 1.5f, 2, 30, 12, "Order", new(3, 4, new() { ["Key"] = "25" }))],
            Ranges = [new("Limit", "Choose", "Number", [new("5", null, false, false)])]
        };
        var host = Host.EngineJson.Deserialize<Host.PrintSnapshot>(JsonSerializer.SerializeToUtf8Bytes(result));
        Assert.Equal(result.Pdf, Convert.FromBase64String(host.Pdf));
        Assert.Equal("example", Assert.Single(host.Warnings));
        Assert.Equal(result.SavedRowsMessage, host.SavedRowsMessage);
        Assert.Equal(Data, host.RefreshedData);
        var link = Assert.Single(host.Links);
        Assert.Equal(1.5, link.X);
        Assert.Equal("25", link.Target.Parameters["Key"]);
        var range = Assert.Single(Assert.Single(host.Ranges).Values);
        Assert.Equal("5", range.Lower);
        Assert.False(range.IncludeLower);
        Assert.Null(range.Upper);

        var page = new PrintedPage(2, 3, [11, 27], "Ås");
        var shown = Host.EngineJson.Deserialize<Host.PrintPage>(JsonSerializer.SerializeToUtf8Bytes(page));
        Assert.Equal((2, 3, "Ås"), (shown.Number, shown.Count, shown.Text));
        Assert.Equal(page.Image, Convert.FromBase64String(shown.Image));
    }

    [Fact]
    public void DataAndOptionsKeepSeparateByteLimits()
    {
        const int max = 8 * 1024 * 1024;
        var text = Data + new string(' ', max - Encoding.UTF8.GetByteCount(Data));
        Assert.Equal(max, Host.PrintRequest.ForReport(text, new(), null, false, null).Payload.Length);
        Assert.Throws<ArgumentException>(() => Host.PrintRequest.ForReport(text + " ", new(), null, false, null));
        Assert.Throws<ArgumentException>(() => Host.PrintRequest.ForSubreport(text + " ", [], false));
        var large = new string('a', 250 * 1024);
        Assert.Throws<ArgumentException>(() => Host.PrintRequest.ForReport(Data, new() { [large] = [] }, null, false, null));
        Assert.Throws<ArgumentException>(() => Host.PrintRequest.ForSubreport(Data, [new() { Parameters = new() { ["K"] = large } }], false));
    }
}
