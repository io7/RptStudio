# The parent invoice and its child report each have a label called SharedNote. Visual Studio changes
# the parent's font, VS Code changes the child's caption and Visual Studio opens the result. Each edit
# must stay in its own report. The reports and PDFs stay in $folder for a check with another reader.
function Test-SharedNameHandoff([string]$folder) {
    $caption = 'Shared caption'
    $childCaption = 'Child caption only'
    $null = New-Item -ItemType Directory -Path $folder -Force
    $folder = (Resolve-Path -LiteralPath $folder).Path
    $start = Join-Path $folder 'Start.rpt'
    $work = Join-Path $temp 'Shared names.rpt'
    $fromVisualStudio = Join-Path $temp 'From Visual Studio.rpt'
    $fromCode = Join-Path $temp 'From VS Code.rpt'

    function Invoke-CodeHandoff {
        Push-Location (Join-Path $root 'src/RptStudio.VSCode')
        try {
            & node 'test/shared-name-handoff.cjs' @args
            if ($LASTEXITCODE -ne 0) { throw "The VS Code shared name step failed with exit code $LASTEXITCODE." }
        } finally { Pop-Location }
    }
    function Get-Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    function Get-Named($layout, [string]$name) {
        $found = @($layout.Sections.Objects | Where-Object Name -ceq $name)
        if ($found.Count -ne 1) { throw "Expected one object named $name, found $($found.Count)." }
        $found[0]
    }
    function Select-ReportObject($object) {
        (Editor-Control ('RptStudioObject' + $object.Id)).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Wait-For { (Editor-Control 'RptStudioSelection').Current.Name -like ($object.Name + ' *') } "selected $($object.Name)" | Out-Null
    }
    function Assert-Note($layout, [string]$text, [double]$size, [string]$where) {
        $note = Get-Named $layout 'SharedNote'
        if ($note.Text -cne $text -or $note.Font.Family -cne 'Arial' -or $note.Font.Size -ne $size) {
            throw "SharedNote in the $where is '$($note.Text)' in $($note.Font.Family) $($note.Font.Size)."
        }
    }
    # UI Automation queues the click. The rebuilt canvas shows that the change was applied.
    function Invoke-Apply([string]$button) {
        $frame = 'RptStudioCanvas' + $parentNote.Id
        $before = Editor-Control $frame
        Invoke-EditorButton $button
        Wait-For { ![Windows.Automation.Automation]::Compare($before, (Editor-Control $frame)) } "canvas after $button" | Out-Null
    }
    function Get-Occurrences([string]$text, [string]$value) { [regex]::Matches($text, [regex]::Escape($value)).Count }
    function Assert-SameBounds($first, $second) {
        foreach ($side in 'Left', 'Top', 'Width', 'Height') {
            if ($first.Bounds.$side -ne $second.Bounds.$side) { throw "$($first.Name) moved: $side is $($second.Bounds.$side)." }
        }
    }
    function Assert-UneditedCopy([string]$path) {
        $copy = Join-Path $temp ('Unedited ' + [IO.Path]::GetFileName($path))
        $ide.ActiveDocument.Save($copy)
        Wait-For { (Test-Path -LiteralPath $copy) -and (Get-Hash $copy) -ceq (Get-Hash $path) } 'byte-identical copy without edits' | Out-Null
        Close-Report $copy
    }
    # Prints the empty, two-row and multipage invoice from the open report and returns the text of each page.
    function Export-Invoices([string]$path, [string]$expectedChild, [int]$manyPages, [string]$prefix) {
        $pdf = [IO.Path]::ChangeExtension($path, '.pdf')
        $texts = @{}
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For { (Editor-Control 'RptStudioPrintMessage').Current.Name -like "Missing parameter values*'Customer'*" -and
            (Editor-Control 'RptStudioPrintApply').Current.IsEnabled } 'unanswered Customer prompt' | Out-Null
        Show-PrintPanels
        foreach ($invoice in @(@('Empty', 2, ''), @('Two', 3, '$174.75'), @('Many', $manyPages, '$8,340.00'))) {
            $name, $count, $total = $invoice
            Set-EditorValue 'RptStudioPrintInput' (Get-Content -LiteralPath (Join-Path $folder "$name.json") -Raw)
            Invoke-EditorButton 'RptStudioPrintApply'
            Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq "Page 1 of $count" -and
                (Editor-Control 'RptStudioPrintApply').Current.IsEnabled } "$name invoice on $count pages" | Out-Null
            $message = (Editor-Control 'RptStudioPrintMessage').Current.Name
            if ($message) { throw "The $name invoice printed with a warning: $message" }
            $pages = Read-PrintedPages $count
            # The parent label prints once on page 1. The child label prints once on a later page.
            $rest = @(foreach ($number in 2..$count) { $pages[$number] }) -join "`n"
            if ((Get-Occurrences $pages[1] $caption) -ne 1 -or $pages[1].Contains($childCaption)) { throw "The $name invoice has the wrong parent caption." }
            if ((Get-Occurrences $rest $expectedChild) -ne 1 -or ($expectedChild -cne $caption -and $rest.Contains($caption))) {
                throw "The $name invoice has the wrong child caption."
            }
            if (!$pages[$count].Contains($total)) { throw "The $name invoice does not end with $total." }
            if (Test-Path -LiteralPath $pdf) { Remove-Item -LiteralPath $pdf -Force }
            Assert-ExportedPages $pdf $pages { param($page) if ($page.Count -ne $count) { throw "Expected $count pages, got $($page.Count)." } }
            Copy-Item -LiteralPath $pdf -Destination (Join-Path $folder "$prefix $name.pdf") -Force
            $texts[$name] = $pages
        }
        Invoke-EditorButton 'RptStudioPrintClose'
        return $texts
    }

    # Visual Studio adds a field to the parent and changes the parent label.
    Invoke-CodeHandoff 'prepare' $folder
    Copy-Item -LiteralPath $start -Destination $work
    $startHash = Get-Hash $start
    $initial = Read-Report $work
    Open-Report $work -Designer
    Select-FieldSource 'customer.account_code'
    Invoke-EditorButton 'RptStudioBand3'
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Field1 *' } 'placed account code' | Out-Null
    (Editor-Control 'RptStudioToolSelect').SetFocus()
    $ide.ExecuteCommand('Edit.Undo')
    Wait-For { $ide.ActiveDocument.Saved } 'undo of the account code' | Out-Null
    $ide.ExecuteCommand('Edit.Redo')
    Wait-For { !$ide.ActiveDocument.Saved -and (Editor-Control 'RptStudioSelection').Current.Name -like 'Field1 *' } 'redo of the account code' | Out-Null
    foreach ($bound in @(@('Left', '3000'), @('Top', '700'), @('Width', '2400'), @('Height', '240'))) {
        Set-EditorValue ('RptStudioPosition' + $bound[0]) $bound[1]
    }
    $parentNote = Get-Named $initial 'SharedNote'
    Invoke-Apply 'RptStudioApplyBounds'
    Select-ReportObject $parentNote
    Wait-For { Find-Label $caption } 'parent caption' | Out-Null
    Set-EditorValue 'RptStudioFontFamily' 'Arial'
    Set-EditorValue 'RptStudioFontPoints' '14'
    Invoke-Apply 'RptStudioApplyFont'

    # Another program holds the file. Save fails, the last valid report stays on disk and the edits stay open.
    $selection = Editor-Control 'RptStudioSelection'
    $beforeFailure = $selection.Current.Name
    $guard = [IO.File]::Open($work, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        try { $null = $ide.ActiveDocument.Save() } catch { Write-Host 'Visual Studio reported the rejected save.' }
        Wait-For { $selection.Current.Name -and $selection.Current.Name -cne $beforeFailure } 'save error in the inspector' | Out-Null
        if ($ide.ActiveDocument.Saved) { throw 'The failed save marked the report clean.' }
        if ((Get-Hash $work) -cne $startHash) { throw 'The failed save changed the report on disk.' }
        $null = Read-Report $work
    } finally { $guard.Dispose() }
    $ide.ActiveDocument.Save($fromVisualStudio)
    Wait-For { Test-Path -LiteralPath $fromVisualStudio } 'report saved under a new name' | Out-Null
    Close-Report $fromVisualStudio
    if ((Get-Hash $work) -cne $startHash) { throw 'Save As changed the first report.' }

    $first = Read-Report $fromVisualStudio
    Assert-Note $first $caption 14 'parent report'
    Assert-Note $first.Subreports[0].Layout $caption 10 'child report'
    Assert-SameBounds $parentNote (Get-Named $first 'SharedNote')
    Assert-SameBounds (Get-Named $initial.Subreports[0].Layout 'SharedNote') (Get-Named $first.Subreports[0].Layout 'SharedNote')
    $account = Get-Named $first 'Field1'
    $place = $account.Bounds
    if ($account.Binding -cne 'customer.account_code' -or "$($place.Left) $($place.Top) $($place.Width) $($place.Height)" -cne '3000 700 2400 240') {
        throw "Field1 is bound to $($account.Binding) at $($place | ConvertTo-Json -Compress)."
    }
    if (@($first.Subreports[0].Layout.Sections.Objects | Where-Object Name -ceq 'Field1').Count) { throw 'The parent field reached the child report.' }
    Open-Report $fromVisualStudio -Designer
    $null = Export-Invoices $fromVisualStudio $caption 7 'Visual Studio before'
    Assert-UneditedCopy $fromVisualStudio
    Copy-Item -LiteralPath $fromVisualStudio -Destination $folder -Force
    $firstHash = Get-Hash $fromVisualStudio

    # VS Code changes the child label and adds a child field.
    Invoke-CodeHandoff 'edit' $folder $fromVisualStudio $fromCode
    if ((Get-Hash $fromVisualStudio) -cne $firstHash) { throw 'VS Code changed the report it was given.' }

    # Visual Studio opens the report from VS Code and prints the same pages.
    $second = Read-Report $fromCode
    Assert-Note $second $caption 14 'parent report'
    Assert-Note $second.Subreports[0].Layout $childCaption 10 'child report'
    Assert-SameBounds $parentNote (Get-Named $second 'SharedNote')
    Assert-SameBounds $account (Get-Named $second 'Field1')
    Assert-SameBounds (Get-Named $initial.Subreports[0].Layout 'SharedNote') (Get-Named $second.Subreports[0].Layout 'SharedNote')
    if ((Get-Named $second 'Field1').Binding -cne 'customer.account_code' -or
        (Get-Named $second.Subreports[0].Layout 'Field1').Binding -cne 'payment_status.code') { throw 'The two Field1 bindings were mixed up.' }
    Open-Report $fromCode -Designer
    Select-ReportObject (Get-Named $second 'SharedNote')
    Wait-For { (Find-Label $caption) -and (Get-EditorValue 'RptStudioFontPoints') -eq '14' } 'parent label after VS Code' | Out-Null
    Select-ReportObject (Get-Named $second 'Subreport1')
    Invoke-EditorButton 'RptStudioOpenSubreport'
    Select-ReportObject (Get-Named $second.Subreports[0].Layout 'SharedNote')
    Wait-For { (Find-Label $childCaption) -and (Get-EditorValue 'RptStudioFontPoints') -eq '10' } 'child label after VS Code' | Out-Null
    Close-Report $fromCode
    Open-Report $fromCode -Designer
    $texts = Export-Invoices $fromCode $childCaption 8 'Visual Studio after'
    foreach ($name in $texts.Keys) {
        $code = [IO.File]::ReadAllBytes((Join-Path $folder "VS Code $name.pdf"))
        foreach ($number in $texts[$name].Keys) {
            $page = Invoke-FramedFileReader 'print-page' ([Text.Encoding]::UTF8.GetBytes([string]$number)) $code
            if (($page.Text -replace "`r`n", "`n") -cne ($texts[$name][$number] -replace "`r`n", "`n")) {
                throw "Visual Studio and VS Code print different text on page $number of the $name invoice."
            }
        }
    }
    Assert-UneditedCopy $fromCode
    Copy-Item -LiteralPath $fromCode -Destination $folder -Force
    if ((Get-Hash $start) -cne $startHash) { throw 'The handoff changed the original report.' }
    Write-Host 'Both editors kept their edits to two labels with the same name apart, and printed the same three invoices.'
}
