using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RptStudio.EditorHost;

// The Windows print spooler. Each page is drawn at the printer's own resolution, from the renderer that the preview uses.
[SupportedOSPlatform("windows")]
internal sealed class WindowsQueue(TimeSpan? watch = null) : IPrintQueue
{
    private const int ErrorCancelled = 1223, ErrorInvalidParameter = 87, ErrorInsufficientBuffer = 122;
    private const int JobDeleting = 4, JobDeleted = 0x100;
    private readonly TimeSpan watch = watch ?? TimeSpan.FromSeconds(30);
    private volatile bool starting;

    public PrintQueues List()
    {
        const int local = 2, connections = 4;
        if (EnumPrinters(local | connections, null, 4, 0, 0, out int size, out _)) return new([], null);
        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer) throw Failure("The list of printers could not be read");
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!EnumPrinters(local | connections, null, 4, buffer, size, out _, out int count)) throw Failure("The list of printers could not be read");
            // PRINTER_INFO_4 is two string pointers and a flag word.
            int step = 3 * nint.Size;
            var names = Enumerable.Range(0, count).Select(i => (Name: Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * step))!,
                    Local: (Marshal.ReadInt32(buffer, i * step + 2 * nint.Size) & 0x40) != 0))
                .Where(p => !p.Local || !AsksForAFile(p.Name)).Select(p => p.Name)
                .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            var name = new char[512];
            int length = name.Length;
            string? standard = GetDefaultPrinter(name, ref length) ? new string(name, 0, length - 1) : null;
            return new(names, names.FirstOrDefault(n => n == standard));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Microsoft Print to PDF and its like ask for a file name in a window that opens behind VS Code. Save PDF… does their work.
    private static bool AsksForAFile(string name)
    {
        if (!OpenPrinter(name, out nint printer, 0)) return false;
        try { return Info(printer, 5, buffer => Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, nint.Size))) == "PORTPROMPT:"; }
        finally { ClosePrinter(printer); }
    }

    public async Task<PrintOutcome> PrintAsync(PrintJob job, byte[] pdf, CancellationToken stop)
    {
        var printing = Task.Run(() => Print(job, pdf, stop));
        await Task.WhenAny(printing, Task.Delay(Timeout.Infinite, stop));
        // A printer that asks for a file name waits in StartDoc, before there is a job. Its window belongs to the editor's window,
        // which stays disabled until this one is closed. Ending the process instead would leave the editor locked.
        // The editor waits 90 seconds for an answer.
        var clock = Stopwatch.StartNew();
        while (!printing.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (starting) ForOwnWindows(Close);
            await Task.Delay(100);
        }
        if (!starting || printing.IsCompleted) return await printing;
        // The window does not answer and disappears with this process. Windows does not enable its owner then.
        ForOwnWindows(EnableOwner);
        return PrintOutcome.NothingSent;
        static void Close(nint window) { if (IsWindowVisible(window)) PostMessage(window, 0x10, 0, 0); } // WM_CLOSE, which is Cancel in a dialog
        static void EnableOwner(nint window)
        {
            nint owner = GetWindow(window, 4); // GW_OWNER
            // A call to a window of this process would wait for the thread that hangs.
            if (owner != 0 && !IsOwn(owner)) EnableWindow(owner, true);
        }
    }

    private static void ForOwnWindows(Action<nint> action) => EnumWindows((window, _) =>
    {
        if (IsOwn(window)) action(window);
        return true;
    }, 0);
    private static bool IsOwn(nint window)
    {
        GetWindowThreadProcessId(window, out int process);
        return process == Environment.ProcessId;
    }

    private PrintOutcome Print(PrintJob job, byte[] pdf, CancellationToken stop)
    {
        using var pages = new PrintPages(pdf, job);
        if (!OpenPrinter(job.Printer, out nint printer, 0)) throw Failure($"The printer {job.Printer} cannot be reached");
        nint device = 0;
        try
        {
            var (mode, order) = Prepare(printer, job, pages);
            device = CreateDC("WINSPOOL", job.Printer, null, mode);
            if (device == 0) throw Failure($"The printer {job.Printer} cannot be reached");
            var sheet = new Sheet(Caps(88), Caps(90), Caps(8), Caps(10), Caps(112), Caps(113)); // LOGPIXELS, HORZRES, VERTRES, PHYSICALOFFSET
            if (sheet.DpiX <= 0 || sheet.DpiY <= 0 || sheet.Width <= 0 || sheet.Height <= 0)
                throw new NotPrintedException($"The printer {job.Printer} does not say how large its paper is.");
            string note = "";
            if (!job.FitToPage)
            {
                // The driver can refuse the paper without an error. Its own answer decides.
                double width = Caps(110) * 72.0 / sheet.DpiX, height = Caps(111) * 72.0 / sheet.DpiY; // PHYSICALWIDTH, PHYSICALHEIGHT
                var offered = Paper.Of(width, height);
                if (width > height != pages.Landscape && Math.Abs(width - height) > 1 || !offered.Matches(pages.Paper.ShortSide, pages.Paper.LongSide))
                    throw new NotPrintedException($"The printer {job.Printer} does not offer {pages.Paper} paper, which the report uses. It would use {offered}. " +
                        "Choose Fit to page or another printer.");
                double left = sheet.OffsetX * 72.0 / sheet.DpiX, top = sheet.OffsetY * 72.0 / sheet.DpiY;
                if (pages.FirstPageOutside(left, top, left + sheet.Width * 72.0 / sheet.DpiX, top + sheet.Height * 72.0 / sheet.DpiY) is int cut)
                    note = $" Page {cut} has marks closer to the paper's edge than this printer can print. They are missing on paper: choose Fit to page to get them.";
            }
            if (stop.IsCancellationRequested) return PrintOutcome.NothingSent;

            var document = new DocInfo { Size = Marshal.SizeOf<DocInfo>(), Name = job.Title };
            starting = true;
            int id = StartDoc(device, in document), refused = Marshal.GetLastPInvokeError();
            starting = false;
            if (id <= 0)
            {
                // Cancel in the window for the file name ends the job.
                if (refused == ErrorCancelled) return PrintOutcome.NothingSent;
                throw Failure($"The printer {job.Printer} did not accept the job", refused);
            }
            using var changes = new JobChanges(printer, id);
            try
            {
                foreach (int number in order)
                {
                    if (stop.IsCancellationRequested) return Abort(device, printer, id);
                    Check(StartPage(device));
                    if (number > 0) DrawPage(device, sheet, pages, number, job.FitToPage);
                    Check(EndPage(device));
                }
                // The last moment at which nothing of the job has to leave the queue.
                if (stop.IsCancellationRequested) return Abort(device, printer, id);
                changes.Start();
                Check(EndDoc(device));
            }
            catch (Win32Exception error)
            {
                bool removed;
                try { removed = Job(printer, id) is not { } listed || (listed.Status & (JobDeleting | JobDeleted)) != 0; }
                finally { AbortDoc(device); }
                return removed ? RemovedByOthers(id, job) : new("problem", $"Printing on {job.Printer} stopped before the whole report was sent: {Reason(error.NativeErrorCode)} Look at the printer for pages that came out.");
            }
            catch
            {
                AbortDoc(device);
                throw;
            }
            return Watch(printer, id, changes, job, pages, note, stop);
        }
        finally
        {
            if (device != 0) DeleteDC(device);
            ClosePrinter(printer);
        }
        int Caps(int index) => GetDeviceCaps(device, index);
        static void Check(int result) { if (result <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError()); }
    }

    private static PrintOutcome Removed() => new("cancelled",
        "Printing was cancelled. The job was removed from the print queue. Pages that had already reached the printer can still come out.");
    private static PrintOutcome Abort(nint device, nint printer, int id)
    {
        if (AbortDoc(device) > 0) return Removed();
        int refused = Marshal.GetLastPInvokeError();
        if (Job(printer, id) is not { } still || (still.Status & (JobDeleting | JobDeleted)) != 0) return Removed();
        return NotCancelled(id, refused);
    }
    private static PrintOutcome NotCancelled(int id, int error) => new("problem", $"Job {id} could not be cancelled and can still print: {Reason(error)}");
    private static PrintOutcome RemovedByOthers(int id, PrintJob job) => new("cancelled",
        $"Job {id} was removed from the print queue of {job.Printer} before it was finished. The report is not printed, or only a part of it.");
    private static NotPrintedException Failure(string what, int? error = null) => new($"{what}: {Reason(error ?? Marshal.GetLastPInvokeError())}");
    private static string Reason(int error) =>
        error == 0 ? "Windows gives no reason." : new Win32Exception(error).Message.TrimEnd().TrimEnd('.') + ".";

    private static void DrawPage(nint device, Sheet sheet, PrintPages pages, int number, bool fit)
    {
        using var picture = pages.Picture(number);
        var (width, height) = pages.Size(number);
        SetStretchBltMode(device, 3); // COLORONCOLOR
        sheet.Draw(picture, width, height, fit, (strip, top, rows) =>
        {
            // BITMAPINFOHEADER. A negative height says that the first row is the top one.
            var header = new BitmapHeader { Size = 40, Width = strip.Width, Height = -strip.Height, Planes = 1, BitCount = 32 };
            if (StretchDIBits(device, 0, top, sheet.Width, rows, 0, 0, strip.Width, strip.Height, strip.GetPixels(), in header, 0, 0x00CC0020) <= 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        });
    }

    // The printer's settings for this job, and the pages in the order they are sent. 0 is an empty side.
    private static (byte[] Mode, int[] Order) Prepare(nint printer, PrintJob job, PrintPages pages)
    {
        // The driver makes the copies when it can also keep their page order. Otherwise the job holds every copy.
        bool byDriver = job.Copies == 1 || DeviceCapabilities(job.Printer, null, 18, 0, 0) >= job.Copies &&
            (!job.Collate || DeviceCapabilities(job.Printer, null, 22, 0, 0) == 1); // DC_COPIES, DC_COLLATE
        var mode = Mode(printer, job.Printer, job.Settings);
        Set(mode, job, pages, byDriver ? job.Copies : 1);
        mode = Mode(printer, job.Printer, mode);
        // The driver can correct or drop a number that it said it could make, for example for this paper.
        if (byDriver && (DriverCopies(mode) != job.Copies || job.Copies > 1 && pages.Numbers.Length > 1 && Collates(mode) != job.Collate))
        {
            byDriver = false;
            Set(mode, job, pages, 1);
            mode = Mode(printer, job.Printer, mode);
        }
        if (byDriver) return (mode, pages.Numbers);
        if (DriverCopies(mode) > 1)
            throw new NotPrintedException($"The printer {job.Printer} sets the number of copies to {DriverCopies(mode)} itself. Change that in the printer's settings, or choose another printer.");
        bool twoSided = Has(mode, 0x1000) && Field(mode, 94) is 2 or 3;
        return (mode, PrintPages.Order(pages.Numbers, job.Copies, job.Collate, twoSided));
    }

    // A value in the settings counts only when its flag is set: DM_COPIES, DM_COLLATE, DM_DUPLEX.
    private static bool Has(byte[] mode, int field) => (BinaryPrimitives.ReadInt32LittleEndian(mode.AsSpan(72)) & field) != 0;
    private static int DriverCopies(byte[] mode) => Has(mode, 0x100) ? Field(mode, 86) : 1;
    private static bool Collates(byte[] mode) => Has(mode, 0x8000) && Field(mode, 100) == 1;
    private static short Field(byte[] mode, int offset) => BinaryPrimitives.ReadInt16LittleEndian(mode.AsSpan(offset));

    // Sets orientation, paper and copies in the printer's settings.
    private static void Set(byte[] mode, PrintJob job, PrintPages pages, int driverCopies)
    {
        const int orientation = 1, paperSize = 2, paperLength = 4, paperWidth = 8, scale = 0x10, copies = 0x100, collate = 0x8000, formName = 0x10000;
        int fields = BinaryPrimitives.ReadInt32LittleEndian(mode.AsSpan(72));
        void Set(int offset, int value) => BinaryPrimitives.WriteInt16LittleEndian(mode.AsSpan(offset), (short)value);
        Set(76, pages.Landscape ? 2 : 1);
        fields |= orientation;
        // Actual size also overrides a percentage in the printer's settings.
        if ((fields & scale) != 0) Set(84, 100);
        if (!job.FitToPage)
        {
            fields &= ~(paperSize | paperLength | paperWidth | formName);
            if (PaperCode(job.Printer, pages.Paper) is short code)
            {
                Set(78, code);
                fields |= paperSize;
            }
            else
            {
                Set(78, 256); // DMPAPER_USER, with the size in tenths of a millimetre
                Set(80, (int)Math.Round(pages.Paper.LongSide * 10));
                Set(82, (int)Math.Round(pages.Paper.ShortSide * 10));
                fields |= paperSize | paperLength | paperWidth;
            }
        }
        Set(86, driverCopies);
        Set(100, driverCopies > 1 && job.Collate ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(mode.AsSpan(72), fields | copies | collate);
    }

    // The printer's own number for a paper of this size, measured in tenths of a millimetre.
    private static short? PaperCode(string printer, Paper paper)
    {
        const short papers = 2, paperSizes = 3; // DC_PAPERS, DC_PAPERSIZE
        int count = DeviceCapabilities(printer, null, papers, 0, 0);
        if (count <= 0 || DeviceCapabilities(printer, null, paperSizes, 0, 0) != count) return null;
        var codes = new short[count];
        var sizes = new int[count * 2];
        DeviceCapabilities(printer, null, papers, codes, 0);
        DeviceCapabilities(printer, null, paperSizes, sizes, 0);
        // A paper that is wider than tall would turn the page again.
        for (int i = 0; i < count; i++)
            if (paper.Matches(sizes[2 * i] / 10.0, sizes[2 * i + 1] / 10.0)) return codes[i];
        return null;
    }

    // A DEVMODE is the printer's settings. The driver completes and corrects the one it is given.
    private static byte[] Mode(nint printer, string name, byte[]? input)
    {
        int size = DocumentProperties(0, printer, name, null, null, 0);
        if (size < 104) throw Failure($"The settings of {name} could not be read");
        // Offsets 68 and 70 hold the length of the public part and of the driver's own part.
        if (input != null && (input.Length < 104 || BitConverter.ToUInt16(input, 68) + BitConverter.ToUInt16(input, 70) > input.Length)) input = null;
        var mode = new byte[Math.Max(size, input?.Length ?? 0)];
        if (DocumentProperties(0, printer, name, mode, input, input == null ? 2 : 2 | 8) < 0) // DM_OUT_BUFFER, DM_IN_BUFFER
            throw Failure($"The settings of {name} could not be read");
        return mode;
    }

    private PrintOutcome Watch(nint printer, int id, JobChanges changes, PrintJob job, PrintPages pages, string note, CancellationToken stop)
    {
        const int printed = 0x80, complete = 0x1000, ended = printed | complete | JobDeleting | JobDeleted;
        var moment = TimeSpan.FromSeconds(1);
        TimeSpan? gone = null;
        var printerState = new PrinterState();
        int last = 0;
        string sent = $"Sent to {job.Printer}: {pages.Summary}.";
        for (var clock = Stopwatch.StartNew(); ; changes.Wait(50))
        {
            // A finished job leaves the queue at once. Its last status then comes from the notifications alone.
            var listed = Job(printer, id);
            int status = (listed?.Status ?? 0) | changes.Read() | last;
            if ((status & printed) != 0)
                return new("completed", $"Printed on {job.Printer}: {pages.Summary}. The print queue reports job {id} as printed.{note}");
            if ((status & complete) != 0)
                return new("left", $"{sent} The print queue has sent job {id} to the printer. Check the pages there.{note}");
            if ((status & (JobDeleting | JobDeleted)) != 0) return RemovedByOthers(id, job);
            if (listed is not { } current)
            {
                // The last notification can arrive after the job has left.
                gone ??= clock.Elapsed;
                if (clock.Elapsed - gone < moment) continue;
                return new("left", $"{sent} Job {id} has left the print queue, and Windows does not say how it ended. Check the pages at the printer.{note}");
            }
            if (stop.IsCancellationRequested)
            {
                if (SetJob(printer, id, 0, 0, 5)) return Removed(); // JOB_CONTROL_DELETE
                int refused = Marshal.GetLastPInvokeError();
                // The job can end while the user reaches for the button.
                var still = Job(printer, id);
                last = (still?.Status ?? 0) & ended;
                if (still == null || last != 0) continue;
                return NotCancelled(id, refused);
            }
            string? trouble = printerState.Trouble(current.Status, current.Position, Info(printer, 6, buffer => Marshal.ReadInt32(buffer)), // PRINTER_INFO_6
                (Info(printer, 5, buffer => Marshal.ReadInt32(buffer, 2 * nint.Size)) & 0x400) != 0, clock.Elapsed); // PRINTER_ATTRIBUTE_WORK_OFFLINE
            if (trouble != null)
                return new("problem", $"Not printed: {job.Printer} {trouble}. Job {id} waits in the print queue and prints when the problem is solved, unless you delete it there.");
            if (clock.Elapsed >= watch)
                return new("waiting", $"{sent} Job {id} is still in the print queue and has not finished.{note}");
        }
    }

    // The states that the spooler reports for one job, also when the job has left the queue.
    private sealed class JobChanges(nint printer, int id) : IDisposable
    {
        private const short JobType = 1, StatusField = 10;
        private nint handle;
        private int states;

        internal void Start()
        {
            nint field = Marshal.AllocHGlobal(sizeof(short));
            try
            {
                Marshal.WriteInt16(field, StatusField);
                nint types = Marshal.AllocHGlobal(Marshal.SizeOf<NotifyType>());
                try
                {
                    Marshal.StructureToPtr(new NotifyType { Type = JobType, Count = 1, Fields = field }, types, false);
                    var options = new NotifyOptions { Version = 2, Count = 1, Types = types };
                    handle = FindFirstPrinterChangeNotification(printer, 0, 0, in options);
                }
                finally { Marshal.FreeHGlobal(types); }
            }
            finally { Marshal.FreeHGlobal(field); }
            // Some print servers send no notifications. The queue itself is then the only source.
            if (handle == -1) handle = 0;
        }

        internal void Wait(int milliseconds)
        {
            if (handle == 0 || WaitForSingleObject(handle, milliseconds) == -1) Thread.Sleep(milliseconds);
        }

        internal int Read()
        {
            while (handle != 0 && WaitForSingleObject(handle, 0) == 0)
            {
                if (!FindNextPrinterChangeNotification(handle, out _, 0, out nint info))
                {
                    Dispose();
                    break;
                }
                if (info == 0) continue;
                try
                {
                    // PRINTER_NOTIFY_INFO is a version, flags and a count, then one entry for each change.
                    int count = Marshal.ReadInt32(info, 8), step = Marshal.SizeOf<NotifyData>();
                    for (int i = 0; i < count; i++)
                    {
                        var change = Marshal.PtrToStructure<NotifyData>(info + (nint.Size == 8 ? 16 : 12) + i * step);
                        if (change.Type == JobType && change.Field == StatusField && change.Id == id) states |= change.Value;
                    }
                }
                finally { FreePrinterNotifyInfo(info); }
            }
            return states;
        }

        public void Dispose()
        {
            if (handle != 0) FindClosePrinterChangeNotification(handle);
            handle = 0;
        }
    }

    private static T? Info<T>(nint printer, int level, Func<nint, T> read)
    {
        GetPrinter(printer, level, 0, 0, out int size);
        if (size == 0) return default;
        nint buffer = Marshal.AllocHGlobal(size += 256);
        try { return GetPrinter(printer, level, buffer, size, out _) ? read(buffer) : default; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Null when the queue no longer has the job. Every other failure is an error, because the job can still print.
    private static JobInfo? Job(nint printer, int id)
    {
        for (int size = 0; ;)
        {
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetJob(printer, id, 1, buffer, size, out int needed)) return Marshal.PtrToStructure<JobInfo>(buffer);
                int error = Marshal.GetLastPInvokeError();
                if (error == ErrorInvalidParameter) return null;
                if (error != ErrorInsufficientBuffer || needed <= size)
                    throw new IOException($"The print queue stopped answering: {Reason(error)} Look there for job {id} before you print again.");
                size = needed + 1024; // The text of the job can grow between two calls.
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo
    {
        public int Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        public nint Output, DataType;
        public int Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobInfo
    {
        public int Id;
        public nint Printer, Machine, User, Document, DataType, StatusText;
        public int Status, Priority, Position, TotalPages, PagesPrinted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyOptions { public int Version, Flags, Count; public nint Types; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyType { public short Type, Reserved0; public int Reserved1, Reserved2, Count; public nint Fields; }

    // The value of a status is the first of two numbers. Other fields hold a length and a pointer there.
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyData { public short Type, Field; public int Reserved, Id; public nint First, Second; public readonly int Value => unchecked((int)First); }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, DotsX, DotsY, ColorsUsed, ColorsImportant;
    }

    private delegate bool WindowCallback(nint window, nint state);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, nint state);
    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, int relation);
    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint window, bool enable);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, int message, nint first, nint second);
    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrinters(int flags, string? name, int level, nint buffer, int size, out int needed, out int count);
    [DllImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDefaultPrinter([Out] char[] name, ref int length);
    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string name, out nint printer, nint defaults);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(nint printer);
    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", SetLastError = true)]
    private static extern bool GetPrinter(nint printer, int level, nint buffer, int size, out int needed);
    [DllImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true)]
    private static extern bool GetJob(nint printer, int id, int level, nint buffer, int size, out int needed);
    [DllImport("winspool.drv", EntryPoint = "SetJobW", SetLastError = true)]
    private static extern bool SetJob(nint printer, int id, int level, nint job, int command);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern nint FindFirstPrinterChangeNotification(nint printer, int changes, int options, in NotifyOptions fields);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool FindNextPrinterChangeNotification(nint change, out int reason, nint options, out nint info);
    [DllImport("winspool.drv")]
    private static extern bool FindClosePrinterChangeNotification(nint change);
    [DllImport("winspool.drv")]
    private static extern bool FreePrinterNotifyInfo(nint info);
    [DllImport("kernel32.dll")]
    private static extern int WaitForSingleObject(nint handle, int milliseconds);
    [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DocumentProperties(nint window, nint printer, string name, [Out] byte[]? output, byte[]? input, int mode);
    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeviceCapabilities(string printer, string? port, short capability, nint output, nint mode);
    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeviceCapabilities(string printer, string? port, short capability, [Out] short[] output, nint mode);
    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DeviceCapabilities(string printer, string? port, short capability, [Out] int[] output, nint mode);
    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDC(string driver, string printer, string? port, byte[] mode);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint device);
    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(nint device, int index);
    [DllImport("gdi32.dll", EntryPoint = "StartDocW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDoc(nint device, in DocInfo document);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int EndDoc(nint device);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int AbortDoc(nint device);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int StartPage(nint device);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int EndPage(nint device);
    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint device, int mode);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int StretchDIBits(nint device, int left, int top, int width, int height, int sourceLeft, int sourceTop,
        int sourceWidth, int sourceHeight, nint pixels, in BitmapHeader header, int colors, int operation);
}

// Says why a waiting job does not print, from the status flags of the job and its printer.
internal sealed class PrinterState
{
    private static readonly (int Mask, string Text)[] Job =
        [(0x40, "is out of paper"), (0x20, "is offline"), (0x400, "needs attention"), (0x202, "reports an error"), (0x1, "has paused the job")];
    // These stop every job. The others can concern a tray or a toner that this job does not use.
    private static readonly (int Mask, string Text)[] Stopped = [(0x1080, "is offline"), (0x1, "is paused")];
    private static readonly (int Mask, string Text)[] Needs = [(0x10, "is out of paper"), (0x8, "has a paper jam"), (0x540842, "needs attention")];
    private const int JobPrinting = 0x10, PrinterActive = 0x1C700; // I/O, busy, printing, processing, initializing and warming up

    private string? seen;
    private TimeSpan since;

    // Now is any clock that starts with the job. A flag on the printer must stay for a while before it counts.
    internal string? Trouble(int job, int position, int printer, bool useOffline, TimeSpan now)
    {
        if (First(Job, job) is { } own) return own;
        // Windows marks an unplugged printer as "use offline" and leaves its status empty.
        string? stopped = useOffline ? "is offline" : First(Stopped, printer);
        string? reason = stopped;
        if (reason == null && position <= 1 && (printer & PrinterActive) == 0) reason = First(Needs, printer);
        if ((job & JobPrinting) != 0) reason = null;
        if (reason != seen) (seen, since) = (reason, now);
        var patience = TimeSpan.FromSeconds(stopped == null ? 5 : 1);
        return now - since >= patience ? reason : null;
    }

    private static string? First((int Mask, string Text)[] flags, int status) => flags.FirstOrDefault(f => (f.Mask & status) != 0).Text;
}
