# -Install: after a passing build, update the per-user install and its Desktop / Start menu shortcuts
#           (scripts\install-local.ps1). Off by default so agent builds never close the user's Muse.
param(
    [switch]$SkipSelfTest,
    [switch]$Install
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Dotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
if (-not (Test-Path $Dotnet)) {
    throw "Required .NET 8 SDK not found at $Dotnet. Install .NET 8 SDK first."
}

$Proj = Join-Path $Root "MuseDesktop.csproj"
$PublishDir = Join-Path $Root "publish-x64"

# Only a Muse started from publish-x64 locks the files we are about to replace; the installed copy
# (%LOCALAPPDATA%\Programs\MuseDesktop) keeps running, and --self-test does not need the single-instance lock.
Write-Host "[1/4] Stopping Muse.exe running from publish-x64..."
$publishPrefix = [IO.Path]::GetFullPath($PublishDir).TrimEnd('\') + '\'
Get-Process -Name Muse -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($publishPrefix, [StringComparison]::OrdinalIgnoreCase) } |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "[2/4] Building Release (win-x64)..."
& $Dotnet build $Proj -c Release -r win-x64 --no-restore
if ($LASTEXITCODE -ne 0) {
    & $Dotnet build $Proj -c Release -r win-x64
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "[3/4] Publishing self-contained win-x64 to publish-x64..."
& $Dotnet publish $Proj -c Release -r win-x64 --self-contained true --no-build -o $PublishDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipSelfTest) {
    Write-Host "[4/4] Running Muse.exe --self-test..."
    $Exe = Join-Path $PublishDir "Muse.exe"
    & $Exe --self-test | Out-Host
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($Install) {
    & (Join-Path $PSScriptRoot "install-local.ps1") -Source $PublishDir
}

Write-Host "DONE: $PublishDir\Muse.exe"
