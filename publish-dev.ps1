<#
.SYNOPSIS
    Builds Clicky into dist\Clicky so it can be started by double-clicking.

.DESCRIPTION
    Publishes a self-contained build (no .NET install needed) to
    dist\Clicky\Clicky.App.exe. A folder build rather than a single file: the
    local speech engine (Whisper) loads native libraries from runtimes\ next
    to the exe. The build stays inside the repo so Clicky finds its agent
    tools (hermes-clicky-plugin\clicky_mcp.py).

.PARAMETER Shortcuts
    Also create "Clicky Claude" shortcuts in the Start menu and on the Desktop.

.PARAMETER Launch
    Start Clicky after publishing.

.PARAMETER Pull
    First fast-forward the checkout from its upstream branch (git pull --ff-only).
    Clicky's dev auto-updater runs the script this way.

.NOTES
    The new build goes into dist\Clicky.staging first; the running copy is stopped
    and replaced only after the build succeeded, so a broken commit never leaves you
    without a working Clicky. dist\Clicky\build-commit.txt records the commit the
    build came from (the auto-updater compares it with HEAD).

.EXAMPLE
    .\publish-dev.ps1 -Shortcuts -Launch
#>
param(
    [switch]$Shortcuts,
    [switch]$Launch,
    [switch]$Pull
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$publishDir = Join-Path $repoRoot "dist\Clicky"
Set-Location $repoRoot

$stagingDir = Join-Path $repoRoot "dist\Clicky.staging"
$failedFile = Join-Path $repoRoot "dist\update-failed.txt"

if ($Pull)
{
    & git -C $repoRoot pull --ff-only --quiet
    if ($LASTEXITCODE -ne 0) { throw "git pull --ff-only failed with exit code $LASTEXITCODE" }
}
$commit = (& git -C $repoRoot rev-parse HEAD 2>$null)

if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }

& dotnet publish "windows/src/Clicky.App/Clicky.App.csproj" `
    -c Release -r win-x64 --self-contained true -p:DebugType=none -o $stagingDir
if ($LASTEXITCODE -ne 0)
{
    # Remember the commit so the auto-updater doesn't rebuild it again and again.
    New-Item -ItemType Directory -Force (Split-Path $failedFile) | Out-Null
    if ($commit) { Set-Content -Path $failedFile -Value $commit -Encoding ascii }
    if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force -ErrorAction SilentlyContinue }
    throw "dotnet publish failed with exit code $LASTEXITCODE (the installed Clicky was left as it was)"
}
if ($commit) { Set-Content -Path (Join-Path $stagingDir "build-commit.txt") -Value $commit -Encoding ascii }
if (Test-Path $failedFile) { Remove-Item $failedFile -Force }

# A running Clicky locks its files: stop it only now that the new build is ready.
Get-Process Clicky.App -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
foreach ($i in 1..20)
{
    if (-not (Get-Process Clicky.App -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
Start-Sleep -Milliseconds 300

if (Test-Path $publishDir)
{
    foreach ($i in 1..10)
    {
        try { Remove-Item $publishDir -Recurse -Force -ErrorAction Stop; break }
        catch { if ($i -eq 10) { throw } Start-Sleep -Milliseconds 500 }
    }
}
Move-Item $stagingDir $publishDir

$exe = Join-Path $publishDir "Clicky.App.exe"
$version = (Get-Item $exe).VersionInfo.ProductVersion
Write-Host "Published Clicky Claude $version to $exe"

if ($Shortcuts)
{
    $shell = New-Object -ComObject WScript.Shell
    $targets = @(
        (Join-Path ([Environment]::GetFolderPath("Programs")) "Clicky Claude.lnk"),
        (Join-Path ([Environment]::GetFolderPath("Desktop")) "Clicky Claude.lnk")
    )
    foreach ($path in $targets)
    {
        $link = $shell.CreateShortcut($path)
        $link.TargetPath = $exe
        $link.WorkingDirectory = $publishDir
        $link.IconLocation = "$exe,0"
        $link.Description = "Clicky Claude - learn and troubleshoot with Claude on your screen (Ctrl+Alt to talk, Ctrl+Alt+Space to type)"
        $link.Save()
        Write-Host "Shortcut: $path"
    }

    # Shortcuts from before the rename point at the same exe; remove them so there's one entry.
    foreach ($old in @(
        (Join-Path ([Environment]::GetFolderPath("Programs")) "Clicky.lnk"),
        (Join-Path ([Environment]::GetFolderPath("Desktop")) "Clicky.lnk")))
    {
        if (Test-Path $old) { Remove-Item $old; Write-Host "Removed old shortcut: $old" }
    }
}

if ($Launch)
{
    Start-Process -FilePath $exe -WorkingDirectory $publishDir
}
