using System.Text;
using RptStudio.Core;
using RptStudio.Core.Legacy85;

namespace RptStudio.EditorHost;

internal static class LegacyUpgrade
{
    private sealed record CopyRequest(string Source, string Target, string Revision, bool AcceptLosses);

    // Neither the preview nor the write reuses the read-only archive editor's Save As path.
    internal static void Review(EditorProtocol p)
    {
        string source = p.Request().Read<string>();
        var (revision, result, layout) = Prepare(source);
        var detail = new StringBuilder()
            .AppendLine("The new file will be an editable Schema-7 report. The 8.5 original stays unchanged.")
            .AppendLine($"The copy contains {layout.Sections.Count} sections and {layout.Sections.Sum(s => s.Objects.Count)} placed objects.");
        if (result.Losses.Count > 0)
        {
            detail.AppendLine().AppendLine("Changes and omissions");
            foreach (var loss in result.Losses) detail.AppendLine("• " + loss.Message);
        }
        if (result.Notices.Count > 0)
        {
            detail.AppendLine().AppendLine("Other conversion notes");
            foreach (var notice in result.Notices) detail.AppendLine("• " + notice.Message);
        }
        detail.AppendLine().Append("Check the layout, formulas and printed totals before using this copy.");
        p.Json(new { Revision = revision, Detail = detail.ToString(), HasLosses = !result.Lossless });
    }

    internal static void CreateCopy(EditorProtocol p)
    {
        var request = p.Request().Change<CopyRequest>();
        if (string.IsNullOrEmpty(request.Revision))
            throw new ArgumentException("Review the original report before creating a copy.");
        FileCommands.Create(p, request.Target, () =>
        {
            var (_, result, _) = Prepare(request.Source, request.Revision);
            if (!result.Lossless && !request.AcceptLosses)
                throw new InvalidOperationException("Review and accept the conversion losses before saving the copy.");
            return result.Bytes;
        });
    }

    private static (string Revision, LegacyConversionResult Result, ReportLayout Layout) Prepare(string source, string? expected = null)
    {
        if (!Path.IsPathFullyQualified(source) || !string.Equals(Path.GetExtension(source), ".rpt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a Crystal Reports 8.5 .rpt file.");
        byte[] bytes = EditorFile.Read(source);
        var original = ReportDocument.Open(bytes).Layout;
        if (expected != null && expected != original.Revision)
            throw new IOException("The original report changed. Review the latest file before creating a copy.");
        if (original.LegacyArchive?.Layout is not { Problem: null })
            throw new InvalidDataException("Choose a supported Crystal Reports 8.5 archive with a readable layout.");
        var result = LegacyConverter.Convert(bytes, LegacyConvertMode.Upgrade, DateTime.UtcNow);
        // Check that the copy can be reopened by the desktop editor before publishing any file.
        var layout = ReportDocument.Open(result.Bytes).Layout;
        if (layout.LegacyArchive != null || layout.Sections.Count == 0)
            throw new InvalidDataException("The converted report has no editable layout.");
        return (original.Revision!, result, layout);
    }
}
