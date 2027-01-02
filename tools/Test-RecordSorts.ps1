# Detail sorts in the Visual Studio designer, and the hand-over to VS Code and back.
# Load Test-InsertGroup.ps1 first. It has Select-GroupChoice.
function Wait-SortField([int]$index, [string]$field) {
    Wait-For {
        (Editor-Control "RptStudioRecordSort$index").Current.Name.Contains($field)
    } "sort $index on $field" | Out-Null
}
function Select-SortField([int]$index) {
    $node = Editor-Control "RptStudioRecordSort$index"
    $node.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $node.SetFocus()
}

function Test-RecordSorts([string]$template) {
    $file = Join-Path $temp 'Detail order.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    Select-GroupChoice 'RptStudioNewSortField' 'customer.account_code'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 0 'customer.account_code'
    Select-GroupChoice 'RptStudioNewSortField' 'customer.name'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 1 'customer.name'
    Select-SortField 1
    (Editor-Control 'RptStudioRecordSortDescending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-SortField 1 'Descending'
    Invoke-EditorButton 'RptStudioRecordSortUp'
    Wait-SortField 0 'customer.name'
    $ide.ExecuteCommand('Edit.Undo')
    Wait-SortField 0 'customer.account_code'
    $ide.ExecuteCommand('Edit.Redo')
    Wait-SortField 0 'customer.name'
    Save-EditedReport $file
    Close-Report $file
    $keys = (Read-Report $file).RecordSorts.Keys
    if (($keys.Field -join ',') -cne 'customer.name,customer.account_code' -or ($keys.Direction -join ',') -cne 'Descending,Ascending') {
        throw 'A sorted field lost its position or direction.'
    }
    Open-Report $file -Designer
    Wait-SortField 0 'customer.name'
    Select-SortField 0
    Invoke-EditorButton 'RptStudioRecordSortRemove'
    Wait-SortField 0 'customer.account_code'
    Save-EditedReport $file
    Close-Report $file
    $remaining = (Read-Report $file).RecordSorts.Keys
    if ($remaining.Count -ne 1 -or $remaining[0].Field -cne 'customer.account_code') {
        throw 'Removing the first sort changed the wrong field.'
    }
    Write-Host 'Added, reordered, undid, reopened and removed database sorts in Visual Studio.'
}

# Visual Studio sorts the details by account code and then by name, descending. VS Code moves the name first.
# Visual Studio reopens that report. Each editor prints the same five invented customers after its own save.
# test/record-sort-handoff.cjs has the rows. The reports and PDFs stay in $folder.
function Test-RecordSortHandoff([string]$template, [string]$folder) {
    $null = New-Item -ItemType Directory -Force -Path $folder
    $folder = (Resolve-Path -LiteralPath $folder).Path
    $fromVs = Join-Path $temp 'Sorted in Visual Studio.rpt'
    $fromCode = Join-Path $temp 'Sorted in VS Code.rpt'

    function Invoke-SortHandoff([string]$mode) {
        Push-Location (Join-Path $root 'src/RptStudio.VSCode')
        try {
            & node 'test/record-sort-handoff.cjs' $mode $folder
            if ($LASTEXITCODE -ne 0) { throw "The VS Code detail sort step '$mode' failed with exit code $LASTEXITCODE." }
        } finally { Pop-Location }
    }
    function Assert-SortKeys([string]$path, [string]$expected) {
        $stored = @((Read-Report $path).RecordSorts.Keys | ForEach-Object { $_.Field + ' ' + $_.Direction }) -join ', '
        if ($stored -cne $expected) { throw "Expected the detail sorts '$expected', found '$stored'." }
    }
    # The tier is a different letter in each row, after the name and the account code.
    function Get-PrintedMarks([string]$text) {
        @([regex]::Matches($text, '\b(?:Alder|Birch|Cedar)\s+(?:A01|B02)\s+([A-E])\b') | ForEach-Object { $_.Groups[1].Value }) -join ' '
    }
    # Prints the open report, checks the row order in the preview and the PDF, and returns the page text.
    function Export-SortedRows([string]$path, [string]$expected, [string]$name) {
        $pdf = [IO.Path]::ChangeExtension($path, '.pdf')
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -match '^Page 1 of' } 'sorted print preview' | Out-Null
        Show-PrintPanels
        Set-EditorValue 'RptStudioPrintInput' (Get-Content -LiteralPath (Join-Path $folder 'Rows.json') -Raw)
        Invoke-EditorButton 'RptStudioPrintApply'
        $page = Wait-For {
            $current = Get-EditorValue 'RptStudioPrintText'
            if ((Get-PrintedMarks $current).Length -eq $expected.Length) { $current }
        } 'five printed customers'
        $printed = Get-PrintedMarks $page
        if ($printed -cne $expected) { throw "The details printed in the order '$printed'. Expected '$expected'." }
        $position = (Editor-Control 'RptStudioPrintPosition').Current.Name
        $message = (Editor-Control 'RptStudioPrintMessage').Current.Name
        if ($position -cne 'Page 1 of 1' -or $message) { throw "The sorted report printed '$position' with the message '$message'." }
        Assert-ExportedPages $pdf @{ 1 = $page } {
            param($exported)
            if ($exported.Count -ne 1) { throw 'Expected one sorted page from Visual Studio.' }
        }
        Copy-Item -LiteralPath $pdf -Destination (Join-Path $folder $name) -Force
        Invoke-EditorButton 'RptStudioPrintClose'
        Wait-For { Editor-Control 'RptStudioPrintPreview' } 'designer after printing the sorted report' | Out-Null
        return $page
    }

    Invoke-SortHandoff 'rows'
    Copy-Item -LiteralPath $template -Destination $fromVs
    Open-Report $fromVs -Designer
    Select-GroupChoice 'RptStudioNewSortField' 'customer.account_code'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 0 'customer.account_code'
    Select-GroupChoice 'RptStudioNewSortField' 'customer.name'
    Invoke-EditorButton 'RptStudioAddSort'
    Wait-SortField 1 'customer.name'
    Select-SortField 1
    (Editor-Control 'RptStudioRecordSortDescending').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-SortField 1 'Descending'
    Save-EditedReport $fromVs
    Assert-SortKeys $fromVs 'customer.account_code Ascending, customer.name Descending'
    $firstPage = Export-SortedRows $fromVs 'C E D A B' 'VisualStudio before.pdf'
    Close-Report $fromVs
    Copy-Item -LiteralPath $fromVs -Destination (Join-Path $folder 'FromVisualStudio.rpt') -Force

    Invoke-SortHandoff 'edit'

    Copy-Item -LiteralPath (Join-Path $folder 'FromVSCode.rpt') -Destination $fromCode
    Assert-SortKeys $fromCode 'customer.name Descending, customer.account_code Ascending'
    $hash = (Get-FileHash -LiteralPath $fromCode).Hash
    Open-Report $fromCode -Designer
    Wait-SortField 0 'customer.name'
    Wait-SortField 0 'Descending'
    Wait-SortField 1 'customer.account_code'
    Wait-SortField 1 'Ascending'
    $lastPage = Export-SortedRows $fromCode 'C E A D B' 'VisualStudio after.pdf'
    if ($lastPage -ceq $firstPage) { throw 'The sort that VS Code moved did not change the printed page.' }
    $codePdf = [IO.File]::ReadAllBytes((Join-Path $folder 'VSCode.pdf'))
    $codePage = Invoke-FramedFileReader 'print-page' ([Text.Encoding]::UTF8.GetBytes('1')) $codePdf
    if ($codePage.Count -ne 1) { throw 'Expected one sorted page from VS Code.' }
    if (($codePage.Text -replace "`r`n", "`n") -cne ($lastPage -replace "`r`n", "`n")) {
        throw 'Visual Studio and VS Code print different text for the same sorted report.'
    }
    Wait-For { $ide.ActiveDocument.FullName -eq $fromCode -and $ide.ActiveDocument.Saved } 'unchanged sorted report' | Out-Null
    if ((Get-FileHash -LiteralPath $fromCode).Hash -cne $hash) {
        throw 'Opening and printing the report from VS Code changed it.'
    }
    Close-Report $fromCode
    Write-Host 'Visual Studio added two detail sorts, VS Code reopened and reordered them, and both editors printed the rows in the new order.'
}
