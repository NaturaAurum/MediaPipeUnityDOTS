#!/bin/bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
NATIVE_DIR="$(dirname "$SCRIPT_DIR")"
REPO_ROOT="$(dirname "$NATIVE_DIR")"
SRC="$NATIVE_DIR/Artifacts/WindowsEditor/mpud_bridge.dll"
DEST_DIR="$REPO_ROOT/MediaPipeUnityDOTS/Assets/MediaPipeUnityDots/Runtime/Plugins/Windows/x86_64"
DEST="$DEST_DIR/mpud_bridge.dll"

# Git Bash / MSYS 경로 정규화
SRC_UNIX="${SRC//\\//}"
DEST_DIR_UNIX="${DEST_DIR//\\//}"
DEST_UNIX="${DEST//\\//}"

if [ ! -f "$SRC_UNIX" ]; then
    echo "[Error] Artifact not found: $SRC_UNIX"
    echo "        Run BuildWindowsEditor.sh (or .ps1) first."
    echo "        Expected: $SRC_UNIX"
    exit 1
fi

mkdir -p "$DEST_DIR_UNIX"

# 읽기 전용 해제 (Perforce 등)
if [ -f "$DEST_UNIX" ]; then
    chmod u+w "$DEST_UNIX" 2>/dev/null || true
    # Windows attrib 제거 (Git Bash에 attrib이 있을 경우)
    attrib -R "$DEST" 2>/dev/null || true
fi

cp "$SRC_UNIX" "$DEST_UNIX"

# OpenCV world DLL도 함께 복사 (존재 시) — 런타임 로딩을 위해 Plugins/Windows/x86_64에 둔다
OPENCV_DLL_SRC=""
for cand in "$NATIVE_DIR/Artifacts/WindowsEditor"/opencv_world*.dll; do
    if [ -f "$cand" ]; then
        OPENCV_DLL_SRC="$cand"
        break
    fi
done
if [ -n "$OPENCV_DLL_SRC" ] && [ -f "$OPENCV_DLL_SRC" ]; then
    echo "[Copy] OpenCV runtime DLL: $OPENCV_DLL_SRC -> $DEST_DIR_UNIX/"
    cp "$OPENCV_DLL_SRC" "$DEST_DIR_UNIX/" || true
fi

echo "[Copy] Done: $DEST_UNIX"
echo "[Info] Plugin will be loaded via DllImport(\"mpud_bridge\") -> mpud_bridge.dll"
echo "--- Verify ---"
ls -lh "$DEST_DIR_UNIX/" || true
# Windows에서는 dumpbin / file로 확인 가능하면 수행
if command -v file >/dev/null 2>&1; then
    file "$DEST_UNIX" || true
fi
if command -v dumpbin >/dev/null 2>&1; then
    dumpbin /headers "$DEST" 2>&1 | head -n 20 || true
fi
