function Close-ReportThroughShell([string]$path, [ValidateSet('Save','Discard','Cancel')][string]$choice) {
    if ($ide.ActiveDocument.FullName -ine $path -or $ide.ActiveDocument.Saved) { throw 'Expected the active dirty report.' }
    $leaf = [IO.Path]::GetFileName($path)
    $previous = $ide.SuppressUI
    $ide.SuppressUI = $false
    $invocation = [PowerShell]::Create()
    $null = $invocation.AddScript({
        param([int]$processId, [string]$target)
        $shell = [RptStudioTestAutomation]::Find($processId)
        if (!$shell -or $shell.ActiveDocument.FullName -ine $target) { throw 'The report tab lost activation before Close.' }
        $shell.ExecuteCommand('Window.CloseDocumentWindow')
    }).AddArgument([int]$process.Id).AddArgument($path)
    $task = $invocation.BeginInvoke()
    $found = $false
    $last = ''
    try {
        $until = [datetime]::UtcNow.AddSeconds(40)
        do {
            foreach ($handle in [RptCanvasMouse]::Windows($process)) {
                if (!$handle -or ![RptStudioTestAutomation]::HasDisabledOwner($handle.ToInt32())) { continue }
                $window = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if (!$window -or $window.Current.ProcessId -ne $process.Id -or $window.Current.IsOffscreen) { continue }
                $items = $window.FindAll([Windows.Automation.TreeScope]::Subtree, [Windows.Automation.Condition]::TrueCondition)
                $names = @(foreach ($item in $items) { $item.Current.Name })
                $last = ($names | Where-Object { $_ } | Select-Object -Unique -First 25) -join ' | '
                if ($last -notlike "*$leaf*" -or $last -notmatch 'save') { continue }
                $targets = @(foreach ($item in $items) {
                    if ($item.Current.ControlType -ne [Windows.Automation.ControlType]::Button) { continue }
                    $name = $item.Current.Name.Replace('&','').Trim()
                    if (($choice -eq 'Save' -and $name -in 'Yes','Save') -or
                        ($choice -eq 'Cancel' -and $name -eq 'Cancel') -or
                        ($choice -eq 'Discard' -and $name -in 'No',"Don't Save","Don’t Save")) { $item }
                })
                if ($targets.Count -ne 1) { continue }
                Write-Host "SHELL-PROMPT file=$leaf choice=$choice elements=$last"
                $targets[0].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                $found = $true
                break
            }
            if ($found -or $task.IsCompleted) { break }
            Start-Sleep -Milliseconds 150
        } while ([datetime]::UtcNow -lt $until)
        if (!$found) { throw "Expected the Visual Studio save dialog for $leaf. Last modal: $last. Command errors: $($invocation.Streams.Error -join ' ')" }
        if (!$task.AsyncWaitHandle.WaitOne(10000)) { throw 'The shell did not return from choosing the save option.' }
        $null = $invocation.EndInvoke($task)
        if ($invocation.HadErrors) { throw ($invocation.Streams.Error -join ' ') }
    } finally {
        if ($task.IsCompleted) { $invocation.Dispose(); $ide.SuppressUI = $previous }
    }
}
