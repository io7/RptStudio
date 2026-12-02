using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using OleServiceProvider = Microsoft.VisualStudio.OLE.Interop.IServiceProvider;

namespace RptStudio.VisualStudio;

[Guid("42B390AC-042D-4560-AD66-DBEA853084B7")]
[ComVisible(true)]
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideEditorExtension(typeof(ReportEditorFactory), ".rpt", 32, NameResourceID = 101)]
[ProvideEditorLogicalView(typeof(ReportEditorFactory), VSConstants.LOGVIEWID.Designer_string)]
public sealed class ReportPackage : AsyncPackage
{
    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        RegisterEditorFactory(new ReportEditorFactory(this));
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
