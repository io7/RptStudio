# One fresh PowerShell process per stage. Keep the installed editors between stages.
param([Parameter(Mandatory)][ValidateSet('failed-update','upgrade','rollback')][string]$Stage)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch' -or
    $env:GITHUB_REPOSITORY -cne 'io7/RptStudio' -or $env:GITHUB_REF -ne 'refs/heads/main') {
    throw 'Run this check only on a disposable Windows runner from main.'
}
$root = Split-Path $PSScriptRoot
$release = Join-Path $root 'artifacts\release'
$pair = if ($Stage -eq 'upgrade') { 'current' } else { 'previous' }
$package = Join-Path $release "$pair\RptStudio.vsix"
$record = Get-Content -LiteralPath "$package.record.json" -Raw | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $package).Hash -ne $record.sha256) { throw 'Visual Studio package changed.' }

$vswhere = "$([Environment]::GetFolderPath('ProgramFilesX86'))\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = @(& $vswhere -latest -products Microsoft.VisualStudio.Product.Enterprise -format json | Out-String | ConvertFrom-Json)[0]
if (!$vs.installationPath -or !$vs.instanceId) { throw 'Visual Studio Enterprise was not found.' }
$installer = Join-Path $vs.installationPath 'Common7/IDE/VSIXInstaller.exe'
function Invoke-Installer([string]$argument, [switch]$ExpectFailure) {
    $process = Start-Process $installer -ArgumentList "/quiet /instanceIds:$($vs.instanceId) $argument" -Wait -PassThru
    $code = $process.ExitCode
    if ($ExpectFailure) {
        if ($code -eq 0) { throw 'VSIXInstaller accepted an incomplete update.' }
        Write-Host "VSIXInstaller rejected the incomplete package (exit $code)."
    } elseif ($code -ne 0) { throw "VSIXInstaller failed with exit code $code." }
}

# Verify the user installation against the actual VSIX payload before starting the IDE.
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Assert-Installed {
    $base = Join-Path $env:LOCALAPPDATA 'Microsoft\VisualStudio'
    $profiles = @(Get-ChildItem -Path $base -Directory -Filter "*_$($vs.instanceId)")
    $files = @(foreach ($profile in $profiles) {
        Get-ChildItem -LiteralPath (Join-Path $profile.FullName 'Extensions') -Filter 'RptStudio.VisualStudio.dll' -File -Recurse
    })
    if ($files.Count -ne 1) { throw "Expected exactly one installed editor, found $($files.Count)." }
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        foreach ($name in 'RptStudio.VisualStudio.dll','Engine/RptStudio.EditorHost.exe') {
            $stream = $zip.GetEntry($name).Open()
            try { $expected = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            $actual = Get-FileHash -LiteralPath (Join-Path $files[0].DirectoryName $name)
            if ($actual.Hash -ne $expected) { throw "Installed $name differs from $($record.version)." }
        }
    } finally { $zip.Dispose() }
}

if ($Stage -eq 'rollback') { Invoke-Installer '/uninstall:io7.RptStudio' }
Invoke-Installer ('"' + $package + '"')
Assert-Installed
if ($Stage -eq 'failed-update') {
    $damaged = Join-Path $release 'incomplete-visual-studio.vsix'
    [IO.File]::WriteAllBytes($damaged, [IO.File]::ReadAllBytes("$release\current\RptStudio.vsix")[0..1023])
    Invoke-Installer ('"' + $damaged + '"') -ExpectFailure
    Assert-Installed
}
Write-Host "Visual Studio $Stage verified $($record.version) from $($record.commit)."
$env:RPTSTUDIO_TEST_EXTENSIONS = Join-Path $release 'extensions'
Push-Location "$root\src\RptStudio.VSCode"
try {
    & node test/release-install.cjs $Stage
    if ($LASTEXITCODE -ne 0) { throw 'VS Code installation check failed.' }
} finally { Pop-Location }

# Point the existing test helpers at the same engine as the installed VS Code editor.
Copy-Item -LiteralPath $package -Destination "$root\artifacts\RptStudio.vsix" -Force
$link = Join-Path $root 'src\RptStudio.VSCode\engine'
$target = Join-Path $env:RPTSTUDIO_TEST_EXTENSIONS "io7.rptstudio-$($record.version)\engine"
$null = New-Item -ItemType Junction -Path $link -Target $target
try {
    if ($Stage -eq 'upgrade') {
        & "$PSScriptRoot\Test-VisualStudio.ps1" -InstallationPath $vs.installationPath -HandoffOnly
    } else {
        & "$PSScriptRoot\Test-VisualStudio.ps1" -InstallationPath $vs.installationPath -InvoiceHandoffOnly
    }
} finally { [IO.Directory]::Delete($link) }
