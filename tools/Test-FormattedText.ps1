# Edit Text Object in the Visual Studio designer, and the hand-over to VS Code and back.
# Needs Test-Canvas.ps1 and Test-InsertCrossTab.ps1 for their dialog, key and choice helpers.

# The text objects that start with "Dear ", the one with most runs first.
function Get-LetterTexts([string]$path) {
    (Read-Report $path).Sections.Objects | Where-Object { $_.TextElements -and $_.TextElements[0].Text -ceq 'Dear ' } |
        Sort-Object { $_.TextElements.Count } -Descending
}

# Runs are separated by |. * is bold and ^ underlined.
function Show-TextRuns($object) {
    ($object.TextElements | ForEach-Object { $_.Text + $(if ($_.Font.Bold) { '*' }) + $(if ($_.Font.Underline) { '^' }) }) -join '|'
}

function Open-TextObjectDialog([string]$nodeId) {
    (Editor-Control $nodeId).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-EditorButton 'RptStudioOpenTextObject'
    $dialog = FormatControl 'RptStudioTextObject'
    if ($dialog.Current.Name -notlike 'Edit Text Object*' -or ![RptStudioTestAutomation]::HasDisabledOwner($dialog.Current.NativeWindowHandle)) {
        throw "Edit Text Object must open as an owned modal, not '$($dialog.Current.Name)'."
    }
    Wait-For { (FormatControl 'RptStudioTextPage').Current.HasKeyboardFocus } 'keyboard focus in the text' | Out-Null
}

function Get-TextPage { (FormatControl 'RptStudioTextPage').GetCurrentPattern([Windows.Automation.TextPattern]::Pattern) }

function Select-TextPart([string]$text) {
    $range = (Get-TextPage).DocumentRange.FindText($text, $false, $false)
    if (!$range) { throw "The dialog does not show '$text'." }
    $range.Select()
}

function Select-TextEnd([switch]$start) {
    $range = (Get-TextPage).DocumentRange
    $from = if ($start) { 'End' } else { 'Start' }
    $to = if ($start) { 'Start' } else { 'End' }
    $range.MoveEndpointByRange([Windows.Automation.Text.TextPatternRangeEndpoint]::$from, $range, [Windows.Automation.Text.TextPatternRangeEndpoint]::$to)
    $range.Select()
}

# Posted keys carry no Shift or Ctrl, so the test types small letters and spaces.
function Send-TextKeys([int[]]$keys) {
    $page = FormatControl 'RptStudioTextPage'
    $page.SetFocus()
    Wait-For { $page.Current.HasKeyboardFocus } 'keyboard focus in the text' | Out-Null
    $window = $page
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    while ($window -and !$window.Current.NativeWindowHandle) { $window = $walker.GetParent($window) }
    if (!$window) { throw 'No native window contains the text.' }
    # WPF drops a letter that still waits when the next key arrives, so each key gets its turn. No keyboard is that fast.
    foreach ($key in $keys) {
        $before = (Get-TextPage).DocumentRange.GetText(-1)
        [RptCrossTabKeys]::Press([IntPtr]$window.Current.NativeWindowHandle, $process.Id, $key)
        Wait-For { (Get-TextPage).DocumentRange.GetText(-1) -cne $before } "key $key in the text" | Out-Null
    }
}

function Set-TextToggle([string]$name) {
    (FormatControl ('RptStudioText' + $name)).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
}

function Close-TextObjectDialog([string]$button) {
    InvokeFormat ('RptStudioTextObject' + $button)
    Wait-For { !(FindFormatControl 'RptStudioTextObject') } "closed Edit Text Object with $button" | Out-Null
}

