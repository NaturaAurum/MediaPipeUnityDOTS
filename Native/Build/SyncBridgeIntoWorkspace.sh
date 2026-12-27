#!/bin/bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
NATIVE_DIR="$(dirname "$SCRIPT_DIR")"
UPSTREAM_MP="$NATIVE_DIR/Upstream/mediapipe"
BRIDGE_DEST="$UPSTREAM_MP/mediapipe/mpud_bridge"

# --windows 플래그 파싱 (Windows 빌드 시에만 opencv 경로 동적 패치)
IS_WINDOWS_BUILD=false
for arg in "$@"; do
    case "$arg" in
        --windows) IS_WINDOWS_BUILD=true ;;
    esac
done

echo "[Sync] Bridge → $BRIDGE_DEST"

mkdir -p "$BRIDGE_DEST"
cp "$NATIVE_DIR/Bridge/Include/"*.h  "$BRIDGE_DEST/"
cp "$NATIVE_DIR/Bridge/Src/"*.cc     "$BRIDGE_DEST/"
cp "$NATIVE_DIR/Bridge/BazelOverlay/BUILD" "$BRIDGE_DEST/BUILD"

PATCH_DIR="$NATIVE_DIR/Patches/mediapipe"
if [ -d "$PATCH_DIR" ] && ls "$PATCH_DIR"/*.diff 1>/dev/null 2>&1; then
    cd "$UPSTREAM_MP"
    for patch in "$PATCH_DIR"/*.diff; do
        PATCH_NAME="$(basename "$patch")"
        # Windows 빌드가 아니면 windows_로 시작하는 패치는 스킵
        if [ "$IS_WINDOWS_BUILD" = "false" ] && [[ "$PATCH_NAME" == windows_* ]]; then
            echo "[Patch] Skip (windows-only): $PATCH_NAME"
            continue
        fi
        # Windows 빌드에서는 이름에 macos가 들어간 패치를 스킵 (opencv_minimal_macos.diff 포함)
        if [ "$IS_WINDOWS_BUILD" = "true" ] && [[ "$PATCH_NAME" == *macos* ]]; then
            echo "[Patch] Skip (macos-only): $PATCH_NAME"
            continue
        fi
        if git apply --check "$patch" 2>/dev/null; then
            echo "[Patch] Applying $PATCH_NAME"
            git apply "$patch"
        elif git apply --check --reverse "$patch" 2>/dev/null; then
            echo "[Patch] Already applied: $PATCH_NAME"
        else
            echo "[Patch] CONFLICT: $PATCH_NAME — manual resolution required"
            exit 1
        fi
    done
fi

# Windows: MPUD_OPENCV_ROOT가 지정되면 WORKSPACE의 windows_opencv 경로를 동적 패치
if [ "$IS_WINDOWS_BUILD" = "true" ] && [ -n "${MPUD_OPENCV_ROOT:-}" ]; then
    # Git Bash에서는 /c/opencv/build 형태 → C:/opencv/build로 변환
    OPENCV_WIN_PATH="$MPUD_OPENCV_ROOT"
    # /c/... → C:/...
    if [[ "$OPENCV_WIN_PATH" == /* ]]; then
        # /c/opencv/build → C:/opencv/build
        DRIVE="${OPENCV_WIN_PATH:1:1}"
        REST="${OPENCV_WIN_PATH:2}"
        OPENCV_WIN_PATH="${DRIVE^^}:$REST"
    fi
    OPENCV_WIN_PATH="${OPENCV_WIN_PATH//\\//}"
    WORKSPACE_FILE="$UPSTREAM_MP/WORKSPACE"
    # 이전 실행이 남긴 값과 무관하게 windows_opencv 블록의 path를 항상 지정 경로로 바꾼다.
    SED_PATH="$(printf '%s' "$OPENCV_WIN_PATH" | sed 's/[&|]/\\&/g')"
    sed -i.bak "/name = \"windows_opencv\"/,/^)/ s|path = \"[^\"]*\"|path = \"$SED_PATH\"|" "$WORKSPACE_FILE"
    rm -f "$WORKSPACE_FILE.bak"
    if ! grep -qF "path = \"$OPENCV_WIN_PATH\"" "$WORKSPACE_FILE"; then
        echo "[Error] windows_opencv path not found in $WORKSPACE_FILE" >&2
        exit 1
    fi
    echo "[Patch] Windows OpenCV path -> $OPENCV_WIN_PATH"
fi

echo "[Sync] Done"
