<#
.SYNOPSIS
  Builds the setup EXE for releases: the app, the .NET runtime it needs and the installer in one file.
.DESCRIPTION
  Uses the .NET 10 desktop runtime installed on this PC, without its WPF, debugging and language files.
  Nothing on this PC is changed outside the project.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File installer\Build-Setup.ps1
#>
[CmdletBinding()]
param([string]$OutputFolder)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (!$OutputFolder) { $OutputFolder = Join-Path $project 'bin\Release' }
$work = Join-Path $project 'obj\setup'
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
$app = Join-Path $work 'app'; $runtime = Join-Path $work 'runtime'
New-Item -ItemType Directory -Path $app, $runtime, $OutputFolder -Force | Out-Null

Push-Location $project # global.json here selects the .NET 8 SDK.
try {
    & dotnet build DesktopIconHider.csproj -c Release -p:EnableNativeTaskbarFade=true -o $app -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
}
finally { Pop-Location }
$version = ([version](Get-Item -LiteralPath (Join-Path $app 'DesktopIconHider.dll')).VersionInfo.FileVersion).ToString(3)

# --- The runtime ---
$dotnet = Join-Path $env:ProgramFiles 'dotnet'
$net = Get-ChildItem -LiteralPath (Join-Path $dotnet 'shared\Microsoft.WindowsDesktop.App') -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+$' -and (Test-Path -LiteralPath (Join-Path $dotnet "shared\Microsoft.NETCore.App\$($_.Name)")) -and
        (Test-Path -LiteralPath (Join-Path $dotnet "host\fxr\$($_.Name)\hostfxr.dll")) } |
    Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty Name
if (!$net) { throw 'Install the .NET 10 Desktop Runtime for x64 first.' }
$pack = Get-ChildItem -LiteralPath (Join-Path $dotnet 'packs\Microsoft.WindowsDesktop.App.Ref') -Directory |
    Where-Object Name -Match '^10\.0\.\d+$' | Sort-Object { [version]$_.Name } | Select-Object -Last 1
if (!$pack) { throw 'Install the .NET 10 SDK first. Its list says which files Windows Forms needs.' }
[xml]$list = Get-Content -LiteralPath (Join-Path $pack.FullName 'data\FrameworkList.xml') -Raw
$forms = @($list.FileList.File | Where-Object { $_.Type -eq 'Managed' -and $_.Profile -match 'WindowsForms' } |
    ForEach-Object { Split-Path -Leaf $_.Path }) + 'System.Diagnostics.EventLog.Messages.dll'
$core = Join-Path $dotnet "shared\Microsoft.NETCore.App\$net"
$desktop = Join-Path $dotnet "shared\Microsoft.WindowsDesktop.App\$net"
Get-ChildItem -LiteralPath $core -File | Where-Object {
    $_.Extension -eq '.dll' -and $_.Name -notmatch '^(mscordaccore|mscordbi|Microsoft\.DiaSymReader)' } |
    Copy-Item -Destination $runtime
foreach ($name in $forms) {
    # Newer than the files of the same name above, which only forward to these.
    if (Test-Path -LiteralPath (Join-Path $desktop $name)) { Copy-Item -LiteralPath (Join-Path $desktop $name) -Destination $runtime -Force }
}
Copy-Item -LiteralPath (Join-Path $dotnet "host\fxr\$net\hostfxr.dll") -Destination $runtime
foreach ($file in Get-ChildItem -LiteralPath $runtime -File) {
    if ((Get-AuthenticodeSignature -LiteralPath $file.FullName).Status -ne 'Valid') { throw "$($file.Name) has no valid signature." }
}
Copy-Item -LiteralPath (Join-Path $dotnet 'LICENSE.txt') -Destination (Join-Path $runtime 'dotnet-LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $dotnet 'ThirdPartyNotices.txt') -Destination (Join-Path $runtime 'dotnet-ThirdPartyNotices.txt')

# hostfxr.dll next to the EXE and this list make the app use these files, whatever is installed on the PC.
$config = Join-Path $app 'DesktopIconHider.runtimeconfig.json'
$settings = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
$included = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App' | ForEach-Object { [ordered]@{ name = $_; version = $net } })
$json = [ordered]@{ runtimeOptions = [ordered]@{ tfm = 'net10.0'; includedFrameworks = $included; configProperties = $settings.runtimeOptions.configProperties } }
[IO.File]::WriteAllText($config, ($json | ConvertTo-Json -Depth 5))
# Without this list, the host uses every library in the folder.
Remove-Item -LiteralPath (Join-Path $app 'DesktopIconHider.deps.json')

# --- The MSI ---
$tools = Join-Path $project 'obj\installer-tools'
$wix = Join-Path $tools 'wix.exe'
if (!(Test-Path -LiteralPath $wix)) {
    dotnet tool install wix --tool-path $tools --version 5.0.2
    if ($LASTEXITCODE -ne 0) { throw 'WiX installation failed.' }
}
$icon = Join-Path $project 'assets\DesktopIconHider.ico'
$msi = Join-Path $work 'DesktopIconHider.msi'
& $wix build (Join-Path $PSScriptRoot 'DesktopIconHider.wxs') -arch x64 -dcl high -d "AppSource=$app" -d "Version=$version" -d "AppIcon=$icon" `
    -d "Runtime=$runtime" -intermediateFolder (Join-Path $work 'wix') -out $msi
if ($LASTEXITCODE -ne 0) { throw 'The MSI build failed.' }
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
$view = $database.OpenView('SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''')
$view.Execute(); $code = $view.Fetch().StringData(1); $view.Close()
foreach ($object in $view, $database, $installer) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }

# --- The setup EXE ---
$info = Join-Path $work 'ProductInfo.cs'
[IO.File]::WriteAllText($info, @"
using System.Reflection;
[assembly: AssemblyTitle("Desktop Icon Hider Setup")]
[assembly: AssemblyProduct("Desktop Icon Hider")]
[assembly: AssemblyVersion("$version.0")]
internal static class ProductInfo { internal const string Code = "$code"; }
"@)
$setup = Join-Path ([IO.Path]::GetFullPath($OutputFolder)) "DesktopIconHider-Setup-$version.exe"
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /warnaserror+ `
    "/out:$setup" "/win32icon:$icon" "/win32manifest:$(Join-Path $PSScriptRoot 'Setup.manifest')" "/resource:$msi,DesktopIconHider.msi" `
    "/resource:$icon,DesktopIconHider.ico" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    (Join-Path $PSScriptRoot 'Setup.cs') $info
if ($LASTEXITCODE -ne 0) { throw 'The setup build failed.' }
Write-Output ("{0} ({1:N1} MB, with .NET {2})" -f $setup, ((Get-Item -LiteralPath $setup).Length / 1MB), $net)
