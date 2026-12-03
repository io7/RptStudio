using System;
using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.Win32;
using OleServiceProvider = Microsoft.VisualStudio.OLE.Interop.IServiceProvider;

namespace RptStudio.VisualStudio;

[Guid("42B390AC-042D-4560-AD66-DBEA853084B7")]
[ComVisible(true)]
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideEditorExtension(typeof(ReportEditorFactory), ".rpt", 32, NameResourceID = 101)]
[ProvideEditorLogicalView(typeof(ReportEditorFactory), VSConstants.LOGVIEWID.Designer_string)]
public sealed class ReportPackage : AsyncPackage
{
    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        RegisterEditorFactory(new ReportEditorFactory(this));
        var menus = (IMenuCommandService?)await GetServiceAsync(typeof(IMenuCommandService));
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var command = new CommandID(new Guid("64C181C2-0A31-4845-9EB6-410694D9C55B"), 0x0100);
        menus?.AddCommand(new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(NewReportAsync)
            .FileAndForget("RptStudio/NewReport"), command));
    }

    private async Task NewReportAsync()
    {
        // Return control to the shell before opening the modal file picker.
        await Task.Yield();
        var service = await GetServiceAsync(typeof(EnvDTE.DTE));
        await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
        string? active = (service as EnvDTE.DTE)?.ActiveDocument?.FullName;
        var picker = new SaveFileDialog { Title = "Create blank report", Filter = "Crystal report (*.rpt)|*.rpt",
            DefaultExt = ".rpt", FileName = "Report.rpt", OverwritePrompt = false };
        if (active != null && Path.IsPathRooted(active)) picker.InitialDirectory = Path.GetDirectoryName(active);
        if (picker.ShowDialog() != true) return;
        try
        {
            await EngineClient.CreateBlankAsync(picker.FileName);
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            VsShellUtilities.OpenDocumentWithSpecificEditor(this, picker.FileName, typeof(ReportEditorFactory).GUID,
                VSConstants.LOGVIEWID_Designer);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or ArgumentException or
            UnauthorizedAccessException or COMException or System.ComponentModel.Win32Exception)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            VsShellUtilities.ShowMessageBox(this, ex.Message, "Create blank report",
                OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }
    }
}

[Guid("639D60E9-C86A-49C0-BA57-18A4C6464ADA")]
[ComVisible(true)]
public sealed class ReportEditorFactory : IVsEditorFactory
{
    private readonly IServiceProvider site;
    internal ReportEditorFactory(IServiceProvider site) => this.site = site;
    public int SetSite(OleServiceProvider _) => VSConstants.S_OK;
    public int Close() => VSConstants.S_OK;
    public int MapLogicalView(ref Guid view, out string? physical)
    {
        physical = null;
        return view == VSConstants.LOGVIEWID_Primary || view == VSConstants.LOGVIEWID_Designer
            ? VSConstants.S_OK : VSConstants.E_NOTIMPL;
    }

    public int CreateEditorInstance(uint flags, string path, string physical, IVsHierarchy hierarchy, uint item,
        IntPtr existing, out IntPtr view, out IntPtr data, out string caption, out Guid commandSet, out int windowFlags)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        view = data = IntPtr.Zero;
        caption = "";
        commandSet = typeof(ReportEditorFactory).GUID;
        windowFlags = 0;
        if (existing != IntPtr.Zero) return VSConstants.VS_E_INCOMPATIBLEDOCDATA;
        if ((flags & (VSConstants.CEF_OPENFILE | VSConstants.CEF_SILENT)) == 0) return VSConstants.E_INVALIDARG;
        var pane = new ReportPane(site);
        view = Marshal.GetIUnknownForObject(pane);
        data = Marshal.GetIUnknownForObject(pane);
        return VSConstants.S_OK;
    }
}
