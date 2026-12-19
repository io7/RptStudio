using System.Text;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.VisualStudio;
using Xunit;

namespace RptStudio.Tests;

public sealed class VisualStudioTransportTests
{
    [Theory]
    [InlineData("preview-grid", 1024)]
    [InlineData("preview-row", 256)]
    public async Task OversizedPreviewTextIsRejectedBeforeStartingTheWorker(string command, int kib)
    {
        string data = "\"" + new string('Ø', kib * 512) + "\"";
        Assert.True(data.Length < kib * 1024);
        Assert.True(Encoding.UTF8.GetByteCount(data) > kib * 1024);
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            command == "preview-grid" ? (Task)EngineClient.PreviewAsync([], new TemplateObject { Id = "grid", FormatIndex = 0 }, data, 0)
                : EngineClient.PreviewRowAsync([], "", data));
        Assert.Contains(command == "preview-grid" ? "1 MiB" : "256 KiB", error.Message);
    }

    [Fact]
    public async Task UnframedInputKeepsEveryByteOfTheFile()
    {
        byte[] file = [0, 255, 1, 0, 2, 3, 0];
        using var input = new MemoryStream();
        await EngineTransport.WriteInputAsync(input, file, null, null);
        Assert.Equal(file, input.ToArray());
    }

    [Fact]
    public async Task LengthCountsUtf8BytesAndTheFileHasNoPrefix()
    {
        byte[] request = Encoding.UTF8.GetBytes("Å" + new string('z', 256));
        using var input = new MemoryStream();
        await EngineTransport.WriteInputAsync(input, [255, 0], request, null);
        byte[] expected = [2, 1, 0, 0, .. request, 255, 0];
        Assert.Equal(expected, input.ToArray());
    }

    [Theory]
    [InlineData("save-design")]
    [InlineData("save-clocks")]
    [InlineData("preview-clocks")]
    public async Task DesktopFramesReachTheWorkerWithoutChangingTheReport(string command)
    {
        byte[] report = ReportDocument.CreateBlank();
        byte[] request = command switch
        {
            "save-design" => "{}"u8.ToArray(),
            "save-clocks" => report,
            _ => []
        };
        byte[]? origins = command switch
        {
            "save-design" => null,
            "save-clocks" => "[]"u8.ToArray(),
            _ => []
        };
        using var input = new MemoryStream();
        await EngineTransport.WriteInputAsync(input, report, request, origins);
        input.Position = 0;
        using var output = new MemoryStream();
        using var errors = new StringWriter();
        int exit = await EditorWorker.Run([command], input, output, errors);
        Assert.Equal("", errors.ToString());
        Assert.Equal(0, exit);
        Assert.Equal(report, output.ToArray());
    }

    [Fact]
    public async Task TheTwoClockFramesAreSeparateFromTheCurrentFile()
    {
        byte[] origins = """[{"Scope":"child","Design":"old","Day":4,"Seconds":12}]"""u8.ToArray();
        using var input = new MemoryStream();
        await EngineTransport.WriteInputAsync(input, [3, 4, 0], [255, 0], origins);
        input.Position = 0;
        var protocol = new EditorProtocol(input, Stream.Null, new());
        var (previous, children) = protocol.Clocks();
        Assert.Equal(new byte[] { 255, 0 }, previous);
        Assert.Equal(new NewSubreportClock("child", "old", 4, 12), Assert.Single(children!));
        Assert.Equal(new byte[] { 3, 4, 0 }, protocol.Template());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(65537, false)]
    [InlineData(65538, true)]
    [InlineData(196610, true)]
    public async Task OutputIsBoundedAndDrainedEvenAfterOverflow(int size, bool tooLarge)
    {
        const int limit = 65537;
        byte[] file = new byte[size];
        if (size > 0) file[^1] = 255;
        using var source = new MemoryStream(file);
        using var result = new MemoryStream();
        Assert.Equal(tooLarge, await EngineTransport.ReadBoundedAsync(source, result, limit));
        Assert.Equal(source.Length, source.Position);
        Assert.True(result.Length <= limit);
        if (!tooLarge) Assert.Equal(file, result.ToArray());
    }

    [Fact]
    public async Task DiagnosticsKeepTheFirstCharactersAndDrainTheRest()
    {
        string message = new string('ø', 4096) + "Å" + new string('Z', 9000);
        using var source = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(message)));
        Assert.Equal(message[..4097], await EngineTransport.ReadBoundedErrorAsync(source, 4097));
        Assert.True(source.EndOfStream);
    }

    [Fact]
    public async Task ACancelledRequestDoesNotRequireAnInstalledWorker()
    {
        var token = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => EngineTransport.RunAsync([], "inspect", null, token));
        Assert.Equal(token, error.CancellationToken);
    }
}
