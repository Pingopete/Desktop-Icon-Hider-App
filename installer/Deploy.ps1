<#
.SYNOPSIS
  Builds, packages, installs and restarts Desktop Icon Hider in one step.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File installer\Deploy.ps1
  Add -BuildOnly to build and verify everything without touching the installed copy.
#>
[CmdletBinding()]
param([switch]$BuildOnly)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $project 'DesktopIconHider.csproj'
$release = Join-Path $project 'bin\Release'
$work = Join-Path $project 'obj\deploy'
$upgradeCode = '{31203541-1316-4FE9-BB43-51A326D81E4B}'
$installFolder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Desktop Icon Hider'
$installedExe = Join-Path $installFolder 'DesktopIconHider.exe'
$journal = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) `
    "DesktopIconHider\taskbar-lease-$((Get-Process -Id $PID).SessionId).json"
$files = 'DesktopIconHider.exe', 'DesktopIconHider.dll', 'DesktopIconHider.deps.json', 'DesktopIconHider.runtimeconfig.json'

Add-Type -Namespace IconHiderDeploy -Name Identity -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int GetCurrentPackageFullName(ref int length, System.Text.StringBuilder name);
'@

function Step([string]$text) { Write-Output "[$((Get-Date).ToString('HH:mm:ss'))] $text" }

function Get-Installed {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    foreach ($code in @($installer.RelatedProducts($upgradeCode))) {
        [pscustomobject]@{
            Code    = $code
            Version = [version]$installer.ProductInfo($code, 'VersionString')
            Package = $installer.ProductInfo($code, 'LocalPackage')
        }
    }
}

# Wrap every call in @(): PowerShell 5.1 gives a single CIM instance no Count.
function Get-AppProcess {
    $session = (Get-Process -Id $PID).SessionId
    Get-CimInstance Win32_Process -Filter "Name='DesktopIconHider.exe' AND SessionId=$session"
}

function Test-SameFiles([string]$left, [string]$right) {
    foreach ($file in $files) {
        $a = Join-Path $left $file; $b = Join-Path $right $file
        if (!(Test-Path -LiteralPath $a) -or !(Test-Path -LiteralPath $b) -or
            (Get-FileHash -LiteralPath $a).Hash -ne (Get-FileHash -LiteralPath $b).Hash) { return $false }
    }
    return $true
}

function Invoke-Msi([string]$action, [string]$log) {
    # REBOOT: never restart Windows. MSIRESTARTMANAGERCONTROL: never close programs on our behalf.
    $line = "$action /qn /norestart /l*v `"$log`" REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=Disable"
    for ($attempt = 1; ; $attempt++) {
        $run = Start-Process "$env:windir\System32\msiexec.exe" -ArgumentList $line -Wait -PassThru -WindowStyle Hidden
        if ($run.ExitCode -ne 1618 -or $attempt -ge 6) { break } # Another installation is running.
        Start-Sleep -Seconds 5
    }
    if ($run.ExitCode -ne 0) { throw "msiexec returned $($run.ExitCode) for $action. See $log" }
}

function Request-Exit([string]$exe) {
    if (@(Get-AppProcess).Count -eq 0) { return }
    $ask = Start-Process -FilePath $exe -ArgumentList '--exit' -Wait -PassThru
    if ($ask.ExitCode -eq 4) {
        throw 'The running copy cannot be closed by --exit (it is an older version or runs as administrator). Choose Exit in its tray menu, then deploy again.'
    }
    if ($ask.ExitCode -ne 0) { throw "The running copy did not close in time (code $($ask.ExitCode)). Nothing was installed, but it may still close later. Start it again if it does." }
    # The taskbar watchdog runs from the same EXE and finishes shortly after the app.
    for ($i = 0; $i -lt 100 -and @(Get-AppProcess).Count -gt 0; $i++) { Start-Sleep -Milliseconds 100 }
    if (@(Get-AppProcess).Count -gt 0) { throw 'A Desktop Icon Hider process is still running after its exit. Nothing was installed.' }
    if (Test-Path -LiteralPath $journal) {
        Write-Warning 'The taskbar was not fully restored. The next start retries it from the rollback record.'
    }
}

