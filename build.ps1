param(
    [string]$EngineRoot = ""
)

$ErrorActionPreference = "Stop"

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

if (-not $ResolvedEngineRoot) {
    throw "GoodbyeDPI v0.2.3rc3-2 binaries not found. Download official ValdikSS/GoodbyeDPI release, extract it to '.\goodbyedpi' (containing x86_64\ and x86\), or pass -EngineRoot <path>."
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
        throw "Missing GoodbyeDPI binary for embedding: $fullPath"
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

# Stop running sctdpiservices if active before overwriting executable
$running = Get-Process -Name "sctdpiservices" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running sctdpiservices.exe before rebuild..."
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 600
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
