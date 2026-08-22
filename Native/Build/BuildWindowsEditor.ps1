#Requires -Version 5.1
param(
    [string]$OpencvRoot = $env:OPENCV_ROOT,
    [string]$HermeticPythonVersion = "3.12"
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$NativeDir = Split-Path -Parent $ScriptDir
$UpstreamMp = Join-Path $NativeDir "Upstream/mediapipe"

function Write-Info($msg) { Write-Host "[Info] $msg" -ForegroundColor Cyan }
function Write-Warn($msg) { Write-Host "[Warning] $msg" -ForegroundColor Yellow }
function Write-Err($msg) { Write-Host "[Error] $msg" -ForegroundColor Red }

function Invoke-Bazel {
    param([string[]]$Args, [switch]$AllowFail, [switch]$NoOutput)
    $prevEAP = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        if ($NoOutput) {
            & $BazelCmd @Args 2>&1 | Out-Null
        } else {
            & $BazelCmd @Args
        }
        $exit = $LASTEXITCODE
    } finally { $ErrorActionPreference = $prevEAP }
    if (-not $AllowFail -and $exit -ne 0) { throw "bazel $Args failed with exit $exit" }
    return $exit
}

# --- bazelisk 확인 ---
$BazelCmd = $null
foreach ($cand in @("bazelisk", "bazel")) {
    try { $null = Get-Command $cand -ErrorAction Stop; $BazelCmd = $cand; break } catch {}
}
if (-not $BazelCmd) {
    Write-Err "'bazelisk' or 'bazel' not found. Install via:"
    Write-Host "  choco install bazelisk"
    Write-Host "  or scoop install bazelisk"
    Write-Host "  or download from https://github.com/bazelbuild/bazelisk/releases"
    exit 1
}

$env:HERMETIC_PYTHON_VERSION = $HermeticPythonVersion

$DistDirRoot = if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
$DistDir = Join-Path $DistDirRoot "mediapipe-unity-bazel-distdir"
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

# --- OpenCV 경로 결정 ---
$OpencvCandidates = @()
if ($OpencvRoot) { $OpencvCandidates += $OpencvRoot }
$OpencvCandidates += @("C:\opencv\build", "C:\tools\opencv\build", "C:\opencv", "C:\tools\opencv")

$OpencvFound = $null
foreach ($cand in $OpencvCandidates) {
    if (Test-Path "$cand\include\opencv2\opencv.hpp") { $OpencvFound = $cand; break }
    if (Test-Path "$cand\build\include\opencv2\opencv.hpp") { $OpencvFound = Join-Path $cand "build"; break }
    if (Get-ChildItem -Path "$cand\x64\vc*\lib\opencv_world*.lib" -ErrorAction SilentlyContinue | Select-Object -First 1) {
        $OpencvFound = $cand; break
    }
}
if ($OpencvFound) {
    Write-Info "OpenCV found: $OpencvFound"
    $env:MPUD_OPENCV_ROOT = $OpencvFound
} else {
    Write-Warn "OpenCV not found in default locations."
    Write-Host "  Expected: C:\opencv\build with include\opencv2\opencv.hpp"
    Write-Host "  Or set `$env:OPENCV_ROOT or -OpencvRoot"
    Write-Host "  Install: choco install opencv  or download from https://opencv.org/releases/"
}

function Download-DistDirArchive($FileName, $Url, $ExpectedSha) {
    $Dest = Join-Path $DistDir $FileName
    if (Test-Path $Dest) {
        $ActualSha = (Get-FileHash $Dest -Algorithm SHA256).Hash.ToLower()
        if ($ActualSha -eq $ExpectedSha.ToLower()) {
            Write-Host "[Cache] Using distdir archive: $FileName"
            return
        }
        Write-Host "[Cache] Removing stale distdir archive: $FileName"
        Remove-Item $Dest -Force
    }
    Write-Host "[Fetch] Downloading $FileName into distdir"
    $Tmp = "$Dest.tmp"
    try {
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -Uri $Url -OutFile $Tmp -UseBasicParsing
    } catch {
        Write-Err "Failed to download $FileName : $_"
        throw
    }
    $ActualSha = (Get-FileHash $Tmp -Algorithm SHA256).Hash.ToLower()
    if ($ActualSha -ne $ExpectedSha.ToLower()) {
        Write-Err "SHA256 mismatch for $FileName"
        Write-Host "  expected: $ExpectedSha"
        Write-Host "  actual:   $ActualSha"
        Remove-Item $Tmp -Force -ErrorAction SilentlyContinue
        throw "SHA mismatch"
    }
    Move-Item $Tmp $Dest -Force
}