function Start-FromDesktop([string]$exe) {
    # Explorer starts the app, as it would from the Start menu. A child of this shell would inherit
    # the shell's environment and job object, and would run elevated whenever this shell does.
    $handle = 0
    $desktop = (New-Object -ComObject Shell.Application).Windows().FindWindowSW(0, $null, 8, [ref]$handle, 1)
    if ($null -eq $desktop) { throw 'Explorer has no desktop window, so the app was not started. Open it from the Start menu.' }
    $desktop.Document.Application.ShellExecute($exe, '', (Split-Path -Parent $exe), 'open', 1)
}

function Get-MainProcess([string]$exe) {
    Get-AppProcess | Where-Object { $_.ExecutablePath -eq $exe -and $_.CommandLine -notmatch '--(restore-taskbar|exit)' }
}

function Confirm-Running([string]$exe, [bool]$expectExitSupport = $true) {
    # The exit event exists once the app owns its mutex and has finished its startup code.
    for ($i = 0; $i -lt 100; $i++) {
        $main = @(Get-MainProcess $exe)
        $signal = $null
        $ready = !$expectExitSupport -or
            [Threading.EventWaitHandle]::TryOpenExisting('Local\DesktopIconHider.Exit', [ref]$signal)
        if ($signal) { $signal.Dispose() }
        if ($main.Count -eq 1 -and $ready) { break }
        Start-Sleep -Milliseconds 100
    }
    if ($main.Count -ne 1 -or !$ready) { throw 'The app did not finish starting within 10 seconds.' }
    Start-Sleep -Seconds 5
    if (!(Get-Process -Id $main[0].ProcessId -ErrorAction Ignore)) { throw 'The app stopped within 5 seconds of starting.' }
    return $main[0].ProcessId
}

# --- Build and verify. Nothing outside the project changes in this part. ---
$installed = @(Get-Installed | Sort-Object Version -Descending)
$text = [IO.File]::ReadAllText($projectFile)
$match = [regex]::Match($text, '<Version>(\d+\.\d+\.\d+)</Version>')
if (!$match.Success) { throw 'DesktopIconHider.csproj needs a three-part <Version>.' }
$version = [version]$match.Groups[1].Value
if ($installed.Count -and $version -le $installed[0].Version) {
    # Windows Installer only replaces a lower version, and it ignores a fourth part.
    $current = $installed[0].Version
    $version = [version]::new($current.Major, $current.Minor, $current.Build + 1)
    $text = $text.Remove($match.Index, $match.Length).Insert($match.Index, "<Version>$version</Version>")
    $bytes = [IO.File]::ReadAllBytes($projectFile)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    [IO.File]::WriteAllText($projectFile, $text, (New-Object Text.UTF8Encoding $bom))
}

Step "Building $version"
$build = Join-Path $work 'app'
if (Test-Path -LiteralPath $build) { Remove-Item -LiteralPath $build -Recurse -Force }
New-Item -ItemType Directory -Path $build, $release -Force | Out-Null
Push-Location $project # global.json here selects the .NET 8 SDK.
try {
    & dotnet build $projectFile -c Release -p:EnableNativeTaskbarFade=true -o $build -nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
}
finally { Pop-Location }
$built = [version](Get-Item -LiteralPath (Join-Path $build 'DesktopIconHider.exe')).VersionInfo.FileVersion
if ($built.ToString(3) -ne "$version") { throw "Built $built instead of $version." }

$msi = Join-Path $release "DesktopIconHider-$version-x64.msi"
& (Join-Path $PSScriptRoot 'Build-Installer.ps1') -AppSource $build -OutputPath $msi | Out-Null
# A separate process, so its open handle on the MSI is gone before the installation.
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Verify-Installer.ps1') -InstallerPath $msi -AppSource $build
if ($LASTEXITCODE -ne 0) { throw 'The installer did not pass verification.' }

$zip = Join-Path $release "DesktopIconHider-$version.zip"
Compress-Archive -LiteralPath ($files | ForEach-Object { Join-Path $build $_ }) -DestinationPath $zip -Force
Step "Packaged $msi"
if ($BuildOnly) { return }

