[CmdletBinding()]
param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $root 'src/RptStudio.VisualStudio'
$engine = Join-Path $project "obj/engine-win-x64/$Configuration"
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' | Select-Object -First 1
if (!$msbuild) { throw 'Install Visual Studio or Build Tools with MSBuild.' }

& dotnet publish "$root/src/RptStudio.EditorHost" -c $Configuration -r win-x64 --self-contained false -o $engine -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None
if ($LASTEXITCODE) { throw 'Could not publish the .NET 10 report engine.' }
Copy-Item "$root/LICENSE" "$engine/LICENSE.txt" -Force

& $msbuild "$project/RptStudio.VisualStudio.csproj" -restore '-t:Build;CreateVsixContainer' "-p:Configuration=$Configuration" -p:BuildVsix=true "-p:EnginePayload=$engine" -p:DeployExtension=false -p:DebugType=None -v:minimal
if ($LASTEXITCODE) { throw 'Could not build the Visual Studio extension.' }
$vsix = Get-ChildItem "$project/bin/$Configuration" -Filter '*.vsix' -Recurse | Select-Object -First 1
if (!$vsix) { throw 'The build produced no VSIX.' }
$out = New-Item -Type Directory -Force "$root/artifacts"
Copy-Item $vsix.FullName "$out/RptStudio.vsix" -Force

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead("$out/RptStudio.vsix")
try {
    $entries = $archive.Entries.FullName -replace '\\','/'
    foreach ($name in 'extension.vsixmanifest','RptStudio.VisualStudio.dll','RptStudio.VisualStudio.pkgdef','Engine/RptStudio.EditorHost.exe','Engine/THIRD-PARTY-LICENSES.txt','Engine/PRINTING-LICENSES.txt','Engine/ODBC-NOTICES.txt','LICENSE.txt','THIRD-PARTY-NOTICES.md') {
        if ($entries -notcontains $name) { throw "Missing VSIX entry: $name" }
    }
} finally { $archive.Dispose() }
Write-Host "VSIX: $out/RptStudio.vsix"
