# QuickDrop Release Packaging Script (Windows x64)
# Produces both Self-Contained and Framework-Dependent Release Binaries

$ErrorActionPreference = "Stop"

# Ensure .NET 10 SDK is in PATH
$dotnetDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
if (Test-Path $dotnetDir) {
    $env:PATH = "$dotnetDir;$env:PATH"
}

$desktopDir = $PSScriptRoot
$projectPath = Join-Path $desktopDir "QuickDrop.Desktop\QuickDrop.Desktop.csproj"
$publishRoot = Join-Path $desktopDir "publish"

if (Test-Path $publishRoot) {
    Remove-Item $publishRoot -Recurse -Force
}

$selfContainedOut = Join-Path $publishRoot "self-contained"
$frameworkDepOut = Join-Path $publishRoot "framework-dependent"

Write-Output "=========================================================="
Write-Output "       QuickDrop Windows x64 Release Publishing            "
Write-Output "=========================================================="
Write-Output "Target Project: $projectPath"
Write-Output ""

# 1. Publish Self-Contained Win-x64 (Zero .NET runtime required on target machine)
Write-Output "[1/2] Building Self-Contained Single-File Release (win-x64)..."
dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $selfContainedOut

if ($LASTEXITCODE -ne 0) {
    Write-Error "Self-contained publish failed with code $LASTEXITCODE"
    exit $LASTEXITCODE
}

$scExe = Join-Path $selfContainedOut "QuickDrop.exe"
$scSizeMB = [Math]::Round((Get-Item $scExe).Length / 1MB, 2)
Write-Output "   ✓ Self-Contained Release created: $scExe ($scSizeMB MB)"
Write-Output ""

# 2. Publish Framework-Dependent Win-x64 (Compact binary for systems with .NET 10 installed)
Write-Output "[2/2] Building Framework-Dependent Single-File Release (win-x64)..."
dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $frameworkDepOut

if ($LASTEXITCODE -ne 0) {
    Write-Error "Framework-dependent publish failed with code $LASTEXITCODE"
    exit $LASTEXITCODE
}

$fdExe = Join-Path $frameworkDepOut "QuickDrop.exe"
$fdSizeMB = [Math]::Round((Get-Item $fdExe).Length / 1MB, 2)
Write-Output "   ✓ Framework-Dependent Release created: $fdExe ($fdSizeMB MB)"
Write-Output ""

Write-Output "=========================================================="
Write-Output "                 Publishing Complete!                     "
Write-Output "=========================================================="
Write-Output "1. Self-Contained:       $scSizeMB MB  -> $scExe"
Write-Output "2. Framework-Dependent:  $fdSizeMB MB  -> $fdExe"
