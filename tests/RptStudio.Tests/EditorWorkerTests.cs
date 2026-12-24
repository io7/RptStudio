using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.EditorHost;
using Xunit;

namespace RptStudio.Tests;

public sealed class EditorWorkerTests
{
    private static async Task<(int Exit, byte[] Output, string Error)> Run(byte[] bytes, params string[] args)
    {
        using var input = new MemoryStream(bytes);
        using var output = new MemoryStream();
        using var error = new StringWriter();
        int exit = await EditorWorker.Run(args, input, output, error);
        return (exit, output.ToArray(), error.ToString().TrimEnd());
    }

    private static byte[] Length(int count)
    {
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, count);
        return prefix;
    }

    private static byte[] Frame(byte[] bytes) => [.. Length(bytes.Length), .. bytes];
    private static byte[] Request(string json, byte[]? report = null) => [.. Frame(Encoding.UTF8.GetBytes(json)), .. report ?? []];

    [Fact]
    public async Task InvalidCommandsAndFlagsNeverStartARequest()
    {
        foreach (string[] args in new string[][] { [], ["Inspect"], ["inspect", "--WEB"], ["inspect", "--web", "--web"] })
        {
            var result = await Run([], args);
            Assert.Equal(2, result.Exit);
            Assert.Empty(result.Output);
            Assert.StartsWith("Unknown editor command or protocol version. Expected inspect, ", result.Error);
            Assert.EndsWith("print-job, parameter-list or commit-file.", result.Error);
        }
    }

    // An editor closes the input to cancel a print job, also while it still sends the pages.
    [Fact]
    public async Task APrintJobCancelledBeforeItsPagesArriveSendsNothing()
    {
        byte[] whole = [.. Request("""{"printer":"Nowhere","title":"Cut","copies":1}"""), .. Frame([1, 2, 3, 4])];
        foreach (int length in new[] { 0, 2, 20, whole.Length - 6, whole.Length - 1 })
        {
            var result = await Run(whole[..length], ["print-job"]);
            Assert.Equal((0, ""), (result.Exit, result.Error));
            using var outcome = JsonDocument.Parse(result.Output);
            Assert.Equal("cancelled", outcome.RootElement.GetProperty("State").GetString());
            Assert.Contains("Nothing was sent", outcome.RootElement.GetProperty("Message").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothEditorsInspectTheSameReportAndSaveRawBytes(bool web)
    {
        var report = ReportDocument.CreateBlank();
        string[] Args(string name) => web ? [name, "--web"] : [name];
        var result = await Run(report, Args("inspect"));
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Error);
        using var layout = JsonDocument.Parse(result.Output);
        string key = web ? "revision" : "Revision";
        Assert.False(layout.RootElement.TryGetProperty(web ? "Revision" : "revision", out _));
        var revision = layout.RootElement.GetProperty(key).GetString();
        Assert.Equal(ReportDocument.Open(report).Layout.Revision, revision);

        string request = JsonSerializer.Serialize(new { revision, changes = new { } });
        var saved = await Run(Request(request, report), Args("edit-v1"));
        Assert.Equal(0, saved.Exit);
        Assert.Empty(saved.Error);
        Assert.Equal(report, saved.Output);
    }

    [Theory]
    [InlineData("save", "{}")]
    [InlineData("save-design", "{}")]
    public async Task LegacyEditsReturnNativeBytes(string command, string json)
    {
        var report = ReportDocument.CreateBlank();
        var result = await Run(Request(json, report), command);
        Assert.Equal(0, result.Exit);
        Assert.Equal(report, result.Output);
    }

    [Theory]
    [InlineData("{\"revision\":\"earlier\",\"changes\":{}}", "different report revision")]
    [InlineData("{\"revision\":\"earlier\",\"unsupported\":true}", "unsupported")]
    [InlineData("{\"changes\":{}}", "revision")]
    public async Task VersionedEditsRejectInvalidRequestsWithoutWritingAnything(string json, string reason)
    {
        var result = await Run(Request(json, ReportDocument.CreateBlank()), "edit-v1", "--web");
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains(reason, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("save-clocks", true)]
    [InlineData("preview-clocks", false)]
    public async Task ClocksReadTwoFramesBeforeTheCurrentReport(string name, bool saved)
    {
        var report = ReportDocument.CreateBlank();
        var result = await Run([.. Frame(saved ? report : []), .. Frame(saved ? "[]"u8.ToArray() : []), .. report], name);
        Assert.Equal(0, result.Exit);
        Assert.Equal(report, result.Output);
        var oversized = await Run([.. Frame([]), .. Length(65537)], name);
        Assert.Equal(1, oversized.Exit);
        Assert.Equal("Invalid edit list size.", oversized.Error);
    }

    [Theory]
    [InlineData("save-design", 8388608)]
    [InlineData("edit-v1", 53127856)]
    [InlineData("insert-control", 53127856)]
    [InlineData("save-clocks", 16777216)]
    [InlineData("print-with-ranges", 8650752)]
    [InlineData("print-sqlite", 8650752)]
    [InlineData("print-subreport", 8650752)]
    [InlineData("print-saved", 8650752)]
    [InlineData("print-sqlserver", 8912896)]
    [InlineData("print-page", 8388608)]
    public async Task RejectsOversizedFramesBeforeReadingTheirContents(string command, int limit)
    {
        var result = await Run(Length(limit + 1), command);
        Assert.Equal(1, result.Exit);
        Assert.Equal("Invalid edit list size.", result.Error);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("print-with-ranges", "{}")]
    [InlineData("print-saved", "{\"data\":{},\"ranges\":{},\"unexpected\":true}")]
    [InlineData("print-sqlite", "{\"data\":{},\"ranges\":{}}")]
    public async Task PreviewEnvelopesAreCheckedBeforeRendering(string command, string json)
    {
        var result = await Run(Request(json, ReportDocument.CreateBlank()), command);
        Assert.Equal(1, result.Exit);
        Assert.Equal("Expected preview data and edited ranges.", result.Error);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("new-sqlite-report", "SqliteCreation")]
    [InlineData("new-sqlserver-report", "SqlServerCreation")]
    [InlineData("print-sqlserver", "SqlServerPrint")]
    [InlineData("commit-file", "FileCommit")]
    public async Task StrictRequestErrorsKeepTheOriginalContractName(string command, string contract)
    {
        var result = await Run(Request("{\"unexpected\":true}"), command, "--web");
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.Contains($"'{contract}'", result.Error);
    }

    [Theory]
    [InlineData("new-report", "\"relative.rpt\"")]
    [InlineData("new-sqlite-report", "{\"target\":\"relative.rpt\"}")]
    [InlineData("new-sqlserver-report", "{\"target\":\"relative.rpt\"}")]
    public async Task ARelativeTargetIsRejectedBeforeTheSourceIsOpened(string command, string json)
    {
        var result = await Run(Request(json), command, "--web");
        Assert.Equal(1, result.Exit);
        Assert.Equal("Choose a full path ending in .rpt for the new report.", result.Error);
        Assert.Empty(result.Output);
    }

    [Theory]
    [InlineData("save-design", new byte[] { 1, 2 })]
    [InlineData("save-design", new byte[] { 10, 0, 0, 0, (byte)'{', (byte)'}' })]
    [InlineData("save-clocks", new byte[] { 0, 0, 0, 0, 5, 0, 0, 0, (byte)'[' })]
    public async Task TruncatedFramesFailWithoutWritingOutput(string command, byte[] truncated)
    {
        var result = await Run(truncated, command);
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Error);
    }

    [Fact]
    public async Task OversizedReportAndPdfStreamsAreRejectedWithoutOutput()
    {
        var oversizedReport = await Run(new byte[ReportDocument.MaxFileSize + 1], "inspect");
        Assert.Equal(1, oversizedReport.Exit);
        Assert.Equal("Choose a report of 16 MiB or less.", oversizedReport.Error);
        Assert.Empty(oversizedReport.Output);

        var oversizedPdf = await Run([.. Frame("1"u8.ToArray()), .. new byte[RptStudio.Printing.PrintedReport.MaxPdfSize + 1]], "print-page");
        Assert.Equal(1, oversizedPdf.Exit);
        Assert.Equal("The printed PDF exceeds 32 MiB.", oversizedPdf.Error);
        Assert.Empty(oversizedPdf.Output);
    }

    [Fact]
    public async Task CheckEditSizeRejectsOversizedNonSubreportEditsAndAcceptsSubreportPayload()
    {
        var report = ReportDocument.CreateBlank();
        string revision = ReportDocument.Open(report).Layout.Revision!;
        string padding = new string(' ', EditorProtocol.EditLimit + 16);
        string oversizedTextEdit = $"{{\"revision\":\"{revision}\",\"changes\":{{}}{padding}}}";
        var rejected = await Run(Request(oversizedTextEdit, report), "edit-v1", "--web");
        Assert.Equal(1, rejected.Exit);
        Assert.Equal("The edit or the embedded report exceeds the supported size.", rejected.Error);
        Assert.Empty(rejected.Output);

        var request = new EditorRequest(new byte[EditorProtocol.EditLimit + 100], JsonSerializerOptions.Web);
        request.CheckEditSize(new NewControl("", 0, "Subreport", "Child", new(0, 0, 100, 100)) { Report = new byte[128] });
        Assert.Throws<InvalidDataException>(() => request.CheckEditSize(null));
        Assert.Throws<InvalidDataException>(() => request.CheckEditSize(new NewControl("", 0, "Text", "Label", new(0, 0, 100, 100))));
    }

    [Theory]
    [InlineData("new-sqlite-report", "{}")]
    [InlineData("new-sqlserver-report", "{}")]
    [InlineData("commit-file", "{}")]
    public async Task MissingRequiredFieldsOnUnversionedCommandsAreRejected(string command, string json)
    {
        var result = await Run(Request(json), command, "--web");
        Assert.Equal(1, result.Exit);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Error);
    }
}
