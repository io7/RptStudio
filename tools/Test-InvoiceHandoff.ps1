# Cross-editor round-trip test for a native invoice with an embedded child subreport.
# Visual Studio edits the parent heading, prints/exports and closes; VS Code verifies the edit,
# edits a child heading, prints/exports and writes its saved bytes back; Visual Studio reopens
# and verifies the unchanged parent heading, edited child heading and expected amount via PDF export.
function Test-InvoiceHandoff([string]$template, [string]$dataFile) {
    $parentOld = 'STATEMENT OF ACCOUNT'
    $parentNew = 'INVOICE HANDOFF VS'
    $childOld = 'Amount (native)'
    $childNew = 'CHILD AMOUNT'
    $expectedTotal = '174.75'

    $templateHash = (Get-FileHash -LiteralPath $template -Algorithm SHA256).Hash
    $file = Join-Path $temp 'InvoiceHandoff.rpt'
    $pdf = [IO.Path]::ChangeExtension($file, '.pdf')
    Copy-Item -LiteralPath $template -Destination $file -Force
    $dataJson = Get-Content -LiteralPath $dataFile -Raw

    function Select-WorkshopScript([string]$item) {
        $control = FormatControl 'RptStudioScriptList'
        $drop = $control.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $drop.Expand()
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $item)
        $selectable = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::IsSelectionItemPatternAvailableProperty, $true)
        $choice = Wait-For {
            foreach ($candidate in $control.FindAll([Windows.Automation.TreeScope]::Descendants, $selectable)) {
                if ($candidate.Current.Name -ceq $item -or $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $name)) { return $candidate }
            }
            $scroll = $null
            if ($control.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll) -and $scroll.Current.VerticallyScrollable) {
                $scroll.ScrollVertical([Windows.Automation.ScrollAmount]::SmallIncrement)
            }
        } $item
        $choice.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($drop.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Expanded) { $drop.Collapse() }
    }

    function Assert-InvoiceOutput([hashtable]$pages, [string]$expectedParent, [string]$expectedChild, [string]$absentParent, [string]$absentChild) {
        $p1 = $pages[1]; $p2 = $pages[2]; $p3 = $pages[3]
        foreach ($token in @($expectedParent, 'Juniper QA', 'INV-000015', 'INV-000016', '81.25', '93.50', $expectedTotal)) {
            if (!$p1.Contains($token)) { throw "Page 1 did not contain '$token'." }
        }
        if ($p1.Contains($absentParent)) { throw "Page 1 still contained '$absentParent'." }
        foreach ($token in @($expectedTotal, 'TOTAL DUE', $expectedChild, '81.25', '93.50')) {
            if (!$p2.Contains($token)) { throw "Page 2 did not contain '$token'." }
        }
        if ($p2.Contains($absentChild)) { throw "Page 2 still contained '$absentChild'." }
        foreach ($token in @($expectedTotal, 'GRAND TOTAL DUE')) {
            if (!$p3.Contains($token)) { throw "Page 3 did not contain '$token'." }
        }
    }

    function Export-InvoiceStage([string]$expectedParent, [string]$expectedChild, [string]$absentParent, [string]$absentChild) {
        Invoke-EditorButton 'RptStudioPrintPreview'
        Wait-For {
            (Editor-Control 'RptStudioPrintMessage').Current.Name -like "Missing parameter values*'Customer'*" -and
                (Editor-Control 'RptStudioPrintApply').Current.IsEnabled
        } 'unanswered Customer prompt' | Out-Null
        $dataPanel = (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($dataPanel.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { $dataPanel.Expand() }
        Set-EditorValue 'RptStudioPrintInput' $dataJson
        Invoke-EditorButton 'RptStudioPrintApply'
        $textPanel = (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($textPanel.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) { $textPanel.Expand() }
        function Current-PageText { (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
        Wait-For {
            (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq 'Page 1 of 3' -and
                (Current-PageText).Contains($expectedParent) -and (Current-PageText).Contains($expectedTotal)
        } "invoice page 1 with '$expectedParent' and $expectedTotal" | Out-Null
        $pages = @{ 1 = (Current-PageText) }
        for ($n = 2; $n -le 3; $n++) {
            Invoke-EditorButton 'RptStudioPrintNext'
            Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -ceq "Page $n of 3" } "invoice page $n of 3" | Out-Null
            $pages[$n] = Current-PageText
        }
        Assert-InvoiceOutput $pages $expectedParent $expectedChild $absentParent $absentChild
        if (Test-Path -LiteralPath $pdf) { Remove-Item -LiteralPath $pdf -Force }
        Assert-ExportedPages $pdf $pages { param($exported) if ($exported.Count -ne 3) { throw "Expected 3 exported PDF pages, got $($exported.Count)." } }
        Invoke-EditorButton 'RptStudioPrintClose'
        return $pages
    }

    # Stage 1: Visual Studio edits the parent heading, saves, prints/exports and closes.
    Open-Report $file -Designer
    Invoke-EditorButton 'RptStudioFormulaWorkshop'
    Select-WorkshopScript '@ReportTitle'
    $scriptBox = (FormatControl 'RptStudioScriptText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    Wait-For { $scriptBox.Current.Value.Trim() -ceq ('"' + $parentOld + '"') } 'initial @ReportTitle formula' | Out-Null
    $scriptBox.SetValue('"' + $parentNew + '"')
    InvokeFormat 'RptStudioScriptApply'
    Wait-For { !(FindFormatControl 'RptStudioWorkshopDialog') } 'closed Formula Workshop' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and !$ide.ActiveDocument.Saved } 'dirty invoice after parent heading edit' | Out-Null
    # Visual Studio can refuse Save just after the workshop closes, even when IsAvailable
    # is true. Retry only while the same invoice still has unsaved changes.
    Wait-For {
        $invoice = $ide.ActiveDocument
        if ($invoice.FullName -ne $file) { return $false }
        if ($invoice.Saved) { return $true }
        $null = $invoice.Activate()
        if (!$ide.Commands.Item('File.SaveSelectedItems').IsAvailable) { return $false }
        if ($ide.ActiveDocument.FullName -ne $file -or $ide.ActiveDocument.Saved) { return $false }
        $ide.ExecuteCommand('File.SaveSelectedItems')
        return $true
    } 'Save command on the edited invoice' | Out-Null
    Wait-For { $ide.ActiveDocument.FullName -eq $file -and $ide.ActiveDocument.Saved } 'saved invoice after parent heading edit' | Out-Null

    $stage1Model = Read-Report $file
    $savedParent = ($stage1Model.Scripts | Where-Object Name -ceq 'ReportTitle').Text
    $savedChild = ($stage1Model.Subreports[0].Layout.Scripts | Where-Object Name -ceq 'OiHeadLbl5').Text
    if ($savedParent -cne ('"' + $parentNew + '"') -or $savedChild -cne ('"' + $childOld + '"')) {
        throw "Unexpected stage 1 scripts: parent=$savedParent child=$savedChild"
    }
    $stage1Pages = Export-InvoiceStage $parentNew $childOld $parentOld $childNew
    Close-Report $file
    $stage1Hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash

    # Stage 2: Installed VS Code opens the saved copy, verifies the edit, edits the child and writes its bytes back.
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/invoice-handoff.cjs' $file $dataFile $file
        if ($LASTEXITCODE -ne 0) { throw "VS Code invoice handoff failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }

    $stage2Hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($stage2Hash -ceq $stage1Hash) { throw 'VS Code did not write updated report bytes back for Visual Studio.' }

    # Stage 3: Visual Studio reopens VS Code's saved bytes and verifies both parent and child via PDF export.
    $stage2Model = Read-Report $file
    $reopenedParent = ($stage2Model.Scripts | Where-Object Name -ceq 'ReportTitle').Text
    $reopenedChild = ($stage2Model.Subreports[0].Layout.Scripts | Where-Object Name -ceq 'OiHeadLbl5').Text
    if ($reopenedParent -cne ('"' + $parentNew + '"') -or $reopenedChild -cne ('"' + $childNew + '"')) {
        throw "Unexpected stage 2 scripts returned by VS Code: parent=$reopenedParent child=$reopenedChild"
    }
    Open-Report $file -Designer
    $stage3Pages = Export-InvoiceStage $parentNew $childNew $parentOld $childOld
    if ($stage3Pages[1] -cne $stage1Pages[1] -or $stage3Pages[3] -cne $stage1Pages[3]) {
        throw 'Parent-only pages changed after VS Code edited the child subreport.'
    }
    Close-Report $file

    if ((Get-FileHash -LiteralPath $template -Algorithm SHA256).Hash -cne $templateHash) {
        throw 'Original invoice fixture was modified during the handoff test.'
    }
    Write-Host 'Verified cross-editor invoice handoff (Visual Studio -> VS Code -> Visual Studio) with saved parent/child edits and exported PDFs.'
}
