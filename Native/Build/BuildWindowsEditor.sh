#!/bin/bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
NATIVE_DIR="$(dirname "$SCRIPT_DIR")"
UPSTREAM_MP="$NATIVE_DIR/Upstream/mediapipe"

BAZEL_CMD="bazelisk"
if ! command -v "$BAZEL_CMD" >/dev/null 2>&1; then
    BAZEL_CMD="bazel"
fi
if ! command -v "$BAZEL_CMD" >/dev/null 2>&1; then
    echo "[Error] 'bazelisk' or 'bazel' not found. Install bazelisk." >&2
    echo "        Windows: choco install bazelisk  or  scoop install bazelisk" >&2
    echo "        Or download from https://github.com/bazelbuild/bazelisk/releases" >&2
    exit 1
fi

# MediaPipe v0.10.33는 3.9~3.12 requirements lock만 제공한다.
: "${HERMETIC_PYTHON_VERSION:=3.12}"
export HERMETIC_PYTHON_VERSION

# Windows에서는 TMPDIR 대신 TEMP/TMP 사용. Git Bash에서는 /tmp도 동작.
DISTDIR_ROOT="${TMPDIR:-${TEMP:-/tmp}}"
DISTDIR_ROOT="${DISTDIR_ROOT%/}"
DISTDIR_ROOT="${DISTDIR_ROOT//\\//}"
DISTDIR="$DISTDIR_ROOT/mediapipe-unity-bazel-distdir"
mkdir -p "$DISTDIR"

# --- OpenCV 경로 결정 ---
# 우선순위: 1) OPENCV_ROOT 환경변수 2) C:\opencv\build 3) C:\tools\opencv\build
OPENCV_CANDIDATES=()
if [ -n "${OPENCV_ROOT:-}" ]; then
    OPENCV_CANDIDATES+=("$OPENCV_ROOT")
fi
OPENCV_CANDIDATES+=("C:/opencv/build" "C:/tools/opencv/build" "C:/opencv" "C:/tools/opencv")

OPENCV_FOUND=""
for cand in "${OPENCV_CANDIDATES[@]}"; do
    # Git Bash 경로와 Windows 경로 모두 확인
    cand_unix="${cand//\\//}"
    if [ -f "$cand_unix/include/opencv2/opencv.hpp" ] || [ -f "$cand_unix/build/include/opencv2/opencv.hpp" ]; then
        OPENCV_FOUND="$cand_unix"
        break
    fi
    # 하위 build 폴더 확인
    if [ -f "$cand_unix/x64/vc16/lib/opencv_world4100.lib" ] || [ -f "$cand_unix/x64/vc15/lib/opencv_world3410.lib" ]; then
        OPENCV_FOUND="$cand_unix"
        break
    fi
done

if [ -z "$OPENCV_FOUND" ]; then
    echo "[Warning] OpenCV not found in default locations."
    echo "          Expected: C:\\opencv\\build with include/opencv2/opencv.hpp"
    echo "          Or set OPENCV_ROOT environment variable."
    echo "          Install: choco install opencv  or  download from https://opencv.org/releases/"
    echo "          Or: scoop install opencv"
    echo "          Build will attempt anyway - Bazel will error if not found."
else
    echo "[Info] OpenCV found: $OPENCV_FOUND"
    # WORKSPACE의 windows_opencv path를 동적으로 패치 (SyncBridgeIntoWorkspace에서 처리)
    export MPUD_OPENCV_ROOT="$OPENCV_FOUND"
fi

