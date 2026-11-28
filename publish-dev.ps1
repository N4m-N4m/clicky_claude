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

.EXAMPLE
    .\publish-dev.ps1 -Shortcuts -Launch
#>
param(
    [switch]$Shortcuts,
    [switch]$Launch
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$publishDir = Join-Path $repoRoot "dist\Clicky"
Set-Location $repoRoot

# A running Clicky locks its files.
Get-Process Clicky.App -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

& dotnet publish "windows/src/Clicky.App/Clicky.App.csproj" `
    -c Release -r win-x64 --self-contained true -p:DebugType=none -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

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