Download-DistDirArchive "rules_cc-0.1.4.tar.gz" "https://github.com/bazelbuild/rules_cc/releases/download/0.1.4/rules_cc-0.1.4.tar.gz" "0d3b4f984c4c2e1acfd1378e0148d35caf2ef1d9eb95b688f8e19ce0c41bdf5b"
Download-DistDirArchive "rules_foreign_cc-0.12.0.tar.gz" "https://github.com/bazelbuild/rules_foreign_cc/releases/download/0.12.0/rules_foreign_cc-0.12.0.tar.gz" "a2e6fb56e649c1ee79703e99aa0c9d13c6cc53c8d7a0cbb8797ab2888bbc99a3"
Download-DistDirArchive "rules_proto_grpc-4.2.0.tar.gz" "https://github.com/rules-proto-grpc/rules_proto_grpc/archive/4.2.0.tar.gz" "bbe4db93499f5c9414926e46f9e35016999a4e9f6e3522482d3760dc61011070"

$BazelStartupFlags = @("--bazelrc=$ScriptDir\.bazelrc")
$BazelFetchFlags = @("--distdir=$DistDir")
$BazelBuildFlags = @("--config=windows")

# Sync
Write-Host "[Sync] Bridge -> $UpstreamMp\mediapipe\mpud_bridge"
& "$ScriptDir\SyncBridgeIntoWorkspace.ps1" -Windows

