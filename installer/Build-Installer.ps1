[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$AppSource,
    [Parameter(Mandatory)]
    [string]$OutputPath,
    [string]$Version = '0.3.0',
    [string]$WixPath
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$compiled = (Resolve-Path -LiteralPath $AppSource).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$files = 'DesktopIconHider.exe', 'DesktopIconHider.dll',
    'DesktopIconHider.deps.json', 'DesktopIconHider.runtimeconfig.json'
foreach ($file in $files) {
    if (!(Test-Path -LiteralPath (Join-Path $compiled $file) -PathType Leaf)) {
        throw "Build file is missing at $compiled\$file"
    }
}

if (!$WixPath) {
    $tools = Join-Path $project 'obj\installer-tools'
    $WixPath = Join-Path $tools 'wix.exe'
    if (!(Test-Path -LiteralPath $WixPath -PathType Leaf)) {
        dotnet tool install wix --tool-path $tools --version 5.0.2
        if ($LASTEXITCODE -ne 0) { throw 'WiX installation failed.' }
    }
}

$working = Join-Path $project 'obj\installer-build'
New-Item -ItemType Directory -Path $working -Force | Out-Null
$buildArgs = @('build', (Join-Path $PSScriptRoot 'DesktopIconHider.wxs'), '-arch', 'x64',
    '-d', "AppSource=$compiled", '-d', "Version=$Version", '-intermediateFolder', $working, '-out', $output)
& $WixPath @buildArgs
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
Get-Item -LiteralPath $output
