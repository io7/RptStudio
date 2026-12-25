using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using ReportDefinition = Majorsilence.Crystal.Model.ReportDefinition;

namespace RptStudio.Printing;

/// <summary>
/// Errors of a subreport carry its name: the main report and each subreport can have a formula with the same name.
/// </summary>
internal static class SubreportMessages
{
    /// <summary>The report engine met an error and left the rest of the pages out. The stem names the subreport that was open.</summary>
    internal sealed class Stopped(string message, string? stem) : Exception(message)
    {
        internal string? Stem { get; } = stem;
    }

    private const string Start = "Subreport ";
    private const string EngineStop = "Exception running report\r\n";

    internal static string Name(SubreportObject placement) => placement.ReportName.Length > 0 ? placement.ReportName : placement.SubreportName;

    /// <summary>The start of a message about this report, empty for the main report.</summary>
    internal static string Prefix(ReportDefinition root, ReportDefinition definition) =>
        Prefix(definition == root ? null : PrintData.Descendants(root).FirstOrDefault(s => s.Report == definition));

    internal static string Prefix(SubreportObject? placement) => placement == null ? "" : $"{Start}{Name(placement)}: ";

    internal static string Add(string prefix, string message) => message.StartsWith(Start, StringComparison.Ordinal) ? message : prefix + message;

    /// <summary>Puts the name in the warnings that a step has added to the list.</summary>
    internal static void Name(List<string> warnings, int from, string prefix)
    {
        for (int i = from; i < warnings.Count; i++) warnings[i] = Add(prefix, warnings[i]);
    }

    /// <summary>Runs a step for one report. Its error keeps the type and the marks that callers look for.</summary>
    internal static void Run(string prefix, Action step)
    {
        try { step(); }
        catch (Exception error) when (Named(prefix, error) is { } named) { throw named; }
    }

    internal static T Run<T>(string prefix, Func<T> step)
    {
        try { return step(); }
        catch (Exception error) when (Named(prefix, error) is { } named) { throw named; }
    }

    internal static async Task<T> RunAsync<T>(string prefix, Func<Task<T>> step)
    {
        try { return await step(); }
        catch (Exception error) when (Named(prefix, error) is { } named) { throw named; }
    }

    private static Exception? Named(string prefix, Exception error)
    {
        string message = Add(prefix, error.Message);
        if (message == error.Message) return null;
        Exception? named = error switch
        {
            ArgumentException => new ArgumentException(message, error),
            InvalidDataException => new InvalidDataException(message, error),
            NotSupportedException => new NotSupportedException(message, error),
            _ => null
        };
        if (named != null)
            foreach (var key in error.Data.Keys) named.Data[key] = error.Data[key];
        return named;
    }

    /// <summary>Builds the pages. The report engine ends them at an error, writes that in its log and returns the pages that it has.</summary>
    internal static async Task<Pages> BuildAsync(Report report)
    {
        var pages = await report.BuildPages();
        foreach (string item in (report.ErrorItems as IEnumerable<string>)?.ToArray() ?? [])
        {
            int at = item.IndexOf(EngineStop, StringComparison.Ordinal);
            if (at < 0) continue;
            pages.Dispose();
            // The log has the message, then the stack.
            string rest = item[(at + EngineStop.Length)..];
            int end = rest.IndexOf("\r\n", StringComparison.Ordinal);
            throw new Stopped(end < 0 ? rest : rest[..end], Stem(report));
        }
        return pages;
    }

    // The engine fails here for a report without a description, which is every report but a subreport.
    private static string? Stem(Report report)
    {
        try { return report.Description; }
        catch (NullReferenceException) { return null; }
    }
}
