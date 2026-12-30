[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$InstallerPath,
    [Parameter(Mandatory)]
    [string]$AppSource,
    [string]$WixPath,
    [string]$PreviousInstallerPath
)

$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $InstallerPath).Path
$compiled = (Resolve-Path -LiteralPath $AppSource).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($msi, 0)

function Read-InstallerRow([string]$query, [int]$columns, $source = $db) {
    $view = $source.OpenView($query)
    try {
        [void]$view.Execute()
        $row = $view.Fetch()
        if (!$row) { throw "Installer metadata is missing for $query" }
        return @(1..$columns | ForEach-Object { $row.StringData($_) })
    }
    finally { [void]$view.Close() }
}

$startup = Read-InstallerRow 'SELECT `Root`, `Key`, `Name`, `Value` FROM `Registry` WHERE `Name` = ''Desktop Icon Hider''' 4
if ($startup[0] -ne '1' -or $startup[1] -ne 'Software\Microsoft\Windows\CurrentVersion\Run' -or
    $startup[2] -ne 'Desktop Icon Hider' -or $startup[3] -ne '"[#AppExe]"') {
    throw 'The per-user Startup Apps entry did not match.'
}
$shortcut = Read-InstallerRow 'SELECT `Directory_`, `Name`, `Target` FROM `Shortcut` WHERE `Shortcut` = ''StartMenuShortcut''' 3
if ($shortcut[0] -ne 'ProgramMenuFolder' -or $shortcut[1] -notmatch 'Desktop Icon Hider$' -or $shortcut[2] -ne '[#AppExe]') {
    throw 'The Start menu shortcut did not match.'
}
$directory = @(Read-InstallerRow 'SELECT `Directory_Parent` FROM `Directory` WHERE `Directory` = ''UserPrograms''' 1)
if ($directory[0] -ne 'LocalAppDataFolder') { throw 'The install directory is not per-user.' }
Write-Output 'Verified the per-user install directory, Start menu shortcut and Startup Apps registration.'

$family = @(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''UpgradeCode''' 1)[0]
$version = [version]@(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductVersion''' 1)[0]
$appVersion = [version]((Get-Item -LiteralPath (Join-Path $compiled 'DesktopIconHider.dll')).VersionInfo.FileVersion)
if ($version.ToString(3) -ne $appVersion.ToString(3)) { throw 'The installer and the assembly have different versions.' }

$upgrade = @(Read-InstallerRow 'SELECT `UpgradeCode`, `VersionMin`, `VersionMax`, `Attributes` FROM `Upgrade` WHERE `ActionProperty` = ''WIX_UPGRADE_DETECTED''' 4)
if ($upgrade[0] -ne $family -or $upgrade[1] -or [version]$upgrade[2] -ne $version -or
    (([int]$upgrade[3]) -band 514) -ne 512) { # VersionMaxInclusive without OnlyDetect.
    throw 'The installer must replace the same and earlier versions in its upgrade family.'
}
$detect = [int]@(Read-InstallerRow 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''FindRelatedProducts''' 1)[0]
$initialize = [int]@(Read-InstallerRow 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''InstallInitialize''' 1)[0]
$remove = [int]@(Read-InstallerRow 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''RemoveExistingProducts''' 1)[0]
$install = [int]@(Read-InstallerRow 'SELECT `Sequence` FROM `InstallExecuteSequence` WHERE `Action` = ''InstallFiles''' 1)[0]
if ($detect -ge $remove -or $initialize -ge $remove -or $remove -ge $install) {
    throw 'The upgrade must detect the previous installation and replace it within the install transaction.'
}
if ($PreviousInstallerPath) {
    $prior = $installer.OpenDatabase((Resolve-Path -LiteralPath $PreviousInstallerPath).Path, 0)
    $priorFamily = @(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''UpgradeCode''' 1 $prior)[0]
    $priorVersion = [version]@(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductVersion''' 1 $prior)[0]
    $priorProduct = @(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''' 1 $prior)[0]
    $product = @(Read-InstallerRow 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''' 1)[0]
    if ($priorFamily -ne $family -or $priorVersion -ge $version -or $priorProduct -eq $product) {
        throw 'The previous installer would not be detected as an older installation.'
    }
    Write-Output "Verified the MSI upgrade path against version $priorVersion."
}

# Read the embedded cabinet without running an install or changing settings.
$project = Split-Path -Parent $PSScriptRoot
if (!$WixPath) {
    $WixPath = Join-Path $project 'obj\installer-tools\wix.exe'
}
$image = Join-Path $project ('obj\installer-verify\' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $image -Force | Out-Null
& $WixPath msi decompile -x $image -intermediateFolder $image -out (Join-Path $image 'installer.wxs') $msi
if ($LASTEXITCODE -ne 0) { throw 'Installer payload extraction failed.' }
$paths = Get-ChildItem -LiteralPath $image -Recurse -File
foreach ($entry in @(
    @{ Id = 'AppExe'; Name = 'DesktopIconHider.exe' }
    @{ Id = 'AppDll'; Name = 'DesktopIconHider.dll' }
    @{ Id = 'AppDeps'; Name = 'DesktopIconHider.deps.json' }
    @{ Id = 'AppRuntime'; Name = 'DesktopIconHider.runtimeconfig.json' }
)) {
    $payload = @($paths | Where-Object Name -EQ $entry.Id)
    if ($payload.Count -ne 1 -or
        (Get-FileHash -LiteralPath $payload[0].FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $compiled $entry.Name)).Hash) {
        throw "Installer payload mismatch for $($entry.Name)"
    }
}
Write-Output 'All four files extracted from the MSI match the portable build.'
