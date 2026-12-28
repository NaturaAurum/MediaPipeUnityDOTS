#!/bin/bash
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
NATIVE_DIR="$(dirname "$SCRIPT_DIR")"
UPSTREAM_MP="$NATIVE_DIR/Upstream/mediapipe"
EXPECTED_MEDIAPIPE_COMMIT="e8d09278e6b868635011a1c95f2863772be20606"

BAZEL_CMD="bazelisk"
if ! command -v "$BAZEL_CMD" >/dev/null 2>&1; then
    echo "[Error] '$BAZEL_CMD' not found. Install bazelisk." >&2
    exit 1
fi

# MediaPipe v1.5.0은 MODULE.bazel에서 python 3.11 toolchain을 사용한다.
# 로컬 기본 python3가 3.14여도 hermetic Python은 3.11로 고정한다.
: "${HERMETIC_PYTHON_VERSION:=3.11}"
export HERMETIC_PYTHON_VERSION

DISTDIR_ROOT="${TMPDIR:-/tmp}"
DISTDIR_ROOT="${DISTDIR_ROOT%/}"
DISTDIR="$DISTDIR_ROOT/mediapipe-unity-bazel-distdir"
mkdir -p "$DISTDIR"

download_distdir_archive() {
    local file_name="$1"
    local url="$2"
    local expected_sha="$3"
    local dest="$DISTDIR/$file_name"
    local actual_sha=""

    if [ -f "$dest" ]; then
        actual_sha="$(shasum -a 256 "$dest" | awk '{ print $1 }')"
        if [ "$actual_sha" = "$expected_sha" ]; then
            echo "[Cache] Using distdir archive: $file_name"
            return
        fi

        echo "[Cache] Removing stale distdir archive: $file_name"
        rm -f "$dest"
    fi

    echo "[Fetch] Downloading $file_name into distdir"
    curl -fL --retry 5 --retry-delay 5 --retry-all-errors "$url" -o "$dest.tmp"
    actual_sha="$(shasum -a 256 "$dest.tmp" | awk '{ print $1 }')"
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

ACTUAL_MEDIAPIPE_COMMIT="$(git -C "$UPSTREAM_MP" rev-parse HEAD 2>/dev/null || true)"
if [ "$ACTUAL_MEDIAPIPE_COMMIT" != "$EXPECTED_MEDIAPIPE_COMMIT" ]; then
    echo "[Error] MediaPipe HEAD is '$ACTUAL_MEDIAPIPE_COMMIT' but expected '$EXPECTED_MEDIAPIPE_COMMIT'." >&2
    exit 1
fi

"$SCRIPT_DIR/SyncBridgeIntoWorkspace.sh"

cd "$UPSTREAM_MP"

read -r EXPECTED_BAZEL_VERSION < .bazelversion
ACTUAL_BAZEL_VERSION="$($BAZEL_CMD "${BAZEL_STARTUP_FLAGS[@]}" version 2>/dev/null | awk '/Build label:/ { print $3; exit }')"
if [ -z "$ACTUAL_BAZEL_VERSION" ] || [ "$ACTUAL_BAZEL_VERSION" != "$EXPECTED_BAZEL_VERSION" ]; then
    echo "[Error] bazelisk resolved Bazel '$ACTUAL_BAZEL_VERSION' but expected '$EXPECTED_BAZEL_VERSION'." >&2
    exit 1
fi
echo "[Build] Using bazelisk -> Bazel $ACTUAL_BAZEL_VERSION"

echo "[Build] Building libmpud_bridge.dylib..."
"$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" build "${BAZEL_FETCH_FLAGS[@]}" -c opt \
    //mediapipe/mpud_bridge:libmpud_bridge.dylib

BAZEL_BIN="$("$BAZEL_CMD" "${BAZEL_STARTUP_FLAGS[@]}" info -c opt bazel-bin)"
mkdir -p "$NATIVE_DIR/Artifacts/MacosEditor"
if [ -f "$NATIVE_DIR/Artifacts/MacosEditor/libmpud_bridge.dylib" ]; then
    chmod u+w "$NATIVE_DIR/Artifacts/MacosEditor/libmpud_bridge.dylib"
fi
cp "$BAZEL_BIN/mediapipe/mpud_bridge/libmpud_bridge.dylib" \
   "$NATIVE_DIR/Artifacts/MacosEditor/"
python3 "$SCRIPT_DIR/PackageMacosNative.py" \
    --artifact "$NATIVE_DIR/Artifacts/MacosEditor/libmpud_bridge.dylib" \
    --upstream "$UPSTREAM_MP" \
    --record-build-inputs

echo "[Build] Complete: $NATIVE_DIR/Artifacts/MacosEditor/libmpud_bridge.dylib"