download_distdir_archive() {
    local file_name="$1"
    local url="$2"
    local expected_sha="$3"
    local dest="$DISTDIR/$file_name"
    local actual_sha=""

    if [ -f "$dest" ]; then
        if command -v sha256sum >/dev/null 2>&1; then
            actual_sha="$(sha256sum "$dest" | awk '{ print $1 }')"
        else
            actual_sha="$(shasum -a 256 "$dest" | awk '{ print $1 }')"
        fi
        if [ "$actual_sha" = "$expected_sha" ]; then
            echo "[Cache] Using distdir archive: $file_name"
            return
        fi
        echo "[Cache] Removing stale distdir archive: $file_name"
        rm -f "$dest"
    fi

    echo "[Fetch] Downloading $file_name into distdir"
    if command -v curl >/dev/null 2>&1; then
        curl -fL --retry 5 --retry-delay 5 --retry-all-errors "$url" -o "$dest.tmp"
    elif command -v wget >/dev/null 2>&1; then
        wget --tries=5 "$url" -O "$dest.tmp"
    else
        echo "[Error] curl or wget required." >&2
        exit 1
    fi

    if command -v sha256sum >/dev/null 2>&1; then
        actual_sha="$(sha256sum "$dest.tmp" | awk '{ print $1 }')"
    else
        actual_sha="$(shasum -a 256 "$dest.tmp" | awk '{ print $1 }')"
    fi
    if [ "$actual_sha" != "$expected_sha" ]; then
        echo "[Error] SHA256 mismatch for $file_name" >&2
        echo "        expected: $expected_sha" >&2
        echo "        actual:   $actual_sha" >&2
        rm -f "$dest.tmp"
        exit 1
    fi
    mv "$dest.tmp" "$dest"
}

download_distdir_archive \
    "rules_cc-0.1.4.tar.gz" \
    "https://github.com/bazelbuild/rules_cc/releases/download/0.1.4/rules_cc-0.1.4.tar.gz" \
    "0d3b4f984c4c2e1acfd1378e0148d35caf2ef1d9eb95b688f8e19ce0c41bdf5b"

download_distdir_archive \
    "rules_foreign_cc-0.12.0.tar.gz" \
    "https://github.com/bazelbuild/rules_foreign_cc/releases/download/0.12.0/rules_foreign_cc-0.12.0.tar.gz" \
    "a2e6fb56e649c1ee79703e99aa0c9d13c6cc53c8d7a0cbb8797ab2888bbc99a3"

download_distdir_archive \
    "rules_proto_grpc-4.2.0.tar.gz" \
    "https://github.com/rules-proto-grpc/rules_proto_grpc/archive/4.2.0.tar.gz" \
    "bbe4db93499f5c9414926e46f9e35016999a4e9f6e3522482d3760dc61011070"

BAZEL_STARTUP_FLAGS=(--bazelrc="$SCRIPT_DIR/.bazelrc")
BAZEL_FETCH_FLAGS=(--distdir="$DISTDIR")
BAZEL_BUILD_FLAGS=(--config=windows)

"$SCRIPT_DIR/SyncBridgeIntoWorkspace.sh" --windows

cd "$UPSTREAM_MP"

read -r EXPECTED_BAZEL_VERSION < .bazelversion
ACTUAL_BAZEL_VERSION="$($BAZEL_CMD "${BAZEL_STARTUP_FLAGS[@]}" version 2>/dev/null | awk '/Build label:/ { print $3; exit }')"
if [ -z "$ACTUAL_BAZEL_VERSION" ] || [ "$ACTUAL_BAZEL_VERSION" != "$EXPECTED_BAZEL_VERSION" ]; then
    echo "[Error] bazelisk resolved Bazel '$ACTUAL_BAZEL_VERSION' but expected '$EXPECTED_BAZEL_VERSION'." >&2
    echo "        Expected version is in $UPSTREAM_MP/.bazelversion ($EXPECTED_BAZEL_VERSION)" >&2
    exit 1
fi
echo "[Build] Using bazelisk -> Bazel $ACTUAL_BAZEL_VERSION"
echo "[Build] Config: windows (MSVC, C++20, MEDIAPIPE_DISABLE_GPU)"

# Windows에서는 Visual Studio 감지
if command -v vswhere >/dev/null 2>&1; then
    VS_PATH="$(vswhere -latest -property installationPath 2>/dev/null || true)"
    if [ -n "$VS_PATH" ]; then
        echo "[Info] Visual Studio: $VS_PATH"
    fi
