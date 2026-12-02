param(
    [string]$EngineRoot = "",
    [switch]$AutoDownload
)

$ErrorActionPreference = "Stop"

$OfficialGdpiUrl = "https://github.com/ValdikSS/GoodbyeDPI/releases/download/0.2.3rc3/goodbyedpi-0.2.3rc3-2.zip"
$OfficialGdpiSha256 = "37F96B32D050DADCC930A639EBA68E1CCD57ED5C04A5F77DFCA908F01905A4C5"

$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$CscPath = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $CscPath)) {
    throw "csc.exe not found at $CscPath (.NET Framework 4.x is required)."
}

$SourcePath = Join-Path $ProjectDir "sctdpiservices.cs"
$ManifestPath = Join-Path $ProjectDir "app.manifest"
$OutputExe = Join-Path $ProjectDir "sctdpiservices.exe"

# Locate GoodbyeDPI engine binaries to embed for standalone single-exe portability
$candidateRoots = @()
if (-not [string]::IsNullOrWhiteSpace($EngineRoot)) {
    $candidateRoots += $EngineRoot
}
if (-not [string]::IsNullOrWhiteSpace($env:GOODBYEDPI_DIR)) {
    $candidateRoots += $env:GOODBYEDPI_DIR
}
$candidateRoots += @(
    (Join-Path $ProjectDir "goodbyedpi"),
    (Join-Path $ProjectDir "goodbyedpi-0.2.3rc3-2"),
    (Join-Path $ProjectDir "engine"),
    (Join-Path (Split-Path -Parent $ProjectDir) "goodbyedpi-0.2.3rc3-2"),
    (Join-Path (Split-Path -Parent $ProjectDir) "goodbyedpi")
)

$ResolvedEngineRoot = $null
foreach ($cand in $candidateRoots) {
    if ($cand -and (Test-Path (Join-Path $cand "x86_64\goodbyedpi.exe"))) {
        $ResolvedEngineRoot = $cand
        break
    }
}

