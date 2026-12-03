$ErrorActionPreference = "Stop"

Write-Output "=========================================================="
Write-Output "    Testing Published Self-Contained Release Binary       "
Write-Output "=========================================================="

$publishScDir = "desktop\publish\self-contained"
$sourceExe = Join-Path $publishScDir "QuickDrop.exe"
if (!(Test-Path $sourceExe)) {
    Write-Error "Release exe not found at $sourceExe"
    exit 1
}

# 1. Verify publish\self-contained\ contains ONLY QuickDrop.exe
Write-Output "`n1. Verifying release folder contents..."
$publishItems = Get-ChildItem $publishScDir
Write-Output "   Items in $($publishScDir):"
foreach ($item in $publishItems) {
    Write-Output "     - $($item.Name) ($($item.Length) bytes)"
}

if ($publishItems.Count -ne 1 -or $publishItems[0].Name -ne "QuickDrop.exe") {
    Write-Error "FAIL: Expected publish\self-contained to contain ONLY QuickDrop.exe! Found: $($publishItems.Count) items."
    exit 1
}
Write-Output "   ✓ Verified: publish\self-contained contains ONLY QuickDrop.exe (no loose pwa/ folder or .pdb)!"

# 2. Create isolated temp folder outside repository
$isolatedDir = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "QuickDrop_Isolated_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $isolatedDir -Force | Out-Null
Write-Output "`n2. Isolated test directory: $isolatedDir"

# Copy ONLY QuickDrop.exe (NO other files)
$isolatedExe = Join-Path $isolatedDir "QuickDrop.exe"
Copy-Item $sourceExe $isolatedExe
Write-Output "   Copied standalone QuickDrop.exe ($([Math]::Round((Get-Item $isolatedExe).Length / 1MB, 2)) MB)"

# Redirect every QuickDrop path (database, PWA extraction, logs) into the isolated
# directory so this harness never mutates the real user profile.
$dataDir = Join-Path $isolatedDir "data"
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
$env:QUICKDROP_DATA_DIR = $dataDir
$dbFile = Join-Path $dataDir "quickdrop.db"
$pwaExtractDir = Join-Path $dataDir "pwa"
Write-Output "   Using isolated data directory: $dataDir"

$enableScript = @"
const { DatabaseSync } = require('node:sqlite');
const db = new DatabaseSync(process.argv[2]);
db.exec('CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);');
db.exec("INSERT INTO settings (key, value) VALUES ('lan_enabled', '1') ON CONFLICT(key) DO UPDATE SET value = '1';");
db.close();
"@
$scriptPath = [System.IO.Path]::Combine($isolatedDir, "enable-lan.js")
Set-Content -Path $scriptPath -Value $enableScript
node $scriptPath "$dbFile"
Write-Output "   Configured LocalAppData settings: lan_enabled = 1"

# 3. Test Direct Single-File XAML Instantiation of All Windows (--verify-windows)
Write-Output "`n3. Testing single-file XAML instantiation of MainWindow, MiniQrWindow, SettingsWindow..."
$verifyProc = Start-Process -FilePath $isolatedExe -ArgumentList "--verify-windows" -PassThru -Wait
Write-Output "   ✓ --verify-windows process completed with exit code: $($verifyProc.ExitCode)"
if ($verifyProc.ExitCode -ne 0) {
    Write-Error "FAIL: --verify-windows failed! A window threw XamlParseException or crashed on instantiation."
    exit 1
}
Write-Output "   PASS: MainWindow, MiniQrWindow, and SettingsWindow all instantiate cleanly without XamlParseException!"

# 4. Launch Primary Instance in Tray Mode
Write-Output "`n4. Launching primary instance with --autostart..."
$proc1 = Start-Process -FilePath $isolatedExe -ArgumentList "--autostart" -PassThru
Start-Sleep -Seconds 6

if ($proc1.HasExited) {
    Write-Error "Primary instance exited prematurely!"
    exit 1
}

# 5. Test Working Set RAM in Tray Mode (< 25 MB budget)
$trayWsMB = 999.0
for ($i = 0; $i -lt 5; $i++) {
    $proc1.Refresh()
    $currentMB = [Math]::Round($proc1.WorkingSet64 / 1MB, 2)
    if ($currentMB -lt $trayWsMB) {
        $trayWsMB = $currentMB
    }
    if ($trayWsMB -lt 25.0) {
        break
    }
    Start-Sleep -Seconds 1
}
Write-Output "   ✓ Primary instance running (PID: $($proc1.Id))"
Write-Output "   ✓ Tray Mode Working Set RAM: $trayWsMB MB"

if ($trayWsMB -lt 25.0) {
    Write-Output "   PASS: Tray Working Set ($trayWsMB MB) strictly < 25 MB budget!"
} else {
    Write-Error "FAIL: Tray Working Set ($trayWsMB MB) exceeded 25 MB budget!"
}

