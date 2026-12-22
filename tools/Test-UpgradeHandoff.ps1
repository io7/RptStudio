function Test-UpgradeHandoff {
    $folder = Join-Path $temp 'Upgraded reports'
    $null = New-Item -ItemType Directory -Path $folder
    Push-Location (Join-Path $root 'src/RptStudio.VSCode')
    try {
        & node 'test/upgrade-handoff.cjs' $folder
        if ($LASTEXITCODE -ne 0) { throw "VS Code upgrade handoff failed with exit code $LASTEXITCODE." }
    } finally { Pop-Location }

    foreach ($id in 'GR01', 'GR02', 'GR03', 'NF04') {
        $file = Join-Path $folder "$id.rpt"
        $kind = if ($id -eq 'NF04') { 'Cross-tab' } else { 'Chart' }
        $objects = @((Read-Report $file).Sections.Objects | Where-Object Kind -eq $kind)
        if ($objects.Count -ne 1) { throw "Expected one $kind in the upgraded $id." }
        $item = $objects[0]
        $node = 'RptStudioObject' + $item.Id
        Open-Report $file -Designer
        (Editor-Control $node).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($kind -eq 'Chart') {
            $title = Wait-For { Find-Label "Edited in VS Code $id" } "VS Code chart title in $id"
            $title.SetValue("Edited in Visual Studio $id")
        } else {
            $grid = (Editor-Control 'RptStudioGridLines').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            $grid.Toggle()
        }
        Save-EditedReport $file
        Close-Report $file
        Open-Report $file -Designer
        (Editor-Control $node).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($kind -eq 'Chart') {
            Wait-For { Find-Label "Edited in Visual Studio $id" } "reopened chart title in $id" | Out-Null
        } else {
            $saved = (Read-Report $file).Sections.Objects | Where-Object Kind -eq $kind
            if ($saved.CrossTab.Options.ShowGrid -eq $item.CrossTab.Options.ShowGrid -or
                $saved.CrossTab.Measures[0].Function -ne 'Sum') { throw "Unexpected grid after reopening $id." }
        }
        Close-Report $file
        Write-Host "Visual Studio edited and reopened the upgraded $id $kind."
    }
}
