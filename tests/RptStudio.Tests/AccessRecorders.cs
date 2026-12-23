using System.Buffers.Binary;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace RptStudio.Tests;

// The Linux kernel's own record of every open and read of the files in one folder.
[SupportedOSPlatform("linux")]
internal sealed class FileOpens : IDisposable
{
    private const int NonBlocking = 0x800;
    private const uint Access = 0x1, Open = 0x20;
    private readonly int handle;

    internal FileOpens(string folder)
    {
        handle = Init(NonBlocking);
        if (handle < 0 || AddWatch(handle, folder, Access | Open) < 0) throw new IOException("Could not watch " + folder);
    }

    internal string[] Names()
    {
        var names = new List<string>();
        byte[] buffer = new byte[65536];
        for (nint length; (length = Read(handle, buffer, buffer.Length)) > 0;)
            for (int at = 0; at < length;)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(at + 12));
                names.Add(Encoding.UTF8.GetString(buffer.AsSpan(at + 16, size)).TrimEnd('\0'));
                at += 16 + size;
            }
        return names.ToArray();
    }

    public void Dispose() => Close(handle);

    [DllImport("libc", EntryPoint = "inotify_init1")] private static extern int Init(int flags);
    [DllImport("libc", EntryPoint = "inotify_add_watch")] private static extern int AddWatch(int handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mask);
    [DllImport("libc", EntryPoint = "read")] private static extern nint Read(int handle, byte[] buffer, nint count);
    [DllImport("libc", EntryPoint = "close")] private static extern int Close(int handle);
}

// Every name lookup and socket connection that .NET code makes in this process, other tests included.
internal sealed class NetworkEvents : EventListener
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> seen = [];
    internal IReadOnlyCollection<string> Seen => seen;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name is "System.Net.NameResolution" or "System.Net.Sockets") EnableEvents(source, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs written) => seen.Enqueue($"{written.EventSource.Name}/{written.EventName} {string.Join(",", written.Payload ?? new([]))}");
}
