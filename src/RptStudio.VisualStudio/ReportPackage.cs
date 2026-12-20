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
        menus?.AddCommand(new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(() => NewReportAsync(ReportSource.Blank))
            .FileAndForget("RptStudio/NewReport"), command));
        var fromTable = new CommandID(command.Guid, 0x0101);
        menus?.AddCommand(new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(() => NewReportAsync(ReportSource.Sqlite))
            .FileAndForget("RptStudio/NewReportFromSqlite"), fromTable));
        var sqlServer = new CommandID(command.Guid, 0x0102);
        menus?.AddCommand(new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(() => NewReportAsync(ReportSource.SqlServer))
            .FileAndForget("RptStudio/NewReportFromSqlServer"), sqlServer));
        var upgrade = new CommandID(command.Guid, 0x0103);
        menus?.AddCommand(new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(() => NewReportAsync(ReportSource.Legacy))
            .FileAndForget("RptStudio/UpgradeCopy"), upgrade));
    }

    private enum ReportSource { Blank, Sqlite, SqlServer, Legacy }

    private async Task NewReportAsync(ReportSource kind)
    {
        // Return control to the shell before opening the modal file picker.
        await Task.Yield();
        var service = await GetServiceAsync(typeof(EnvDTE.DTE));
        await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
        string? active = (service as EnvDTE.DTE)?.ActiveDocument?.FullName;
        string title = kind switch
        {
            ReportSource.Sqlite => "Create report from SQLite",
            ReportSource.SqlServer => "Create report from SQL Server",
            ReportSource.Legacy => "Create an editable copy",
            _ => "Create blank report"
        };
        var picker = new SaveFileDialog { Title = title, Filter = "Crystal report (*.rpt)|*.rpt",
            DefaultExt = ".rpt", FileName = "Report.rpt", OverwritePrompt = false };
        if (active != null && Path.IsPathRooted(active)) picker.InitialDirectory = Path.GetDirectoryName(active);
        SqliteCreation? source = null;
        SqlServerSelection? sql = null;
        UpgradeRequest? upgrade = null;
        try
        {
            if (kind == ReportSource.Sqlite)
            {
                var database = new OpenFileDialog
                {
                    Title = "Choose a SQLite database", Filter = "SQLite databases|*.sqlite;*.sqlite3;*.db",
                    InitialDirectory = picker.InitialDirectory, CheckFileExists = true
                };
                if (database.ShowDialog() != true) return;
                var schema = await EngineClient.InspectSqliteAsync(database.FileName);
                await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                source = TemplateView.ChooseSqliteFields(database.FileName, schema);
                if (source == null) return;
                picker.InitialDirectory = Path.GetDirectoryName(source.Database);
            }
            else if (kind == ReportSource.SqlServer)
            {
                sql = TemplateView.ChooseSqlServer(null, DisposalToken);
                if (sql == null) return;
            }
            else if (kind == ReportSource.Legacy)
            {
                var input = new OpenFileDialog
                {
                    Title = "Choose a Crystal Reports 8.5 report", Filter = picker.Filter,
                    InitialDirectory = picker.InitialDirectory, CheckFileExists = true
                };
                if (input.ShowDialog() != true) return;
                var review = await EngineClient.ReviewUpgradeAsync(input.FileName);
                await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                if (!TemplateView.ConfirmUpgrade(input.SafeFileName, review)) return;
                upgrade = new UpgradeRequest
                {
                    Source = input.FileName, Revision = review.Revision, AcceptLosses = review.HasLosses
                };
                picker.InitialDirectory = Path.GetDirectoryName(input.FileName);
                picker.FileName = Path.GetFileNameWithoutExtension(input.FileName) + "-upgraded.rpt";
            }
            if (picker.ShowDialog() != true) return;
            if (upgrade != null)
            {
                upgrade.Target = picker.FileName;
                await EngineClient.CreateUpgradedCopyAsync(upgrade);
            }
            else if (sql != null) await EngineClient.CreateSqlServerReportAsync(sql, picker.FileName);
            else if (source == null) await EngineClient.CreateBlankAsync(picker.FileName);
            else
            {
                source.Target = picker.FileName;
                await EngineClient.CreateSqliteReportAsync(source);
            }
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            VsShellUtilities.OpenDocumentWithSpecificEditor(this, picker.FileName, typeof(ReportEditorFactory).GUID,
                VSConstants.LOGVIEWID_Designer);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or ArgumentException or
            UnauthorizedAccessException or COMException or System.ComponentModel.Win32Exception)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            VsShellUtilities.ShowMessageBox(this, ex.Message, title,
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
