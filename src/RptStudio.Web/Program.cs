using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using RptStudio.Core;

var builder = WebApplication.CreateBuilder(args);
const int requestLimit = ReportDocument.MaxFileSize + 512 * 1024;
const int gridDataLimit = 1024 * 1024;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = requestLimit);
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = requestLimit;
    options.MemoryBufferThreshold = requestLimit;
    options.ValueLengthLimit = 256 * 1024;
});
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/sample.rpt", () => Results.File(
    Path.Combine(AppContext.BaseDirectory, "samples", "ReportCustomer.rpt"), "application/octet-stream"));

app.MapPost("/api/open", (HttpRequest request) => ProcessReport(request, "open"));
app.MapPost("/api/save", (HttpRequest request) => ProcessReport(request, "save"));
app.MapPost("/api/preview-grid", (HttpRequest request) => ProcessReport(request, "preview-grid"));
app.MapPost("/api/preview-row", (HttpRequest request) => ProcessReport(request, "preview-row"));
app.MapPost("/api/check-suppress", (HttpRequest request) => ProcessReport(request, "check-suppress"));
app.MapPost("/api/check-format", (HttpRequest request) => ProcessReport(request, "check-format"));
app.MapPost("/api/inspect-format", (HttpRequest request) => ProcessReport(request, "inspect-format"));
app.MapPost("/api/inspect-text", (HttpRequest request) => ProcessReport(request, "inspect-text"));
app.MapPost("/api/check-object-format", (HttpRequest request) => ProcessReport(request, "check-object-format"));
app.MapPost("/api/check-script", (HttpRequest request) => ProcessReport(request, "check-script"));
app.Run();

static async Task<IResult> ProcessReport(HttpRequest request, string action)
{
    // A custom request header keeps ordinary cross-origin HTML forms from invoking the local parser.
    var protocol = request.Headers["X-RptStudio"];
    bool versionedWrite = protocol == "edit-v1";
    if (protocol != "1" && !versionedWrite) return Results.BadRequest("Use a supported RptStudio editor protocol.");
    if (!request.HasFormContentType) return Results.BadRequest("Choose a report file.");

    try
    {
        // Leave space for the entire grid beside a full-size template and its pending edits.
        if (action == "preview-grid" &&
            request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false, MaxRequestBodySize: requestLimit } size)
            size.MaxRequestBodySize = requestLimit + gridDataLimit;
        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        string data = "";
        if (action is "preview-grid" or "preview-row")
        {
            bool grid = action == "preview-grid";
            int limit = grid ? gridDataLimit : 256 * 1024;
            string error = grid ? "Choose a JSON file of 1 MiB or less." : "Use a preview row of 256 KiB or less.";
            // Browsers expand LF to CRLF in form text. A file part preserves the selected
            // JSON byte for byte. Keep accepting text from older clients.
            if (form.Files.GetFile("data") is { } upload)
            {
                if (upload.Length > limit) return Results.BadRequest(error);
                using var reader = new StreamReader(upload.OpenReadStream(), new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
                data = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
            }
            else
            {
                data = form["data"].ToString();
                if (Encoding.UTF8.GetByteCount(data) > limit) return Results.BadRequest(error);
            }
        }
        var file = form.Files.GetFile("report");
        if (file is null || file.Length == 0) return Results.BadRequest("Choose a report file.");
        if (file.Length > ReportDocument.MaxFileSize) return Results.BadRequest("Choose a report of 16 MiB or less.");
        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        var document = ReportDocument.Open(buffer.GetBuffer().AsSpan(0, (int)file.Length));
        if (action == "open") return Results.Ok(document.Layout);
        if (action == "check-suppress")
            return Results.Ok(document.ValidateSuppressFormula(form["id"].ToString(), form["formula"].ToString()));
        if (action == "check-script")
            return Results.Ok(document.CheckScript(JsonSerializer.Deserialize<ScriptChange>(form["script"].ToString(), NativeEdit.JsonOptions(true))
                ?? throw new ArgumentException("Choose a report script.")));
        if (action == "check-format")
            return Results.Ok(document.ValidateFormatFormula(form["id"].ToString(), form["formula"].ToString()));
        byte[] result;
        var options = NativeEdit.JsonOptions(versionedWrite);
        if (versionedWrite)
        {
            var edit = JsonSerializer.Deserialize<NativeEdit>(form["design"].ToString(), options);
            if (edit == null) return Results.BadRequest("Missing report edits.");
            result = edit.Apply(document);
        }
        else if (form.TryGetValue("design", out var design))
        {
            var changes = JsonSerializer.Deserialize<DesignChanges>(design.ToString(), options);
            if (changes is null) return Results.BadRequest("Missing report edits.");
            result = document.SaveDesign(changes);
        }
        else
        {
            var edits = JsonSerializer.Deserialize<Dictionary<string, string>>(form["edits"].ToString(), options);
            if (edits is null) return Results.BadRequest("Missing report edits.");
            result = document.SaveCopy(edits);
        }
        if (action == "inspect-text")
            return Results.Ok(ReportDocument.Open(result).InspectText(JsonSerializer.Deserialize<TextContentTarget>(form["target"].ToString(), options)
                ?? throw new ArgumentException("Select a text object.")));
        if (action is "inspect-format" or "check-object-format")
        {
            var effective = ReportDocument.Open(result);
            if (action == "inspect-format")
                return Results.Ok(effective.InspectFormat(JsonSerializer.Deserialize<FormatTarget>(form["target"].ToString(), options)
                    ?? throw new ArgumentException("Select an object.")));
            effective.SetObjectFormat(JsonSerializer.Deserialize<ObjectFormatChange>(form["format"].ToString(), options)
                ?? throw new ArgumentException("Choose a format property."));
            return Results.Ok("Formula checked.");
        }
        if (action == "preview-grid")
        {
            int? measure = 0;
            if (form.TryGetValue("measure", out var choice))
            {
                if (choice == "all") measure = null;
                else if (int.TryParse(choice, out int index)) measure = index;
                else return Results.BadRequest("Choose an available cross-tab measure.");
            }
            string id = form["id"].ToString();
            int? placement = RptStudio.GridPreviewPlacement.IndexOf(document, id);
            var effective = ReportDocument.Open(result);
            string current = RptStudio.GridPreviewPlacement.Resolve(effective, id, placement);
            return Results.Ok(effective.PreviewCrossTab(current, data, measure));
        }
        if (action == "preview-row")
            return Results.Ok(ReportDocument.Open(result).PreviewRow(form["id"].ToString(), data));
        return Results.File(result, "application/octet-stream", "edited.rpt");
    }
    catch (JsonException ex)
    {
        return Results.BadRequest("The edit list could not be read. " + ex.Message);
    }
    catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
    {
        return Results.BadRequest(ex.Message);
    }
}