# --- Replace the installed copy. ---
$length = 0
if ([IconHiderDeploy.Identity]::GetCurrentPackageFullName([ref]$length, $null) -ne 15700) {
    throw 'This shell runs inside a packaged (MSIX) app, which can redirect AppData and HKCU. Run Deploy.ps1 from a normal PowerShell window.'
}
$previous = $null
if ($installed.Count) {
    # Windows keeps the full MSI, but deletes it once the product is replaced.
    $previous = Join-Path $work "previous-$($installed[0].Version).msi"
    Copy-Item -LiteralPath $installed[0].Package -Destination $previous -Force
}
$runningExe = @(Get-AppProcess | Where-Object { $_.CommandLine -notmatch '--(restore-taskbar|exit)' } |
    ForEach-Object { $_.ExecutablePath }) | Select-Object -First 1
Step 'Closing the running copy'
try { Request-Exit (Join-Path $build 'DesktopIconHider.exe') }
catch {
    $failure = $_
    if ($runningExe -and !@(Get-MainProcess $runningExe).Count) {
        try { Start-FromDesktop $runningExe; Write-Warning 'The app had closed, so it was started again.' }
        catch { Write-Warning "The app has closed and was not started again: $_" }
    }
    throw $failure
}

$started = $false
try {
    Step "Installing $version"
    Invoke-Msi "/i `"$msi`"" (Join-Path $work "install-$version.log")
    $now = @(Get-Installed)
    if ($now.Count -ne 1 -or $now[0].Version -ne $version) { throw "Windows lists $($now.Version -join ', ') after installing $version." }
    if (!(Test-SameFiles $build $installFolder)) { throw 'The installed files differ from the build.' }

    Step 'Starting it'
    $started = $true
    Start-FromDesktop $installedExe
    $id = Confirm-Running $installedExe
}
catch {
    $failure = $_
    Write-Warning "Deployment failed: $failure"
    try {
        if ($started) {
            foreach ($own in @(Get-MainProcess $installedExe)) {
                try { Request-Exit (Join-Path $build 'DesktopIconHider.exe') }
                catch { Get-MainProcess $installedExe | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
            }
        }
        # The watchdog runs from the installed EXE, restores the taskbar and may outlive a crashed app.
        for ($i = 0; $i -lt 150 -and @(Get-AppProcess).Count -gt 0; $i++) { Start-Sleep -Milliseconds 100 }
        if (@(Get-AppProcess).Count -gt 0) { throw 'A Desktop Icon Hider process is still running, so the previous version was not put back.' }
        $now = @(Get-Installed)
        if ($previous -and !($now.Count -eq 1 -and $now[0].Version -eq $installed[0].Version)) {
            # An older MSI refuses to replace a newer version, so remove the new one first.
            foreach ($product in $now) { Invoke-Msi "/x $($product.Code)" (Join-Path $work 'rollback-remove.log') }
            Invoke-Msi "/i `"$previous`"" (Join-Path $work 'rollback-install.log')
        }
        if ($previous) {
            if ($runningExe) {
                Start-FromDesktop $runningExe
                [void](Confirm-Running $runningExe $false)
                Write-Warning "Version $($installed[0].Version) is installed again and $runningExe is running."
            }
            else { Write-Warning "Version $($installed[0].Version) is installed again. Nothing was running before, so nothing was started." }
        }
        elseif ($now.Count) {
            foreach ($product in $now) { Invoke-Msi "/x $($product.Code)" (Join-Path $work 'rollback-remove.log') }
            Write-Warning 'No earlier version was installed, so the failed version was removed. Nothing is installed now.'
        }
    }
    catch { Write-Warning "Rollback failed too: $_" }
    throw "Version $version was not deployed. $failure"
}

# The portable copy is locked only while it runs, and the installed copy is the one running now.
$portable = Join-Path $release 'TestBuild'
try {
    Expand-Archive -LiteralPath $zip -DestinationPath $portable -Force
    if (!(Test-SameFiles $build $portable)) { throw 'its files differ from the ZIP' }
}
catch { Write-Warning "TestBuild was not refreshed: $_" }
Step "Done. Desktop Icon Hider $version is running (process $id) from $installedExe"