function Test-FormattedText([string]$template, [string]$plainTemplate) {
    $file = Join-Path $temp 'Formatted text.rpt'
    Copy-Item -LiteralPath $template -Destination $file
    $node = 'RptStudioObject' + ((Read-Report $file).Sections.Objects | Where-Object Name -ceq 'SizeProbe').Id
    Open-Report $file -Designer
    # Cancel, and OK without a change, leave the report clean.
    Open-TextObjectDialog $node
    Send-TextKeys 0x58
    Close-TextObjectDialog 'Cancel'
    Open-TextObjectDialog $node
    Close-TextObjectDialog 'OK'
    if (!$ide.ActiveDocument.Saved) { throw 'Edit Text Object changed the report without a change of the text.' }

    # Type before the first run, make that bold, and add a line with a field at the end.
    Open-TextObjectDialog $node
    Select-TextEnd -Start
    Send-TextKeys 0x44,0x45,0x41,0x52,0x20
    Wait-For {
        $shown = (Get-TextPage).DocumentRange.GetText(-1)
        if (!$shown.StartsWith('dear SEQLEFT', [StringComparison]::Ordinal)) { throw "The dialog shows '$shown'." }
        $true
    } 'typed text before the first run' | Out-Null
    Select-TextPart 'dear '
    Set-TextToggle 'Bold'
    Select-TextEnd
    Send-TextKeys 0x0D
    Select-CrossTabChoice (FormatControl 'RptStudioTextField') 'customer.account_code'
    InvokeFormat 'RptStudioTextInsertField'
    # A size that the file cannot hold is refused in the dialog.
    $size = FormatControl 'RptStudioTextSize'
    $size.SetFocus()
    $size.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('999')
    InvokeFormat 'RptStudioTextObjectOK'
    Wait-For { (FormatControl 'RptStudioTextObjectStatus').Current.Name -ceq 'Use a size from 1 to 255 points, in steps of 0.05.' } 'refused font size' | Out-Null
    $size.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('12')
    Close-TextObjectDialog 'OK'
    Wait-For { !$ide.ActiveDocument.Saved } 'changed text object' | Out-Null
    # The whole edit is one step of the designer's Undo.
    Invoke-DesignerHistory 'Edit.Undo' $node
    Wait-For { $ide.ActiveDocument.Saved } 'undo restored the stored text' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $node
    Save-EditedReport $file
    Close-Report $file
    $runs = ((Read-Report $file).Sections.Objects | Where-Object Name -ceq 'SizeProbe').TextElements
    $shown = ($runs | ForEach-Object { $_.Paragraph.ToString() + $_.Text + $(if ($_.Font.Bold) { '*' }) }) -join '|'
    $expected = '0dear *|0SEQLEFT |0{@SelectedSequence}|0 SEQMIDDLE |0{@SelectedSequence}|0 SEQEND|1{customer.account_code}'
    if ($shown -cne $expected) { throw "Saved '$shown'. Expected '$expected'." }
    if (@($runs | Where-Object IsField).Count -ne 3) { throw 'A field of the text became fixed text.' }

    # A caption in one style takes a second style in the dialog, and Undo makes it a caption again.
    $plain = Join-Path $temp 'Formatted caption.rpt'
    Copy-Item -LiteralPath $plainTemplate -Destination $plain
    $node = 'RptStudioObject' + ((Read-Report $plain).Sections.Objects | Where-Object Name -ceq 'Text1').Id
    Open-Report $plain -Designer
    Open-TextObjectDialog $node
    Select-TextPart 'List'
    Set-TextToggle 'Underline'
    Close-TextObjectDialog 'OK'
    Save-EditedReport $plain
    $runs = ((Read-Report $plain).Sections.Objects | Where-Object Name -ceq 'Text1').TextElements
    if ((($runs | ForEach-Object { $_.Text + $(if ($_.Font.Underline) { '^' }) }) -join '|') -cne 'Customers |List^') { throw 'The caption did not take a second style.' }
    Invoke-DesignerHistory 'Edit.Undo' $node
    Wait-For { (Get-EditorValue 'RptStudioLabelText') -ceq 'Customers List' } 'undo made the text a caption again' | Out-Null
    Invoke-DesignerHistory 'Edit.Redo' $node
    Wait-For { $ide.ActiveDocument.Saved } 'redo returned to the saved text' | Out-Null
    Close-Report $plain
    Write-Host 'Visual Studio edited text with styles, fields and a line break in a stored text object and a caption, with undo and redo, and reopened both.'
}

# VS Code writes the texts; Visual Studio underlines a word in one and adds a field to the other;
# VS Code checks that and types on; Visual Studio reopens the result.
function Test-FormattedTextHandoff([string]$folder) {
    $null = New-Item -ItemType Directory -Force -Path $folder
    $fromCode = Join-Path $folder 'FromVSCode.rpt'
    $fromVs = Join-Path $folder 'FromVisualStudio.rpt'
    $final = Join-Path $folder 'Final.rpt'
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/formatted-text.cjs' create $fromCode
        if ($LASTEXITCODE -ne 0) { throw "VS Code formatted text failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    Copy-Item -LiteralPath $fromCode -Destination $fromVs
    $texts = @(Get-LetterTexts $fromVs)
    if ($texts.Count -ne 2) { throw "Expected the two texts of VS Code, found $($texts.Count)." }
    Open-Report $fromVs -Designer
    Open-TextObjectDialog ('RptStudioObject' + $texts[0].Id)
    Select-TextPart 'your'
    Set-TextToggle 'Underline'
    Close-TextObjectDialog 'OK'
    Save-EditedReport $fromVs
    $texts = @(Get-LetterTexts $fromVs)
    Open-TextObjectDialog ('RptStudioObject' + $texts[1].Id)
    Select-TextEnd
    Select-CrossTabChoice (FormatControl 'RptStudioTextField') 'customer.customer_id'
    InvokeFormat 'RptStudioTextInsertField'
    Close-TextObjectDialog 'OK'
    Save-EditedReport $fromVs
    Close-Report $fromVs
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/formatted-text.cjs' edit $fromVs $final
        if ($LASTEXITCODE -ne 0) { throw "VS Code formatted text edit failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }
    $texts = @(Get-LetterTexts $final)
    if ((Show-TextRuns $texts[1]) -cne 'Dear *|{customer.account_code}|, your terms:|{@SelectedSequence}|{customer.customer_id}| done') {
        throw "VS Code saved '$(Show-TextRuns $texts[1])'."
    }
    Open-Report $final -Designer
    Open-TextObjectDialog ('RptStudioObject' + $texts[1].Id)
    if ((Get-TextPage).DocumentRange.GetText(-1) -cnotmatch ' done\s*$') { throw 'Visual Studio did not show the text that VS Code saved.' }
    Close-TextObjectDialog 'OK'
    if (!$ide.ActiveDocument.Saved) { throw 'Opening the text of VS Code changed the report.' }
    Close-Report $final
    Write-Host 'Visual Studio and VS Code each reopened and changed the other editor''s formatted text.'
}
