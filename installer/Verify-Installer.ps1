[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$InstallerPath,
    [Parameter(Mandatory)]
    [string]$AppSource,
    [string]$WixPath
)

$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $InstallerPath).Path
$compiled = (Resolve-Path -LiteralPath $AppSource).Path
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($msi, 0)

function Read-InstallerRow([string]$query, [int]$columns) {
    $view = $db.OpenView($query)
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
