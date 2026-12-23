# Print queues for the print tests on a disposable GitHub runner. No printer is involved: "RptStudio queue" is
# Microsoft Print to PDF with a file as its port, "RptStudio plain" is the same without a record of its jobs, and "RptStudio paused" never prints. Never run it on a shared computer.
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'This needs a disposable GitHub-hosted runner.' }
Start-Service Spooler
$driver = 'Microsoft Print To PDF'
if (!(Get-PrinterDriver -Name $driver -ErrorAction SilentlyContinue)) { throw "The driver $driver is missing on this runner." }
$output = Join-Path $env:RUNNER_TEMP 'rptstudio-queue.pdf'
Add-PrinterPort -Name $output
Add-PrinterPort -Name "$output.paused"
Add-PrinterPort -Name "$output.plain"
Add-Printer -Name 'RptStudio queue' -DriverName $driver -PortName $output
Add-Printer -Name 'RptStudio paused' -DriverName $driver -PortName "$output.paused"
Add-Printer -Name 'RptStudio plain' -DriverName $driver -PortName "$output.plain"
# Windows removes a printed job at once, as from "RptStudio plain". Kept, its last status can be read.
Set-Printer -Name 'RptStudio queue' -KeepPrintedJobs $true
$paused = Get-CimInstance Win32_Printer -Filter "Name='RptStudio paused'"
if (($paused | Invoke-CimMethod -MethodName Pause).ReturnValue) { throw 'The second queue could not be paused.' }
$standard = Get-CimInstance Win32_Printer -Filter "Name='RptStudio queue'"
if (($standard | Invoke-CimMethod -MethodName SetDefaultPrinter).ReturnValue) { throw 'The default printer could not be set.' }
# Windows would otherwise make the last used printer the default one.
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Windows' LegacyDefaultPrinterMode 1
"RPTSTUDIO_TEST_QUEUE=RptStudio queue", "RPTSTUDIO_TEST_QUEUE_PAUSED=RptStudio paused", "RPTSTUDIO_TEST_QUEUE_PLAIN=RptStudio plain", "RPTSTUDIO_TEST_QUEUE_FILE=$output" |
    Out-File $env:GITHUB_ENV -Append -Encoding utf8
Get-Printer | Format-Table Name, DriverName, PortName, PrinterStatus, KeepPrintedJobs -AutoSize | Out-String | Write-Host
