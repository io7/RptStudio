from pathlib import Path
import sys

repo = Path(sys.argv[1])
canvas = repo / "tools/Test-Canvas.ps1"
visual = repo / "tools/Test-VisualStudio.ps1"
pane = repo / "src/RptStudio.VisualStudio/ReportPane.cs"

def change(body, first, second):
    if body.count(first) != 1:
        raise ValueError(first)
    return body.replace(first, second)

code = pane.read_text()
marker = "    private void NotifyDirty(bool dirty)"
trace = '''    private void TraceClose(string entry)
    {
        if (!string.Equals(Path.GetFileName(moniker), "Canvas.rpt", StringComparison.OrdinalIgnoreCase)) return;
        string path = Path.Combine(Path.GetTempPath(), "RptStudio-Owned-Close.log");
        File.AppendAllText(path, DateTime.UtcNow.ToString("O") + " " + entry + " dirty=" + HasChanges
            + " cookie=" + cookie + " changes=" + surface.Changes().Count + " pending="
            + string.Join("|", surface.Changes().Labels.Values) + Environment.NewLine);
    }

'''
code = change(code, marker, trace + marker)
code = change(code, "        if (cookie == 0) return;", '        TraceClose("NotifyDirty " + dirty);\n        if (cookie == 0) return;')
code = change(code, "        // Saving while Edit Text", '        TraceClose("IPersistFileFormat.Save " + name + " " + remember);\n        // Saving while Edit Text')
code = change(code, "        newName = null;", '        TraceClose("SaveDocData " + flags);\n        newName = null;')
code = change(code, "            switch ((tagVSQuerySaveResult)result)", '            TraceClose("QuerySaveFile " + (tagVSQuerySaveResult)result);\n            switch ((tagVSQuerySaveResult)result)')
code = change(code, "public int IsDocDataDirty(out int dirty) { dirty =", 'public int IsDocDataDirty(out int dirty) { TraceClose("IsDocDataDirty"); dirty =')
code = change(code, "int IVsPersistDocData.Close() { cookie", 'int IVsPersistDocData.Close() { TraceClose("IVsPersistDocData.Close"); cookie')
pane.write_text(code)
code = visual.read_text()
start = code.index('    . "$PSScriptRoot/Test-PrintPreview.ps1"')
end = code.index('\n} catch {\n    Write-Host "Smoke test failed at line', start)
code = code[:start] + '    . "$PSScriptRoot/Test-Canvas.ps1"\n    Test-CanvasAuthoring $canvasFile\n' + code[end:]
visual.write_text(code)
code = canvas.read_text()
start = code.index("        $null = $document.Close(1)")
end = code.index("        if (!$ide.ActiveDocument.Saved) { throw 'The reopened report is dirty.' }", start)
replacement = '''        $last = (Read-Report $path).Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text
        Write-Host "BEFORE-CLOSE mode=$env:RPT_CLOSE_MODE ide=$($ide.Version) suppressed=$($ide.SuppressUI) saved=$($document.Saved) name=$($names.Text) box=$($box.Current.Value) sidebar=$(LabelText) disk=$($last.Text) hash=$((Get-FileHash $path).Hash)"
        if ($env:RPT_CLOSE_MODE -eq 'visible') { $ide.SuppressUI = $false }
        $null = $document.Close(1)
        Wait-For { -not @($ide.Documents | Where-Object { $_.FullName -eq $path }) } 'close the report with Save' | Out-Null
        $after = (Read-Report $path).Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text
        Write-Host "AFTER-CLOSE disk=$($after.Text) name=$($after.Name) hash=$((Get-FileHash $path).Hash)"
        Open-Report $path -Designer
        $layout = Read-Report $path
        $reopened = @($layout.Sections[$bandIndex].Objects | Where-Object Name -ceq $names.Text)
        Write-Host "REOPENED count=$($reopened.Count) name=$($reopened[0].Name) expected=$($names.Text) disk=$($reopened[0].Text) saved=$($ide.ActiveDocument.Saved) path=$($ide.ActiveDocument.FullName)"
        if ($reopened.Count -ne 1 -or $reopened[0].Text -cne 'Closed while editing') { throw 'Close with Save did not write the caption typed in the open box.' }
        return
'''
canvas.write_text(code[:start]+replacement+code[end:])
