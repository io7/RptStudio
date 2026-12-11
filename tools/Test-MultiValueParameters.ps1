function Test-MultiValueParameters([string]$template, [string]$dataFile) {
    $file = Join-Path $temp 'Multi-value selections.rpt'
    Copy-Item $template $file
    Open-Report $file -Designer
    $supplied = (Get-Content $dataFile -Raw | ConvertFrom-Json).parameters
    $noValue = (Get-Content $dataFile -Raw | ConvertFrom-Json).parameters
    $noValue.Choice = $null
    $empty = (Get-Content $dataFile -Raw | ConvertFrom-Json).parameters
    $empty.Choice = @('')
    # The time prompt uses the system default format: Crystal pads a one-digit hour with a space.
    $cases = @(
        @{ Parameters = @{}; Markers = @('PECHO|LIMA:2','N4/2033','A$32.4745/2033','BLIMA:38', 'ECHO', '$5.10', '1/2/2019') }
        @{ Parameters = $supplied; Markers = @('PGOLD|BLUE|GOLD:3','OPASS','A$11.3750/2044','BBLUE:30', 'GOLD', '$5.13', ' 3:04:05AM') }
        @{ Parameters = $empty; Markers = @('PGOLD|BLUE|GOLD:3','O','A$11.3750/2044','BBLUE:30', 'GOLD', '$5.13', ' 3:04:05AM') }
        @{ Parameters = $noValue; Markers = @('PGOLD|BLUE|GOLD:3','N3/2055','A$11.3750/2044','BBLUE:30', 'GOLD', '$5.13', ' 3:04:05AM') }
    )
    $rowPanel = (Editor-Control 'RptStudioRowPreview').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $rowPanel.Expand()
    foreach ($case in $cases) {
        Set-EditorValue 'RptStudioRowInput' (@{row=@{}; parameters=$case.Parameters} | ConvertTo-Json -Depth 6 -Compress)
        Invoke-EditorButton 'RptStudioCalculateRow'
        foreach ($marker in $case.Markers) {
            $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $marker)
            Wait-For { Find-EditorControls $name | Select-Object -First 1 } "row preview $marker" | Out-Null
        }
    }
    $rowPanel.Collapse()
    Invoke-EditorButton 'RptStudioPrintPreview'
    Wait-For { (Editor-Control 'RptStudioPrintPosition').Current.Name -eq 'Page 1 of 1' } 'first multi-value preview page' | Out-Null
    (Editor-Control 'RptStudioPrintData').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    (Editor-Control 'RptStudioPrintTextSection').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    foreach ($case in $cases) {
        Set-EditorValue 'RptStudioPrintInput' (@{rows=@(@{}); parameters=$case.Parameters} | ConvertTo-Json -Depth 6 -Compress)
        Invoke-EditorButton 'RptStudioPrintApply'
        $shown = Wait-For {
            $value = (Editor-Control 'RptStudioPrintText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            $lines = @($value -split "`r?`n" | ForEach-Object { $_.Trim() })
            foreach ($marker in $case.Markers) { if ($lines -cnotcontains $marker.Trim()) { return $null } }
            $value
        } "printed multi-value selections $($case.Markers -join ', ')"
    }
    Assert-ExportedPages ([IO.Path]::ChangeExtension($file, '.pdf')) @{1=$shown}
    Invoke-EditorButton 'RptStudioPrintClose'
    Close-Report $file
    if ((Get-FileHash $template).Hash -ne (Get-FileHash $file).Hash) { throw 'Previewing multi-value parameters changed the report.' }
    Write-Host 'Installed Visual Studio verified saved and supplied multi-value selections and No Value in formulas, directly placed fields, row preview, print preview and the exported PDF.'
}
