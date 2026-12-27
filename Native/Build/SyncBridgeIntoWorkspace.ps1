#Requires -Version 5.1
param([switch]$Windows)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$NativeDir = Split-Path -Parent $ScriptDir
$UpstreamMp = Join-Path $NativeDir "Upstream/mediapipe"
$BridgeDest = Join-Path $UpstreamMp "mediapipe/mpud_bridge"

Write-Host "[Sync] Bridge -> $BridgeDest"
New-Item -ItemType Directory -Force -Path $BridgeDest | Out-Null
Copy-Item (Join-Path $NativeDir "Bridge/Include/*.h") $BridgeDest -Force
Copy-Item (Join-Path $NativeDir "Bridge/Src/*.cc") $BridgeDest -Force
Copy-Item (Join-Path $NativeDir "Bridge/BazelOverlay/BUILD") $BridgeDest -Force

$PatchDir = Join-Path $NativeDir "Patches/mediapipe"
if (Test-Path $PatchDir) {
    $patches = Get-ChildItem -Path $PatchDir -Filter "*.diff" -ErrorAction SilentlyContinue
    if ($patches) {
        Push-Location $UpstreamMp
        try {
            foreach ($patch in $patches) {
                $PatchName = $patch.Name
                if (-not $Windows -and $PatchName -like "windows_*") {
                    Write-Host "[Patch] Skip (windows-only): $PatchName"
                    continue
                }
                if ($Windows -and $PatchName -like "*macos*") {
                    Write-Host "[Patch] Skip (macos-only): $PatchName"
                    continue
                }
                # git apply --check: NativeCommandError 방지 위해 ErrorActionPreference 일시 변경
                $prevEAP = $ErrorActionPreference
                $ErrorActionPreference = "Continue"
                try {
                    & git apply --check $patch.FullName 2>&1 | Out-Null
                    $checkExit = $LASTEXITCODE
                } finally { $ErrorActionPreference = $prevEAP }
                if ($checkExit -eq 0) {
                    Write-Host "[Patch] Applying $PatchName"
                    $prevEAP = $ErrorActionPreference
                    $ErrorActionPreference = "Continue"
                    try { & git apply $patch.FullName 2>&1 | Out-Null; $applyExit = $LASTEXITCODE } finally { $ErrorActionPreference = $prevEAP }
                    if ($applyExit -ne 0) {
                        # 실제 apply 실패 로그 확인용 재실행 (에러 표시)
                        & git apply $patch.FullName
                        throw "git apply failed: $PatchName"
                    }
                } else {
                    $prevEAP = $ErrorActionPreference
                    $ErrorActionPreference = "Continue"
                    try { & git apply --check --reverse $patch.FullName 2>&1 | Out-Null; $revExit = $LASTEXITCODE } finally { $ErrorActionPreference = $prevEAP }
                    if ($revExit -eq 0) {
                        Write-Host "[Patch] Already applied: $PatchName"
                    } else {
                        Write-Host "[Patch] CONFLICT: $PatchName — manual resolution required" -ForegroundColor Red
                        # 충돌 상세 출력
                        & git apply --check $patch.FullName
                        throw "patch conflict"
                    }
                }
            }
        } finally { Pop-Location }
    }
}

# Windows: MPUD_OPENCV_ROOT 환경변수로 WORKSPACE 경로 치환
if ($Windows -and $env:MPUD_OPENCV_ROOT) {
    $OpencvPath = $env:MPUD_OPENCV_ROOT.Replace('\', '/')
    $WorkspaceFile = Join-Path $UpstreamMp "WORKSPACE"
    # 이전 실행이 남긴 값과 무관하게 windows_opencv 블록의 path를 항상 지정 경로로 바꾼다.
    $pattern = '(name = "windows_opencv",[^)]*?path = ")[^"]*'
    $content = [System.IO.File]::ReadAllText($WorkspaceFile)
    if ($content -notmatch $pattern) { throw "windows_opencv path not found in $WorkspaceFile" }
    $content = $content -replace $pattern, ('${1}' + $OpencvPath.Replace('$', '$$'))
    # WriteAllText는 PowerShell 버전과 무관하게 BOM 없는 UTF-8로 쓴다.
    [System.IO.File]::WriteAllText($WorkspaceFile, $content)
    Write-Host "[Patch] Windows OpenCV path -> $OpencvPath"
}

Write-Host "[Sync] Done"
