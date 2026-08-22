#Requires -Version 5.1
param(
    [string]$Version = "v0.10.33-windows",
    [string]$BaseUrl = $env:MPUD_PREBUILT_BASE_URL
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$NativeDir = Split-Path -Parent $ScriptDir
$ArtifactsDir = Join-Path $NativeDir "Artifacts/WindowsEditor"
New-Item -ItemType Directory -Force -Path $ArtifactsDir | Out-Null

# 기본 URL: GitHub Releases (릴리즈 생성 후 실제 DLL이 업로드되면 동작)
# 예: https://github.com/<org>/MediaPipeUnityDOTS/releases/download/v0.10.33-windows/mpud_bridge.dll
if (-not $BaseUrl) {
    # TODO: 실제 릴리즈 URL로 교체. 현재는 placeholder이며, 404 시 로컬 빌드 안내.
    $BaseUrl = "https://github.com/google-ai-edge/mediapipe/releases/download/v0.10.33"
    # 우리 브리지 DLL은 커스텀 빌드이므로 위 URL에는 없음. 릴리즈 생성 시 아래로 교체:
    # $BaseUrl = "https://github.com/NaturaAurum/MediaPipeUnityDOTS/releases/download/$Version"
}

$Files = @(
    @{ Name = "mpud_bridge.dll"; Url = "$BaseUrl/mpud_bridge.dll" },
    @{ Name = "opencv_world4100.dll"; Url = "$BaseUrl/opencv_world4100.dll" }
)

Write-Host "[Download] Windows prebuilt artifacts -> $ArtifactsDir"
Write-Host "[Info] BaseUrl: $BaseUrl"
Write-Host "[Info] Version: $Version"

$AllOk = $true
foreach ($f in $Files) {
    $Dest = Join-Path $ArtifactsDir $f.Name
    if (Test-Path $Dest) {
        Write-Host "[Skip] Already exists: $($f.Name)"
        continue
    }
    Write-Host "[Fetch] $($f.Name) from $($f.Url)"
    try {
        $ProgressPreference = 'SilentlyContinue'
        Invoke-WebRequest -Uri $f.Url -OutFile $Dest -UseBasicParsing -TimeoutSec 30
        Write-Host "[OK] Downloaded $($f.Name) ($((Get-Item $Dest).Length) bytes)"
    } catch {
        Write-Host "[Warning] Failed to download $($f.Name): $_" -ForegroundColor Yellow
        if (Test-Path $Dest) { Remove-Item $Dest -Force -ErrorAction SilentlyContinue }
        $AllOk = $false
    }
}

if (-not $AllOk) {
    Write-Host ""
    Write-Host "[Info] Prebuilt 다운로드가 일부 실패했습니다. (아직 릴리즈가 없거나 네트워크 문제)" -ForegroundColor Yellow
    Write-Host "[Info] 대안 1: 소스 빌드 (시간 소요, MSVC/Bazel 필요)"
    Write-Host "       C:\mp_build_venv\Scripts\Activate.ps1"
    Write-Host "       `$env:HERMETIC_PYTHON_VERSION='3.12'"
    Write-Host "       Native\Build\BuildWindowsEditor.ps1"
    Write-Host "       Native\Build\CopyArtifactsToUnityWindows.ps1"
    Write-Host "[Info] 대안 2: DLL 없이도 Editor는 크래시 없이 동작합니다."
    Write-Host "       MpudBridge.IsAvailable == false 시 WebcamFrameProvider가"
    Write-Host "       'mpud_bridge.dll not found' 안내만 출력하고 비활성화됩니다."
    Write-Host "[Info] 릴리즈 URL을 직접 지정하려면:"
    Write-Host "       `$env:MPUD_PREBUILT_BASE_URL='https://...'"
    Write-Host "       .\Native\Build\DownloadPrebuiltWindows.ps1 -BaseUrl `$env:MPUD_PREBUILT_BASE_URL"
    # 실패해도 스크립트 자체는 성공으로 종료 (graceful)
    exit 0
}

Write-Host "[Done] Prebuilt artifacts ready: $ArtifactsDir"
Get-ChildItem $ArtifactsDir | Format-Table Name, Length, LastWriteTime

# 자동 복사까지 수행할지 묻지 않고, 별도 Copy 스크립트를 안내
Write-Host "[Next] Run: Native\Build\CopyArtifactsToUnityWindows.ps1"
