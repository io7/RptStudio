using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using RptStudio.Core;

var builder = WebApplication.CreateBuilder(args);
const int requestLimit = ReportDocument.MaxFileSize + 512 * 1024;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = requestLimit);
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = ReportDocument.MaxFileSize;
    options.MemoryBufferThreshold = requestLimit;
    options.ValueLengthLimit = 256 * 1024;
});
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/sample.rpt", () => Results.File(
    Path.Combine(AppContext.BaseDirectory, "samples", "ReportCustomer.rpt"), "application/octet-stream"));

app.MapPost("/api/open", (HttpRequest request) => ProcessReport(request, save: false));
app.MapPost("/api/save", (HttpRequest request) => ProcessReport(request, save: true));
app.Run();

static async Task<IResult> ProcessReport(HttpRequest request, bool save)
{
    // A custom request header keeps ordinary cross-origin HTML forms from invoking the local parser.
    if (request.Headers["X-RptStudio"] != "1") return Results.BadRequest("Use the RptStudio editor.");
    if (!request.HasFormContentType) return Results.BadRequest("Choose a report file.");

    try
    {
        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        var file = form.Files.GetFile("report");
        if (file is null || file.Length == 0) return Results.BadRequest("Choose a report file.");
        if (file.Length > ReportDocument.MaxFileSize) return Results.BadRequest("Choose a report of 16 MiB or less.");
        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        var document = ReportDocument.Open(buffer.GetBuffer().AsSpan(0, (int)file.Length));
        if (!save) return Results.Ok(document.Layout);

        var edits = JsonSerializer.Deserialize<Dictionary<string, string>>(form["edits"].ToString());
        if (edits is null) return Results.BadRequest("Missing report edits.");
        var result = document.SaveCopy(edits);
        return Results.File(result, "application/octet-stream", "edited.rpt");
    }
    catch (JsonException)
    {
        return Results.BadRequest("The edit list could not be read.");
    }
    catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
    {
        return Results.BadRequest(ex.Message);
    }
}