if (-not $ResolvedEngineRoot -and $AutoDownload) {
    $targetEngineDir = Join-Path $ProjectDir "goodbyedpi"
    $tempBase = Join-Path ([System.IO.Path]::GetTempPath()) ("sctdpi_gdpi_" + [System.Guid]::NewGuid().ToString("N"))
    $tempZip = Join-Path $tempBase "goodbyedpi-0.2.3rc3-2.zip"
    $tempExtract = Join-Path $tempBase "extract"

    New-Item -ItemType Directory -Path $tempBase -Force | Out-Null
    try {
        Write-Host "GoodbyeDPI binaries not found locally. Downloading official ValdikSS/GoodbyeDPI v0.2.3rc3-2..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $OfficialGdpiUrl -OutFile $tempZip -UseBasicParsing

        $actualHash = (Get-FileHash -Path $tempZip -Algorithm SHA256).Hash.ToUpperInvariant()
        if ($actualHash -ne $OfficialGdpiSha256) {
            throw "SHA-256 verification failed for downloaded GoodbyeDPI archive! Expected: $OfficialGdpiSha256, Actual: $actualHash"
        }
        Write-Host "SHA-256 verified: $actualHash"

        Expand-Archive -Path $tempZip -DestinationPath $tempExtract -Force
        $extractedExe = Get-ChildItem -Path $tempExtract -Filter "goodbyedpi.exe" -Recurse | Where-Object { $_.Directory.Name -eq "x86_64" } | Select-Object -First 1
        if (-not $extractedExe) {
            throw "Downloaded archive did not contain x86_64\goodbyedpi.exe. Windows Defender or antivirus may have quarantined it."
        }
        $extractedRoot = Split-Path -Parent $extractedExe.Directory.FullName

        if (Test-Path $targetEngineDir) {
            Remove-Item -Path $targetEngineDir -Recurse -Force
        }
        New-Item -ItemType Directory -Path $targetEngineDir -Force | Out-Null

        foreach ($sub in @("x86_64", "x86", "licenses")) {
            $srcSub = Join-Path $extractedRoot $sub
            if (Test-Path $srcSub) {
                Copy-Item -Path $srcSub -Destination (Join-Path $targetEngineDir $sub) -Recurse -Force
            }
        }

        $ResolvedEngineRoot = $targetEngineDir
        Write-Host "Extracted GoodbyeDPI binaries to: $ResolvedEngineRoot"
    } finally {
        if (Test-Path $tempBase) {
            Remove-Item -Path $tempBase -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

if (-not $ResolvedEngineRoot) {
    throw "GoodbyeDPI v0.2.3rc3-2 binaries not found. Run Kur_ve_Calistir.bat, pass -AutoDownload, or extract official ValdikSS/GoodbyeDPI v0.2.3rc3-2 to '.\goodbyedpi' (containing x86_64\ and x86\)."
}

Write-Host "Using GoodbyeDPI engine directory: $ResolvedEngineRoot"

$resourceMappings = @(
    @{ Rel = "x86_64\goodbyedpi.exe";  Id = "gdpi.x86_64.goodbyedpi.exe" },
    @{ Rel = "x86_64\WinDivert.dll";   Id = "gdpi.x86_64.WinDivert.dll" },
    @{ Rel = "x86_64\WinDivert64.sys"; Id = "gdpi.x86_64.WinDivert64.sys" },
    @{ Rel = "x86\goodbyedpi.exe";     Id = "gdpi.x86.goodbyedpi.exe" },
    @{ Rel = "x86\WinDivert.dll";      Id = "gdpi.x86.WinDivert.dll" },
    @{ Rel = "x86\WinDivert32.sys";    Id = "gdpi.x86.WinDivert32.sys" },
    @{ Rel = "x86\WinDivert64.sys";    Id = "gdpi.x86.WinDivert64.sys" }
)

$resourceArgs = @()
foreach ($map in $resourceMappings) {
    $fullPath = Join-Path $ResolvedEngineRoot $map.Rel
    if (-not (Test-Path $fullPath)) {
        throw "Missing GoodbyeDPI binary for embedding: $fullPath (check if Windows Defender quarantined WinDivert/goodbyedpi)."
    }
    $resourceArgs += "/resource:`"$fullPath`",$($map.Id)"
}

$BlacklistPath = Join-Path $ProjectDir "blacklist.txt"
if (-not (Test-Path $BlacklistPath)) {
    throw "Missing blacklist.txt for embedding: $BlacklistPath"
}
# Ensure blacklist.txt is written without UTF-8 BOM so GoodbyeDPI C fopen/getline matches first domain cleanly
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$blContent = [System.IO.File]::ReadAllText($BlacklistPath, [System.Text.Encoding]::UTF8).TrimStart([char]0xFEFF)
[System.IO.File]::WriteAllText($BlacklistPath, $blContent, $utf8NoBom)
$resourceArgs += "/resource:`"$BlacklistPath`",gdpi.blacklist.txt"

# Ensure source file has UTF-8 BOM for csc.exe Turkish character safety
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
$srcContent = [System.IO.File]::ReadAllText($SourcePath, [System.Text.Encoding]::UTF8)
[System.IO.File]::WriteAllText($SourcePath, $srcContent, $utf8Bom)

# Stop running sctdpiservices if overwriting an existing executable in this directory
$running = Get-Process -Name "sctdpiservices" -ErrorAction SilentlyContinue
if ($running -and (Test-Path $OutputExe)) {
    Write-Host "Stopping running sctdpiservices.exe before rebuild..."
    try {
        $running | Stop-Process -Force -ErrorAction Stop
        Start-Sleep -Milliseconds 600
    } catch {
        throw "Cannot stop running sctdpiservices.exe (likely running as Administrator). Close it from the system tray ('Kapatip Cik') or re-run as Administrator. Error: $($_.Exception.Message)"
    }
}

Write-Host "Compiling standalone sctdpiservices.exe with embedded GoodbyeDPI engine..."
$cscArgs = @(
    "/nologo",
    "/optimize+",
    "/codepage:65001",
    "/utf8output",
    "/target:winexe",
    "/platform:anycpu",
    "/out:`"$OutputExe`"",
    "/win32manifest:`"$ManifestPath`"",
    "/r:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll"
) + $resourceArgs + @("`"$SourcePath`"")

& $CscPath @cscArgs

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Build succeeded: $OutputExe"
Get-Item $OutputExe | Select-Object Name, Length, LastWriteTime
