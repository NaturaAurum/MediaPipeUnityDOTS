#Requires -Version 5.1
$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$NativeDir = Split-Path -Parent $ScriptDir
$RepoRoot = Split-Path -Parent $NativeDir
$Src = Join-Path $NativeDir "Artifacts/WindowsEditor/mpud_bridge.dll"
$DestDir = Join-Path $RepoRoot "MediaPipeUnityDOTS/Assets/MediaPipeUnityDots/Runtime/Plugins/Windows/x86_64"
$Dest = Join-Path $DestDir "mpud_bridge.dll"

if (-not (Test-Path $Src)) {
    Write-Host "[Error] Artifact not found: $Src" -ForegroundColor Red
    Write-Host "        Run BuildWindowsEditor.ps1 (or .sh) first."
    exit 1
}

New-Item -ItemType Directory -Force -Path $DestDir | Out-Null
if (Test-Path $Dest) {
    # 읽기 전용 해제
    (Get-Item $Dest).IsReadOnly = $false
}
Copy-Item $Src $Dest -Force

# OpenCV world DLL 동반 복사
$opencvDll = Get-ChildItem -Path (Join-Path $NativeDir "Artifacts/WindowsEditor/opencv_world*.dll") -ErrorAction SilentlyContinue | Select-Object -First 1
if ($opencvDll) {
    Write-Host "[Copy] OpenCV runtime DLL: $($opencvDll.FullName) -> $DestDir"
    Copy-Item $opencvDll.FullName $DestDir -Force
}

Write-Host "[Copy] Done: $Dest" -ForegroundColor Green
Write-Host "[Info] Plugin will be loaded via DllImport(`"mpud_bridge`") -> mpud_bridge.dll"
Get-ChildItem $DestDir | Format-Table Name, Length, LastWriteTime
# DLL 헤더 간단 확인 (dumpbin이 있으면)
$dumpbin = Get-Command dumpbin -ErrorAction SilentlyContinue
if ($dumpbin) {
    & dumpbin /headers $Dest 2>&1 | Select-Object -First 20
}
