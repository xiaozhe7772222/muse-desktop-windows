<#
.SYNOPSIS
    Installs the current publish-x64 build for this Windows user and adds Desktop / Start menu shortcuts.

.DESCRIPTION
    Copies publish-x64 to %LOCALAPPDATA%\Programs\MuseDesktop (no administrator rights needed) and
    creates "Muse.lnk" on the Desktop and in the Start menu, using the icon embedded in Muse.exe.
    Run it again after a new build to update: a Muse started from the installed copy is asked to
    quit first (Muse.exe --exit), then closed by force if it has not exited after 10 seconds.
    User data in %LOCALAPPDATA%\MuseDesktop (settings, sign-in profiles) is never touched.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\install-local.ps1 -Launch
#>
param(
    [string]$Source = "",
    [string]$Target = (Join-Path $env:LOCALAPPDATA "Programs\MuseDesktop"),
    [switch]$NoDesktopShortcut,
    [switch]$Launch
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
if (-not $Source) { $Source = Join-Path $Root "publish-x64" }

$sourceExe = Join-Path $Source "Muse.exe"
if (-not (Test-Path $sourceExe)) {
    throw "No build at $sourceExe. Run scripts\build-and-test.ps1 first."
}

$Target = [IO.Path]::GetFullPath($Target).TrimEnd('\')
$installedExe = Join-Path $Target "Muse.exe"
if ((Test-Path $Target) -and (Get-ChildItem -LiteralPath $Target -Force | Select-Object -First 1) -and -not (Test-Path $installedExe)) {
    throw "$Target already holds other files and no Muse.exe; refusing to mirror over it."
}

# 1. Close a Muse running from the installed copy (a dev build elsewhere is left alone).
$targetPrefix = $Target + '\'
$running = @(Get-Process -Name Muse -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($targetPrefix, [StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) {
    Write-Host "[1/3] Asking the running installed Muse to quit..."
    & $installedExe --exit
    foreach ($proc in $running) {
        if (-not $proc.WaitForExit(10000)) {
            Write-Host "      still running after 10 s, closing pid $($proc.Id)"
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
    }
} else {
    Write-Host "[1/3] No installed Muse running."
}

# 2. Mirror the build into the install folder.
Write-Host "[2/3] Copying $Source -> $Target"
New-Item -ItemType Directory -Force -Path $Target | Out-Null
robocopy $Source $Target /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

# 3. Shortcuts with the icon embedded in Muse.exe.
Write-Host "[3/3] Creating shortcuts"
$shell = New-Object -ComObject WScript.Shell
$shortcutPaths = @()
if (-not $NoDesktopShortcut) { $shortcutPaths += Join-Path ([Environment]::GetFolderPath('Desktop')) "Muse.lnk" }
$shortcutPaths += Join-Path ([Environment]::GetFolderPath('Programs')) "Muse.lnk"
foreach ($path in $shortcutPaths) {
    $lnk = $shell.CreateShortcut($path)
    $lnk.TargetPath = $installedExe
    $lnk.WorkingDirectory = $Target
    $lnk.IconLocation = "$installedExe,0"
    $lnk.Description = "Muse Desktop for Windows"
    $lnk.Save()
    Write-Host "      $path"
}

$version = (Get-Item $installedExe).VersionInfo.FileVersion
Write-Host "Installed Muse $version to $Target"
if ($Launch) { Start-Process -FilePath $installedExe -WorkingDirectory $Target }
