using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using static RptStudio.VisualStudio.EngineJson;

namespace RptStudio.VisualStudio;

// Keep the user's UTF-8 JSON intact. Only the surrounding options use the host serializer.
internal sealed class PrintRequest
{
    private const int MaxDataBytes = 8 * 1024 * 1024;
    private const int MaxOptionBytes = 250 * 1024;

    private PrintRequest(string command, byte[] payload)
    {
        Command = command;
        Payload = payload;
    }

    internal string Command { get; }
    internal byte[] Payload { get; }

    internal static PrintRequest ForReport(string data, Dictionary<string, PrintInterval[]> ranges,
        string? sqlitePath, bool useSavedRows, SqlServerSelection? sqlServer, string? reportPath = null)
    {
        byte[] json = Encoding.UTF8.GetBytes(data);
        if (json.Length > MaxDataBytes) throw new ArgumentException("Choose up to 8 MiB of preview data.");
        if (sqlServer == null && sqlitePath == null && !useSavedRows && ranges.Count == 0 && reportPath == null)
            return new("print-report", json);
        using var request = new MemoryStream();
        Write(request, "{\"ranges\":");
        var edits = Serialize(ranges);
        if (edits.Length > MaxOptionBytes) throw new ArgumentException("Choose fewer range values.");
        Write(request, edits);
        if (sqlServer != null)
        {
            Write(request, ",\"selection\":");
            Write(request, Serialize(sqlServer));
        }
        else if (sqlitePath != null)
        {
            Write(request, ",\"path\":");
            Write(request, Serialize(sqlitePath));
        }
        if (reportPath != null)
        {
            // The File Path and Name field prints it.
            Write(request, ",\"file\":");
            Write(request, Serialize(reportPath));
        }
        Write(request, ",\"data\":");
        Write(request, json);
        request.WriteByte((byte)'}');
        string command = (sqlServer, useSavedRows, sqlitePath) switch
        {
            (not null, _, _) => "print-sqlserver",
            (_, true, _) => "print-saved",
            (_, _, not null) => "print-sqlite",
            _ => "print-with-ranges"
        };
        return new(command, request.ToArray());
    }

    internal static PrintRequest ForSubreport(string data, PrintSubreportTarget[] path, bool saved)
    {
        var json = Encoding.UTF8.GetBytes(data);
        var route = Serialize(path);
        if (json.Length > MaxDataBytes || route.Length > MaxOptionBytes) throw new ArgumentException("The subreport preview data exceeds the supported size.");
        using var request = new MemoryStream();
        Write(request, "{\"Path\":");
        Write(request, route);
        Write(request, saved ? ",\"SavedSelection\":true,\"Data\":" : ",\"Data\":");
        Write(request, json);
        request.WriteByte((byte)'}');
        return new("print-subreport", request.ToArray());
    }

    private static void Write(Stream target, string text) => Write(target, Encoding.UTF8.GetBytes(text));
    private static void Write(Stream target, byte[] part) => target.Write(part, 0, part.Length);
}
