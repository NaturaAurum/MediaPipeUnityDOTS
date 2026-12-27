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
    # Bazel WORKSPACE는 C:\\opencv\\build 형태 (더블 백슬래시) 또는 C:/opencv/build 모두 허용
    # 현재 WORKSPACE 기본값: "C:\\opencv\\build" → 이를 OPENCV_WIN_PATH로 치환
    WORKSPACE_FILE="$UPSTREAM_MP/WORKSPACE"
    if [ -f "$WORKSPACE_FILE" ]; then
        # 이미 패치된 상태면 스킵 (동일 경로)
        if ! grep -qF "$OPENCV_WIN_PATH" "$WORKSPACE_FILE"; then
            echo "[Patch] Windows OpenCV path -> $OPENCV_WIN_PATH"
            # sed로 치환: path = "C:\\opencv\\build" → path = "C:/opencv/build" 또는 지정 경로
            # 백슬래시 이스케이프 처리
            ESCAPED_PATH="${OPENCV_WIN_PATH//\\/\\\\}"
            # WORKSPACE에서 windows_opencv의 path 항목만 치환
            # 간단히 첫 번째 C:\\opencv\\build occurrence를 치환 (windows_opencv 블록)
            sed -i.bak "s|path = \"C:\\\\\\\\opencv\\\\\\\\build\"|path = \"$ESCAPED_PATH\"|g" "$WORKSPACE_FILE" || \
            sed -i.bak "s|path = \"C:/opencv/build\"|path = \"$ESCAPED_PATH\"|g" "$WORKSPACE_FILE" || true
            rm -f "$WORKSPACE_FILE.bak"
        else
            echo "[Patch] Windows OpenCV path already set: $OPENCV_WIN_PATH"
        fi
    fi
fi

echo "[Sync] Done"
