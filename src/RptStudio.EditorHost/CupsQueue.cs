using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace RptStudio.EditorHost;

// The print service of Linux and macOS, through its own commands: lp, lpstat, lpoptions and cancel.
// It receives the exported PDF itself. The tests name a folder with stand-ins for these commands.
internal sealed class CupsQueue(string folder = "", TimeSpan? watch = null) : IPrintQueue
{
    private const double UsualMargin = 12; // points, about 4 mm: many printers cannot print closer to the edge
    private readonly TimeSpan watch = watch ?? TimeSpan.FromSeconds(30);

    private sealed record Result(int Exit, string Output, string Error);

    public PrintQueues List()
    {
        var names = Run("lpstat", ["-e"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string standard = Run("lpstat", ["-d"]).Output.Trim();
        return new(names, names.FirstOrDefault(n => standard.EndsWith(": " + n, StringComparison.Ordinal)));
    }

    public async Task<PrintOutcome> PrintAsync(PrintJob job, byte[] pdf, CancellationToken stop)
    {
        using var pages = new PrintPages(pdf, job);
        var arguments = new List<string> { "-d", job.Printer, "-t", job.Title, "-n", $"{job.Copies}",
            "-o", job.Collate ? "collate=true" : "collate=false" };
        if (!pages.AllPages) arguments.AddRange(["-P", pages.Ranges()]);
        string note = "";
        if (job.FitToPage) arguments.AddRange(["-o", "print-scaling=fit", "-o", "fit-to-page"]);
        else
        {
            arguments.AddRange(["-o", "media=" + Media(job.Printer, pages.Paper), "-o", "print-scaling=none"]);
            if (pages.FirstPageOutside(UsualMargin, UsualMargin, pages.Width - UsualMargin, pages.Height - UsualMargin) is int near)
                note = $" Page {near} has marks within 4 mm of the paper's edge. Many printers cannot print there: check that page.";
        }
        if (stop.IsCancellationRequested) return NothingSent();

        // Let lp finish once it has started. A job that it made without telling its number could not be cancelled.
        var sent = Run("lp", arguments, pdf);
        if (sent.Exit != 0) throw new NotPrintedException($"The print service refused the job for {job.Printer}: {Reason(sent)}");
        string queue = job.Printer.Split('/')[0];
        var id = Regex.Match(sent.Output, $@"{Regex.Escape(queue)}-\d+");
        if (!id.Success)
            return new("waiting", $"Sent to {job.Printer}: {pages.Summary}. The print service gave no job number, so RptStudio cannot follow it.{note}");

        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (state, said) = Read(queue, id.Value);
            if (Finished(state, said, job, pages, id.Value) is { } outcome) return outcome with { Message = outcome.Message + note };
            if (stop.IsCancellationRequested) return Cancel(queue, id.Value, job, pages);
            if (clock.Elapsed >= watch)
                return new("waiting", $"Sent to {job.Printer}: {pages.Summary}. Job {id.Value} is still in the print queue and has not finished.{said}{note}");
            try { await Task.Delay(500, stop); }
            catch (OperationCanceledException) { }
        }
    }

    private static PrintOutcome NothingSent() => new("cancelled", "Printing was cancelled. Nothing was sent to the printer.");

    private PrintOutcome Cancel(string queue, string id, PrintJob job, PrintPages pages)
    {
        var cancelled = Run("cancel", [id]);
        if (cancelled.Exit == 0)
            return new("cancelled", "Printing was cancelled. The job was removed from the print queue. Pages that had already reached the printer can still come out.");
        // The job can end while the user reaches for the button.
        var (state, said) = Read(queue, id);
        return Finished(state, said, job, pages, id)
            ?? new("problem", $"Job {id} could not be cancelled and can still print: {Reason(cancelled)}");
    }

    private static PrintOutcome? Finished(string state, string said, PrintJob job, PrintPages pages, string id) => state switch
    {
        "completed" => new("completed", $"Printed on {job.Printer}: {pages.Summary}. The print queue reports job {id} as completed."),
        "errors" => new("problem", $"The print queue finished job {id} on {job.Printer} with errors.{said} Check the pages at the printer."),
        "cancelled" => new("cancelled", $"Job {id} was cancelled in the print queue of {job.Printer}. The report is not printed, or only a part of it."),
        "aborted" => new("problem", $"The print queue gave up job {id} on {job.Printer}.{said} The report is not printed, or only a part of it."),
        "stopped" => new("problem", $"Not printed: the print queue of {job.Printer} is stopped.{said} Job {id} waits until the queue starts again."),
        "gone" => new("left", $"Sent to {job.Printer}: {pages.Summary}. Job {id} is no longer in the print queue, and the queue does not say how it ended. Check the pages at the printer."),
        _ => null
    };

    // lpstat prints a job as one line with its number, then indented lines with the queue's message and the reasons for its state.
    private (string State, string Said) Read(string queue, string id)
    {
        var listed = Run("lpstat", ["-l", "-W", "all", "-o", queue]);
        if (listed.Exit != 0) return ("unknown", $" The queue does not answer: {Reason(listed)}");
        var lines = listed.Output.Split('\n');
        int at = Array.FindIndex(lines, l => l.Split(' ', 2)[0] == id);
        if (at < 0) return ("gone", "");
        var details = lines.Skip(at + 1).TakeWhile(l => l.StartsWith('\t')).Select(l => l.Trim()).ToArray();
        string said = details.FirstOrDefault(l => l.StartsWith("Status: ", StringComparison.Ordinal)) is { Length: > 8 } message
            ? $" The queue says: “{message[8..].Trim()}”" : "";
        var reasons = details.SelectMany(l => l.Split(' ')).ToHashSet(StringComparer.Ordinal);
        bool Has(params string[] any) => any.Any(reasons.Contains);
        if (Has("job-completed-successfully", "job-completed-with-warnings")) return ("completed", said);
        if (Has("job-completed-with-errors")) return ("errors", said);
        if (Has("job-canceled-by-user", "job-canceled-by-operator", "job-canceled-at-device")) return ("cancelled", said);
        if (Has("aborted-by-system", "job-aborted-by-system", "document-format-error", "document-unprintable-error")) return ("aborted", said);
        if (Has("printer-stopped", "printer-stopped-partly", "job-stopped")) return ("stopped", said);
        // A job in a paused queue gives no reason at all. The printer's own line tells it.
        return (Run("lpstat", ["-p", queue]).Output.Contains(" disabled since ", StringComparison.Ordinal) ? "stopped" : "active", said);
    }

    // CUPS prints on the queue's own paper when it does not have the one that the job asks for.
    private string Media(string printer, Paper paper)
    {
        var options = Run("lpoptions", ["-p", printer, "-l"]);
        var sizes = options.Output.Split('\n').FirstOrDefault(l => l.StartsWith("PageSize/", StringComparison.Ordinal) ||
            l.StartsWith("media/", StringComparison.Ordinal))?.Split(':', 2)[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.TrimStart('*')).ToArray();
        bool custom = sizes == null || sizes.Any(s => s.StartsWith("Custom.", StringComparison.Ordinal));
        if (paper.Name != null && (custom || sizes!.Contains(paper.Name, StringComparer.OrdinalIgnoreCase))) return paper.Name;
        if (custom) return FormattableString.Invariant($"Custom.{paper.ShortSide:0.##}x{paper.LongSide:0.##}mm");
        throw new NotPrintedException($"The print queue {printer} does not offer {paper} paper, which the report uses. " +
            "Choose Fit to page or another printer.");
    }

    private static string Reason(Result result)
    {
        string text = result.Error.Trim() is { Length: > 0 } error ? error : result.Output.Trim();
        return text.Length > 0 ? text : $"exit code {result.Exit}.";
    }

    private Result Run(string command, IEnumerable<string> arguments, byte[]? input = null)
    {
        var start = new ProcessStartInfo(Path.Combine(folder, command))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        // English messages to read, and UTF-8 so that the job keeps the letters of the report's name.
        start.Environment["LC_ALL"] = OperatingSystem.IsMacOS() ? "en_US.UTF-8" : "C.UTF-8";
        start.Environment.Remove("LANGUAGE");
        Process process;
        try { process = Process.Start(start)!; }
        catch (Win32Exception)
        {
            throw new NotPrintedException($"This computer has no print service that RptStudio can use: the command {command} is missing.");
        }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            var written = Task.Run(() =>
            {
                // A command that refuses its arguments closes the pipe before it has read the PDF.
                try
                {
                    using var pipe = process.StandardInput.BaseStream;
                    pipe.Write(input ?? []);
                }
                catch (IOException) { }
            });
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                throw new IOException($"The print service did not answer ({command}). Look in the print queue before you print again.");
            }
            Task.WaitAll(output, error, written);
            return new(process.ExitCode, output.Result, error.Result);
        }
    }
}