Push-Location $UpstreamMp
try {
    $ExpectedBazelVersion = (Get-Content ".bazelversion" -Raw).Trim()
    $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { $VersionOutput = & $BazelCmd @BazelStartupFlags version 2>$null } finally { $ErrorActionPreference = $prevEAP }
    $ActualBazelVersion = ($VersionOutput | Select-String "Build label:").ToString().Split()[-1].Trim()
    if (-not $ActualBazelVersion -or $ActualBazelVersion -ne $ExpectedBazelVersion) {
        Write-Err "bazelisk resolved Bazel '$ActualBazelVersion' but expected '$ExpectedBazelVersion'."
        exit 1
    }
    Write-Host "[Build] Using bazelisk -> Bazel $ActualBazelVersion"
    Write-Host "[Build] Config: windows (MSVC, C++20, MEDIAPIPE_DISABLE_GPU)"

    # Visual Studio 감지
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
        try { $vsPath = & $vswhere -latest -property installationPath 2>&1 | Out-String } finally { $ErrorActionPreference = $prevEAP }
        $vsPath = $vsPath.Trim()
        if ($vsPath) { Write-Info "Visual Studio: $vsPath" }
    } elseif ($env:VSINSTALLDIR) {
        Write-Info "Visual Studio env: $env:VSINSTALLDIR"
    } else {
        Write-Warn "Visual Studio not detected. Ensure VS 2022 with C++ workload is installed."
    }

    Write-Host "[Build] Fetching dependencies..."
    $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { & $BazelCmd @BazelStartupFlags fetch @BazelFetchFlags @BazelBuildFlags "//mediapipe/mpud_bridge:mpud_bridge.dll" } finally { $ErrorActionPreference = $prevEAP }
    if ($LASTEXITCODE -ne 0) { Write-Warn "fetch returned non-zero, continuing to build..." }

    # --- Windows protobuf json 헤더 워크어라운드 ---
    # com_google_protobuf v5.28.3의 internal/zero_copy_buffered_stream.cc가
    # host tool 빌드에서 strip_include_prefix="/src" 를 못 찾아 C1083 발생.
    # fetch 후 external 캐시의 해당 파일을 상대 경로로 패치한다.
    Write-Host "[Fix] Checking protobuf header workaround..."
    $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try {
        $outBase = & $BazelCmd @BazelStartupFlags info output_base 2>$null
        $outBase = $outBase.Trim()
        if ($outBase -and (Test-Path $outBase)) {
            $protoCC = Get-ChildItem -Path "$outBase\external\com_google_protobuf" -Recurse -Filter "zero_copy_buffered_stream.cc" -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($protoCC -and (Test-Path $protoCC.FullName)) {
                $content = Get-Content $protoCC.FullName -Raw -ErrorAction SilentlyContinue
                if ($content -and $content.Contains("google/protobuf/json/internal/zero_copy_buffered_stream.h")) {
                    # 읽기 전용 해제
                    (Get-Item $protoCC.FullName).IsReadOnly = $false
                    $content = $content.Replace("google/protobuf/json/internal/zero_copy_buffered_stream.h", "internal/zero_copy_buffered_stream.h")
                    Set-Content -Path $protoCC.FullName -Value $content -NoNewline
                    Write-Host "[Fix] Patched $($protoCC.FullName)"
                } else {
                    Write-Host "[Fix] protobuf already patched or not found"
                }
            }
        }
    } catch { Write-Warn "protobuf workaround skipped: $_" }
    finally { $ErrorActionPreference = $prevEAP }

    Write-Host "[Build] Building mpud_bridge.dll..."
    $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { & $BazelCmd @BazelStartupFlags build @BazelFetchFlags @BazelBuildFlags -c opt "//mediapipe/mpud_bridge:mpud_bridge.dll" } finally { $ErrorActionPreference = $prevEAP }
    if ($LASTEXITCODE -ne 0) { throw "bazel build failed" }

    $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { $BazelBin = (& $BazelCmd @BazelStartupFlags info -c opt bazel-bin 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $prevEAP }
    if (-not $BazelBin) {
        $prevEAP = $ErrorActionPreference; $ErrorActionPreference = "Continue"
        try { $BazelBin = (& $BazelCmd @BazelStartupFlags info --config=windows -c opt bazel-bin 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $prevEAP }
    }

    $candidates = @(
        (Join-Path $BazelBin "mediapipe/mpud_bridge/mpud_bridge.dll"),
        (Join-Path $BazelBin "mediapipe/mpud_bridge/mpud_bridge.dll.dll")
    )
    $DllSrc = $null
    foreach ($c in $candidates) { if (Test-Path $c) { $DllSrc = $c; break } }
    if (-not $DllSrc) {
        Write-Err "Built DLL not found. Checked:"
        $candidates | ForEach-Object { Write-Host "  $_" }
        Get-ChildItem -Path (Join-Path $BazelBin "mediapipe/mpud_bridge") -ErrorAction SilentlyContinue | Format-Table Name, Length
        throw "DLL not found"
    }

    $DestDir = Join-Path $NativeDir "Artifacts/WindowsEditor"
    New-Item -ItemType Directory -Force -Path $DestDir | Out-Null
    Copy-Item $DllSrc (Join-Path $DestDir "mpud_bridge.dll") -Force
    Write-Host "[Build] Complete: $DestDir\mpud_bridge.dll"

    # OpenCV DLL 동반 복사
    if ($env:MPUD_OPENCV_ROOT) {
        $opencvDll = Get-ChildItem -Path "$env:MPUD_OPENCV_ROOT\x64\vc*\bin\opencv_world*.dll" -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $opencvDll) { $opencvDll = Get-ChildItem -Path "$env:MPUD_OPENCV_ROOT\bin\opencv_world*.dll" -ErrorAction SilentlyContinue | Select-Object -First 1 }
        if ($opencvDll) {
            Write-Host "[Copy] OpenCV DLL: $($opencvDll.FullName) -> $DestDir"
            Copy-Item $opencvDll.FullName $DestDir -Force
        }
    }

    Get-ChildItem $DestDir | Format-Table Name, Length, LastWriteTime
} finally {
    Pop-Location
}
