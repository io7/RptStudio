function Test-OlapGrid([string]$fixture) {
    $file = Join-Path $temp 'Inspect cube.rpt'
    Copy-Item $fixture $file
    function Select-CubeObject([string]$name) {
        $object = (Read-Report $file).Sections.Objects | Where-Object Name -ceq $name
        (Editor-Control ('RptStudioObject' + $object.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    function Inspect-Cube {
        Select-CubeObject 'SalesCube'
        Wait-For {
            $text = (Editor-Control 'RptStudioSelection').Current.Name
            ($text -match 'Sales region') -and ($text -match 'Fiscal year') -and ($text -match 'Quarter') -and
                ($text.Contains('Scenario = [Scenario].[Budget]')) -and ($text -match 'Data cell definitions.*1')
        } 'stored cube dimensions' | Out-Null
        $object = (Read-Report $file).Sections.Objects | Where-Object Name -ceq 'SalesCube'
        if ($object.CanDelete -or $object.CanSetBounds) { throw 'The stored cube should be read-only.' }
        if ((Read-Report $file).Sections.Objects | Where-Object Text -ceq 'Budget only') { throw 'Cube caption exposed as a section control.' }
    }
    Open-Report $file -Designer
    Inspect-Cube
    Select-CubeObject 'Footnote'
    Set-EditorValue 'RptStudioLabelText' 'Reviewed beside the cube'
    Wait-For { !$ide.ActiveDocument.Saved } 'edited cube neighbor' | Out-Null
    $ide.ExecuteCommand('File.SaveSelectedItems')
    Wait-For { $ide.ActiveDocument.Saved } 'saved cube report' | Out-Null
    Close-Report $file
    Open-Report $file -Designer
    Select-CubeObject 'Footnote'
    Wait-For { (Editor-Control 'RptStudioLabelText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ceq 'Reviewed beside the cube' } 'reopened heading' | Out-Null
    Inspect-Cube
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -match 'OLAP grid' } 'unavailable cube print status' | Out-Null
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    Write-Host 'Installed Visual Studio inspected the cube dimensions, saved a neighboring heading and reopened the grid.'
}