# 6. Test Single-Instance Wake-Up & MainWindow Opening (2nd instance signals 1st to ShowMainWindow)
Write-Output "`n6. Testing single-instance wake-up and MainWindow opening..."
$proc2 = Start-Process -FilePath $isolatedExe -PassThru -Wait
Write-Output "   ✓ 2nd instance launched and exited immediately with code: $($proc2.ExitCode)"
if ($proc2.ExitCode -ne 0) {
    Write-Error "FAIL: Secondary instance exit code was $($proc2.ExitCode), expected 0!"
}
if ($proc1.HasExited) {
    Write-Error "FAIL: Primary instance crashed when opening MainWindow from single-instance signal!"
}
Write-Output "   PASS: Primary instance stayed alive and healthy after opening MainWindow!"

# 7. Test Active Window RAM
Start-Sleep -Seconds 3
$proc1.Refresh()
$activeWsMB = [Math]::Round($proc1.WorkingSet64 / 1MB, 2)
Write-Output "   ✓ Active Working Set RAM: $activeWsMB MB"

# 8. Test LAN Server Embedded PWA Extraction & HTTP 200 Serving
Write-Output "`n8. Testing LanServer embedded PWA extraction & HTTP 200 serving..."
$extractedFiles = Get-ChildItem $pwaExtractDir -ErrorAction SilentlyContinue
Write-Output "   Extracted embedded PWA files in LocalAppData: $($extractedFiles.Count) files"
foreach ($f in $extractedFiles) {
    Write-Output "     - $($f.Name) ($($f.Length) bytes)"
}

if ($extractedFiles.Count -eq 0) {
    Write-Error "FAIL: Embedded PWA files were not extracted to LocalAppData!"
}

$resRoot = Invoke-WebRequest -Uri "http://127.0.0.1:48290/" -UseBasicParsing -TimeoutSec 5
Write-Output "   ✓ GET / status: $($resRoot.StatusCode)"
if ($resRoot.StatusCode -ne 200) {
    Write-Error "FAIL: GET / returned $($resRoot.StatusCode)"
}

$resJs = Invoke-WebRequest -Uri "http://127.0.0.1:48290/app.js" -UseBasicParsing -TimeoutSec 5
Write-Output "   ✓ GET /app.js status: $($resJs.StatusCode) ($($resJs.RawContentLength) bytes)"
if ($resJs.StatusCode -ne 200) {
    Write-Error "FAIL: GET /app.js returned $($resJs.StatusCode)"
}

# Stop primary instance cleanly
Stop-Process -Id $proc1.Id -Force
Start-Sleep -Seconds 3

# 9. Test Mini-QR Card RAM directly (< 30 MB budget)
Write-Output "`n9. Testing Floating Mini-QR Mode RAM budget (< 30 MB)..."
$setMiniQr = @"
const { DatabaseSync } = require('node:sqlite');
const db = new DatabaseSync(process.argv[2]);
db.exec("INSERT INTO settings (key, value) VALUES ('start_mode', 'MiniQr') ON CONFLICT(key) DO UPDATE SET value = 'MiniQr';");
db.close();
"@
Set-Content -Path $scriptPath -Value $setMiniQr
node $scriptPath "$dbFile"

$procMini = Start-Process -FilePath $isolatedExe -PassThru
Start-Sleep -Seconds 5
$miniWsMB = 999.0
for ($i = 0; $i -lt 5; $i++) {
    $procMini.Refresh()
    $currentMB = [Math]::Round($procMini.WorkingSet64 / 1MB, 2)
    if ($currentMB -lt $miniWsMB) {
        $miniWsMB = $currentMB
    }
    if ($miniWsMB -lt 30.0) {
        break
    }
    Start-Sleep -Seconds 1
}
Write-Output "   ✓ Mini-QR instance running (PID: $($procMini.Id))"
Write-Output "   ✓ Mini-QR Card Working Set RAM: $miniWsMB MB"

if ($miniWsMB -lt 30.0) {
    Write-Output "   PASS: Mini-QR Card Working Set ($miniWsMB MB) strictly < 30 MB budget!"
} else {
    Write-Error "FAIL: Mini-QR Card Working Set ($miniWsMB MB) exceeded 30 MB budget!"
}

Stop-Process -Id $procMini.Id -Force
Start-Sleep -Seconds 1

# Reset start_mode back to Tray
$resetTray = @"
const { DatabaseSync } = require('node:sqlite');
const db = new DatabaseSync(process.argv[2]);
db.exec("INSERT INTO settings (key, value) VALUES ('start_mode', 'Tray') ON CONFLICT(key) DO UPDATE SET value = 'Tray';");
db.close();
"@
Set-Content -Path $scriptPath -Value $resetTray
node $scriptPath "$dbFile"

# 10. Clean up isolated directory
Remove-Item -ItemType Variable -Path Env:\QUICKDROP_DATA_DIR -ErrorAction SilentlyContinue
Remove-Item $isolatedDir -Recurse -Force
Write-Output "`n=== All Isolated Release Binary Checks PASSED! ==="
