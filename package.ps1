param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'),
      [string]$BuildDirectory = (Join-Path $PSScriptRoot 'artifacts'),
      [string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$version = ([xml](Get-Content -Raw (Join-Path $PSScriptRoot 'Directory.Build.props'))).Project.PropertyGroup.Version
$name = "MelsecSimulator-$version-win-x64"
$stage = Join-Path $BuildDirectory ("stage-" + [guid]::NewGuid().ToString('N'))
$zip = Join-Path $OutputDirectory "$name.zip"
if (Test-Path -LiteralPath $zip) { throw 'Archive exists. Choose a new output directory.' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
& $Dotnet publish (Join-Path $PSScriptRoot 'src/Desktop') -c Release -r win-x64 --self-contained true "-p:McBuild=$BuildDirectory" -p:DebugType=None -p:DebugSymbols=false -o $stage
if ($LASTEXITCODE) { throw 'Publish failed.' }
$cliStage = Join-Path $BuildDirectory ("cli-" + [guid]::NewGuid().ToString('N'))
& $Dotnet publish (Join-Path $PSScriptRoot 'src/Cli') -c Release -r win-x64 --self-contained true "-p:McBuild=$BuildDirectory" -p:DebugType=None -p:DebugSymbols=false -o $cliStage
if ($LASTEXITCODE) { throw 'CLI publish failed.' }
# The desktop runtime supplies the full WPF WindowsBase assembly and the Core runtime.
if ((Get-FileHash (Join-Path $stage 'Engine.dll')).Hash -ne (Get-FileHash (Join-Path $cliStage 'Engine.dll')).Hash) {
    throw 'GUI and CLI engines differ.'
}
foreach ($file in 'vplc.exe','vplc.dll','vplc.deps.json','vplc.runtimeconfig.json') {
    Copy-Item -LiteralPath (Join-Path $cliStage $file) -Destination $stage
}
[void][IO.Directory]::CreateDirectory((Join-Path $stage 'examples'))
foreach ($file in 'agent.py','clients.py','monitor.json','servo.json','diagnostics.json','reads.json','modbus.json','module.json','logic.json') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "examples/$file") -Destination (Join-Path $stage 'examples')
}
[void][IO.Directory]::CreateDirectory((Join-Path $stage 'docs'))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/frames.png') -Destination (Join-Path $stage 'docs')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/modbus.png') -Destination (Join-Path $stage 'docs')
foreach ($file in 'LICENSE','NOTICE','README.md','README.ko.md','CLI.md','CONTRIBUTING.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $stage
}
$packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
foreach ($kind in 'netcore','windowsdesktop') {
    $id = "microsoft.$kind.app.runtime.win-x64"
    $deps = Get-Content -Raw (Join-Path $stage 'MelsecSimulator.deps.json') | ConvertFrom-Json
    $match = @($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like "*$id/*" })
    if ($match.Count -ne 1) { throw "Missing runtime metadata for $id" }
    $runtime = Join-Path $packages "$id/$(($match[0] -split '/')[-1])"
    $licenses = @(Get-ChildItem -LiteralPath $runtime -File | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)' })
    if (!$licenses.Count) { throw "Missing notices for $id" }
    foreach ($file in $licenses) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $stage "$kind-$($file.Name)")
    }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage,$zip)
Get-FileHash -Algorithm SHA256 -LiteralPath $zip
