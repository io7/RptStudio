using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RptStudio.VisualStudio;

// One worker per command. Keep its streams, lifetime and limits independent of the editor's JSON types.
internal static class EngineTransport
{
    internal const string PrintJob = "print-job";

    internal static async Task<byte[]> RunAsync(byte[] report, string command, byte[]? request, CancellationToken token = default,
        byte[]? clockOrigins = null)
    {
        // Drawing a print job can take minutes. Its worker takes the job out of the queue when its input closes,
        // and then says how the job ended. Only a worker that does not answer is stopped.
        bool job = command == PrintJob;
        token.ThrowIfCancellationRequested();
        string folder = Path.GetDirectoryName(typeof(EngineTransport).Assembly.Location);
        var start = new ProcessStartInfo(Path.Combine(folder, "Engine", "RptStudio.EditorHost.exe"),
            command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not start the RptStudio report engine.");
        using var timeout = job ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (job) limit.CancelAfter(TimeSpan.FromMinutes(15));
        else timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var stop = job ? limit.Token.Register(() =>
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try { process.StandardInput.Close(); }
            catch (IOException) { }
        }) : default;
        using var registration = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });

        using var output = new MemoryStream();
        var readOutput = ReadBoundedAsync(process.StandardOutput.BaseStream, output, 64 * 1024 * 1024);
        var readError = ReadBoundedErrorAsync(process.StandardError, 64 * 1024);
        var wait = Task.Run(() => process.WaitForExit());
        try
        {
            var input = process.StandardInput.BaseStream;
            await WriteInputAsync(input, report, request, clockOrigins, frameFile: job).ConfigureAwait(false);
            if (!job) input.Close();
        }
        catch (ObjectDisposedException) when (limit.IsCancellationRequested) { }
        catch (IOException)
        {
            // An engine that rejects its input can close the pipe before the last write.
            await wait.ConfigureAwait(false);
            if (process.ExitCode == 0 && !(job && limit.IsCancellationRequested)) throw;
        }
        await Task.WhenAll(wait, readOutput, readError).ConfigureAwait(false);
        if (!job) token.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new IOException(job
            ? "The print job took too long and was stopped. Look in the print queue before you print again." : "The report engine timed out.");
        if (await readOutput.ConfigureAwait(false)) throw new InvalidDataException("The report engine output exceeded 64 MiB.");
        if (process.ExitCode != 0)
        {
            string detail = (await readError.ConfigureAwait(false)).Trim();
            throw new InvalidDataException(detail.Length > 0 ? detail : "The report engine could not process this file. Check that the x64 .NET 10 runtime is installed.");
        }
        return output.ToArray();
    }

    // EditorProtocol reads a length for each present frame, then takes the remaining bytes as the file.
    // An empty frame still writes its length. A missing frame writes nothing.
    // A print job frames the file too, because its input stays open.
    internal static async Task WriteInputAsync(Stream input, byte[] report, byte[]? request, byte[]? clockOrigins, bool frameFile = false)
    {
        if (request != null) await WriteFrameAsync(input, request).ConfigureAwait(false);
        if (clockOrigins != null) await WriteFrameAsync(input, clockOrigins).ConfigureAwait(false);
        if (frameFile)
        {
            await WriteFrameAsync(input, report).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }
        else await input.WriteAsync(report, 0, report.Length).ConfigureAwait(false);
    }

    private static async Task WriteFrameAsync(Stream input, byte[] frame)
    {
        byte[] prefix = BitConverter.GetBytes(frame.Length);
        await input.WriteAsync(prefix, 0, prefix.Length).ConfigureAwait(false);
        await input.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
    }

    // Keep draining both pipes past the limits so the worker can finish writing and exit.
    internal static async Task<bool> ReadBoundedAsync(Stream source, MemoryStream destination, int limit)
    {
        byte[] buffer = new byte[65536];
        int total = 0;
        bool overflow = false;
        int read;
        while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            if (overflow) continue;
            if (total + read > limit) { overflow = true; continue; }
            await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            total += read;
        }
        return overflow;
    }

    internal static async Task<string> ReadBoundedErrorAsync(StreamReader reader, int limit)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            if (sb.Length >= limit) continue;
            int keep = Math.Min(read, limit - sb.Length);
            sb.Append(buffer, 0, keep);
        }
        return sb.ToString();
    }
}
