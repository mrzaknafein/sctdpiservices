$ErrorActionPreference = "Stop"

$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ExePath = Join-Path $ProjectDir "sctdpiservices.exe"

Write-Host "=== 1. Executable & File Integrity ==="
if (-not (Test-Path $ExePath)) { throw "Missing executable: $ExePath" }
if (-not (Test-Path (Join-Path $ProjectDir "config.json"))) { throw "Missing config.json" }
if (-not (Test-Path (Join-Path $ProjectDir "app.manifest"))) { throw "Missing app.manifest" }
Write-Host "[PASS] Core project files present."

Write-Host "`n=== 2. Running Process & Parent Ownership ==="
$trayProcs = @(Get-CimInstance Win32_Process -Filter "Name='sctdpiservices.exe'")
if ($trayProcs.Count -ne 1) {
    throw "Expected exactly 1 sctdpiservices.exe process, found $($trayProcs.Count)"
}
$trayPid = $trayProcs[0].ProcessId
Write-Host "[PASS] Single sctdpiservices.exe running (PID: $trayPid, Session: $($trayProcs[0].SessionId))"

$dpiProcs = @(Get-CimInstance Win32_Process -Filter "Name='goodbyedpi.exe'")
if ($dpiProcs.Count -ne 1) {
    throw "Expected exactly 1 goodbyedpi.exe process, found $($dpiProcs.Count)"
}
if ($dpiProcs[0].ParentProcessId -ne $trayPid) {
    throw "goodbyedpi.exe (Parent=$($dpiProcs[0].ParentProcessId)) is not owned by sctdpiservices.exe ($trayPid)"
}
$expectedArgs = "-f 2 --set-ttl 5 --max-payload -q --dns-addr 1.1.1.1 --dns-port 53"
if ($dpiProcs[0].CommandLine -notlike "*$expectedArgs*") {
    throw "Unexpected goodbyedpi.exe command line: $($dpiProcs[0].CommandLine)"
}
Write-Host "[PASS] Managed goodbyedpi.exe running (PID: $($dpiProcs[0].ProcessId)) with Kablonet Compatible TTL-5 + Cloudflare 1.1.1.1."

Write-Host "`n=== 3. Single-Instance Mutex Guard Check ==="
$dupProc = Start-Process -FilePath $ExePath -ArgumentList "--autostart" -PassThru
Start-Sleep -Milliseconds 1200
$trayProcsAfter = @(Get-CimInstance Win32_Process -Filter "Name='sctdpiservices.exe'")
$dpiProcsAfter = @(Get-CimInstance Win32_Process -Filter "Name='goodbyedpi.exe'")
if ($trayProcsAfter.Count -ne 1 -or $dpiProcsAfter.Count -ne 1) {
    throw "Duplicate instance spawned! tray=$($trayProcsAfter.Count), dpi=$($dpiProcsAfter.Count)"
}
Write-Host "[PASS] Second --autostart launch exited cleanly via Single-Instance Mutex."

Write-Host "`n=== 4. Windows Task Scheduler Registration ==="
$task = Get-ScheduledTask -TaskName "sctdpiservices" -ErrorAction Stop
if ($task.State -ne "Ready" -and $task.State -ne "Running") {
    throw "Unexpected task state: $($task.State)"
}
if ($task.Principal.RunLevel -ne "Highest") {
    throw "Task RunLevel must be Highest, found: $($task.Principal.RunLevel)"
}
if ($task.Settings.DisallowStartIfOnBatteries -or $task.Settings.StopIfGoingOnBatteries) {
    throw "Task must allow execution on battery power."
}
Write-Host "[PASS] Task '\sctdpiservices' configured with RunLevel=Highest, State=$($task.State)."

Write-Host "`n=== 5. Live HTTPS/TLS Endpoint Verification (DPI + Gov + Edu) ==="
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$urls = @(
    "https://gemini.google.com",
    "https://www.gstatic.com/images/branding/product/1x/gsa_512dp.png",
    "https://discord.com/app",
    "https://clientsettings.roblox.com/v2/client-version/WindowsPlayer",
    "https://tr.rbxcdn.com/180DAY-6f23687d6e2dde20e32b4fa84dd0671b/512/512/Image/Png/noFilter",
    "https://www.turkiye.gov.tr",
    "https://giris.turkiye.gov.tr/Giris/",
    "https://www.yok.gov.tr",
    "https://ais.osym.gov.tr",
    "https://www.ankara.edu.tr",
    "https://obs.ankara.edu.tr",
    "https://www.mhrs.gov.tr",
    "https://enabiz.gov.tr",
    "https://www.resmigazete.gov.tr",
    "https://www.nvi.gov.tr",
    "https://www.egm.gov.tr"
)
foreach ($url in $urls) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $resp = Invoke-WebRequest -Uri $url -Method Get -UseBasicParsing -UserAgent "Mozilla/5.0" -TimeoutSec 8 -ErrorAction Stop
    $sw.Stop()
    if ($resp.StatusCode -lt 200 -or $resp.StatusCode -ge 400) {
        throw "Endpoint $url returned HTTP $($resp.StatusCode)"
    }
    Write-Host "[PASS] $url -> HTTP $($resp.StatusCode) ($($sw.ElapsedMilliseconds) ms)"
}

Write-Host "`nALL VERIFICATION CHECKS PASSED."