elif [ -n "${VSINSTALLDIR:-}" ]; then
    echo "[Info] Visual Studio env: $VSINSTALLDIR"
else
    echo "[Warning] Visual Studio not detected via vswhere. Ensure VS 2022 with C++ workload is installed."
fi

echo "[Build] Fetching dependencies..."
"$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" fetch "${BAZEL_FETCH_FLAGS[@]}" "${BAZEL_BUILD_FLAGS[@]}" \
    //mediapipe/mpud_bridge:mpud_bridge.dll 2>/dev/null || true

echo "[Build] Building mpud_bridge.dll..."
"$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" build "${BAZEL_FETCH_FLAGS[@]}" "${BAZEL_BUILD_FLAGS[@]}" -c opt \
    //mediapipe/mpud_bridge:mpud_bridge.dll

BAZEL_BIN="$("$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" info -c opt bazel-bin 2>/dev/null)"
# Windows 경로 정규화 (Git Bash에서는 /c/... 형태일 수 있음)
BAZEL_BIN_UNIX="$BAZEL_BIN"
if [ -z "$BAZEL_BIN" ]; then
    BAZEL_BIN="$("$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" info --config=windows -c opt bazel-bin 2>/dev/null || true)"
    BAZEL_BIN_UNIX="$BAZEL_BIN"
fi

# Bazel 출력물 찾기 (확장자 변형 대응)
DLL_SRC=""
for cand in \
    "$BAZEL_BIN_UNIX/mediapipe/mpud_bridge/mpud_bridge.dll" \
    "$BAZEL_BIN_UNIX/mediapipe/mpud_bridge/mpud_bridge.dll.dll" \
    "$BAZEL_BIN/mediapipe/mpud_bridge/mpud_bridge.dll"; do
    if [ -f "$cand" ]; then
        DLL_SRC="$cand"
        break
    fi
done

if [ -z "$DLL_SRC" ] || [ ! -f "$DLL_SRC" ]; then
    echo "[Error] Built DLL not found. Checked:" >&2
    echo "        $BAZEL_BIN_UNIX/mediapipe/mpud_bridge/mpud_bridge.dll" >&2
    # 디버그용: 실제 빌드 출력 탐색
    find "$BAZEL_BIN_UNIX/mediapipe/mpud_bridge" -type f 2>/dev/null | head -n 20 >&2 || true
    exit 1
fi

mkdir -p "$NATIVE_DIR/Artifacts/WindowsEditor"
cp "$DLL_SRC" "$NATIVE_DIR/Artifacts/WindowsEditor/mpud_bridge.dll"

# OpenCV DLL 동반 복사 시도 (런타임 의존성)
if [ -n "${MPUD_OPENCV_ROOT:-}" ]; then
    OPENCV_DLL_SRC=""
    # 버전 무관하게 opencv_world*.dll 찾기
    for dll in "$MPUD_OPENCV_ROOT"/x64/vc*/bin/opencv_world*.dll "$MPUD_OPENCV_ROOT"/bin/opencv_world*.dll; do
        if [ -f "$dll" ]; then
            OPENCV_DLL_SRC="$dll"
            break
        fi
    done
    if [ -n "$OPENCV_DLL_SRC" ] && [ -f "$OPENCV_DLL_SRC" ]; then
        echo "[Copy] OpenCV DLL: $OPENCV_DLL_SRC -> $NATIVE_DIR/Artifacts/WindowsEditor/"
        cp "$OPENCV_DLL_SRC" "$NATIVE_DIR/Artifacts/WindowsEditor/" || true
    fi
fi

echo "[Build] Complete: $NATIVE_DIR/Artifacts/WindowsEditor/mpud_bridge.dll"
ls -lh "$NATIVE_DIR/Artifacts/WindowsEditor/" || true
