#!/bin/bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
NATIVE_DIR="$(dirname "$SCRIPT_DIR")"
ARTIFACTS_DIR="$NATIVE_DIR/Artifacts/WindowsEditor"
mkdir -p "$ARTIFACTS_DIR"

VERSION="${1:-v0.10.33-windows}"
BASE_URL="${MPUD_PREBUILT_BASE_URL:-https://github.com/google-ai-edge/mediapipe/releases/download/v0.10.33}"
# TODO: 실제 릴리즈 후 교체:
# BASE_URL="https://github.com/NaturaAurum/MediaPipeUnityDOTS/releases/download/${VERSION}"

echo "[Download] Windows prebuilt artifacts -> $ARTIFACTS_DIR"
echo "[Info] BaseUrl: $BASE_URL"
echo "[Info] Version: $VERSION"

FILES=("mpud_bridge.dll" "opencv_world4100.dll")
ALL_OK=true

for fname in "${FILES[@]}"; do
    dest="$ARTIFACTS_DIR/$fname"
    url="$BASE_URL/$fname"
    if [ -f "$dest" ]; then
        echo "[Skip] Already exists: $fname"
        continue
    fi
    echo "[Fetch] $fname from $url"
    if command -v curl >/dev/null 2>&1; then
        if curl -fL --retry 3 --retry-delay 2 "$url" -o "$dest.tmp" 2>/dev/null; then
            mv "$dest.tmp" "$dest"
            echo "[OK] Downloaded $fname ($(wc -c < "$dest") bytes)"
        else
            echo "[Warning] Failed to download $fname" >&2
            rm -f "$dest.tmp"
            ALL_OK=false
        fi
    elif command -v wget >/dev/null 2>&1; then
        if wget -q "$url" -O "$dest.tmp" 2>/dev/null; then
            mv "$dest.tmp" "$dest"
            echo "[OK] Downloaded $fname"
        else
            echo "[Warning] Failed to download $fname" >&2
            rm -f "$dest.tmp"
            ALL_OK=false
        fi
    else
        echo "[Error] curl or wget required" >&2
        ALL_OK=false
    fi
done

if [ "$ALL_OK" = false ]; then
    echo ""
    echo "[Info] Prebuilt 다운로드가 일부 실패했습니다. (릴리즈 미생성 또는 네트워크)"
    echo "[Info] 대안 1: 소스 빌드"
    echo "       source /c/mp_build_venv/Scripts/activate"
    echo "       HERMETIC_PYTHON_VERSION=3.12 Native/Build/BuildWindowsEditor.sh"
    echo "       Native/Build/CopyArtifactsToUnityWindows.sh"
    echo "[Info] 대안 2: DLL 없이도 Editor는 크래시 없이 동작 (IsAvailable==false)"
    echo "[Info] URL 직접 지정: MPUD_PREBUILT_BASE_URL=https://... Native/Build/DownloadPrebuiltWindows.sh"
    exit 0
fi

echo "[Done] Prebuilt artifacts ready: $ARTIFACTS_DIR"
ls -lh "$ARTIFACTS_DIR" || true
echo "[Next] Run: Native/Build/CopyArtifactsToUnityWindows.sh"
