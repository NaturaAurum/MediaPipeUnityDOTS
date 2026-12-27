#!/usr/bin/env python3
"""Unity용 Windows x64 브리지와 OpenCV 런타임을 라이선스 고지, 해시 기록과 함께 묶는다.

BuildWindowsEditor를 실행한 직후, 패치가 적용된 upstream 상태에서 실행한다.
"""

from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import sys

from PackageMacosNative import (
    MAX_BINARY_BYTES, PackagingError, license_files, run, safe_license_name, sha256_file,
)

NATIVE_ROOT = Path(__file__).resolve().parent.parent
REPO_ROOT = NATIVE_ROOT.parent
UPSTREAM = NATIVE_ROOT / "Upstream/mediapipe"
ARTIFACTS = NATIVE_ROOT / "Artifacts/WindowsEditor"
DESTINATION = REPO_ROOT / "MediaPipeUnityDOTS/Assets/MediaPipeUnityDots/Runtime/Plugins/Windows/x86_64"
BRIDGE = "mpud_bridge.dll"
TARGET = f"//mediapipe/mpud_bridge:{BRIDGE}"
# 빌드 도구와, 별도로 고지하는 동적 OpenCV는 정적 의존성에서 제외한다.
EXCLUDED_REPOSITORIES = {"bazel_tools", "rules_cc~", "windows_opencv"}


def write_text(path: Path, text: str) -> None:
    path.write_text(text.replace("\r\n", "\n"), encoding="utf-8", newline="\n")


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8", errors="replace")


def source_digest(path: Path) -> str:
    """체크아웃의 줄바꿈 설정과 무관하게 같은 값을 얻도록 LF 기준으로 해시한다."""
    return hashlib.sha256(path.read_bytes().replace(b"\r\n", b"\n")).hexdigest()


def opencv_version(opencv: Path) -> str:
    header = read_text(opencv / "include/opencv2/core/version.hpp")
    return ".".join(
        re.search(rf"#define CV_VERSION_{part}\s+(\d+)", header).group(1)
        for part in ("MAJOR", "MINOR", "REVISION")
    )


def write_static_notices(output: Path) -> None:
    os.environ["HERMETIC_PYTHON_VERSION"] = "3.12"
    bazel = ("bazelisk", f"--bazelrc={Path(__file__).with_name('.bazelrc')}")
    # -c opt와 --config는 빌드와 같아야 실제로 링크한 의존 그래프를 조회한다.
    repositories = run(
        *bazel, "cquery", "--config=windows", "-c", "opt", f"deps({TARGET})", "--output=starlark",
        "--starlark:expr=target.label.workspace_name if 'CcInfo' in providers(target) else ''",
        cwd=UPSTREAM, capture=True,
    )
    external = Path(run(*bazel, "info", "output_base", cwd=UPSTREAM, capture=True).strip()) / "external"
    for repository in sorted(set(repositories.split()) - EXCLUDED_REPOSITORIES):
        source = (external / repository).resolve()
        candidates = license_files(source)
        if repository == "fft2d":
            candidates.append(source / "readme.txt")
        if not candidates:
            raise PackagingError(f"정적 의존성 고지를 찾을 수 없습니다: {repository}")
        sections = [
            f"Bazel C/C++ source dependency: {repository}\n"
            "상위 저장소의 고지를 함께 보존하며, 모든 하위 모듈이 링크됐다는 뜻은 아닙니다.\n"
        ]
        sections += [f"===== {path.relative_to(source).as_posix()} =====\n{read_text(path)}\n" for path in candidates]
        write_text(output / f"static-{safe_license_name(repository)}.txt", "\n".join(sections))


def write_opencv_notices(output: Path, opencv: Path, version: str) -> None:
    sections = [
        f"Dependency: OpenCV {version} official Windows build (opencv_world)\n",
        f"===== LICENSE =====\n{read_text(opencv / 'LICENSE')}\n",
    ]
    for path in sorted((opencv / "etc/licenses").iterdir()):
        # FFmpeg는 별도 플러그인 DLL이며 동봉하지 않는다.
        if path.name.startswith("ffmpeg"):
            continue
        if path.suffix == ".rtf":
            shutil.copyfile(path, output / f"opencv-{path.name}")
            sections.append(f"===== {path.name} =====\nSee opencv-{path.name}\n")
        else:
            sections.append(f"===== {path.name} =====\n{read_text(path)}\n")
    write_text(output / "opencv.txt", "\n".join(sections))


def write_manifest(binaries: list[Path], version: str, notices: list[Path]) -> None:
    lines = [
        "MediaPipeUnityDots Windows x64 native bundle",
        "architecture: x86_64",
        f"bundle-bytes: {sum(path.stat().st_size for path in binaries)}",
        f"bundle-files: {len(binaries)}",
        "runtime-prerequisite: Microsoft Visual C++ 2015-2022 Redistributable x64 (not bundled)",
        f"mediapipe-commit: {run('git', 'rev-parse', 'HEAD', cwd=UPSTREAM, capture=True).strip()}",
        f"bazel-version: {(UPSTREAM / '.bazelversion').read_text().strip()}",
        f"opencv-version: {version}",
    ]
    for path in binaries:
        lines += [
            f"bundle: {path.name}",
            f"source: {'bridge' if path.name == BRIDGE else 'opencv official windows build'}",
            f"size: {path.stat().st_size}",
            f"sha256: {sha256_file(path)}",
        ]
    lines.append("build-input-hash: sha256 of LF-normalized source")
    for directory in ("Bridge", "Build", "Patches"):
        for source in sorted((NATIVE_ROOT / directory).rglob("*")):
            if source.is_file() and "__pycache__" not in source.parts:
                lines.append(f"build-input: {source.relative_to(NATIVE_ROOT).as_posix()} sha256={source_digest(source)}")
    lines.append("license-files:")
    lines += [f"  ThirdPartyLicenses/{path.name}" for path in notices]
    write_text(DESTINATION / "native-dependency-manifest.txt", "\n".join(lines) + "\n")


def package(opencv: Path) -> None:
    worlds = sorted(ARTIFACTS.glob("opencv_world*.dll"))
    if len(worlds) != 1 or not (ARTIFACTS / BRIDGE).is_file():
        raise PackagingError(f"{ARTIFACTS}에 {BRIDGE}와 opencv_world DLL 1개가 필요합니다. BuildWindowsEditor를 먼저 실행하세요.")
    official = opencv / "x64/vc16/bin" / worlds[0].name
    if not official.is_file() or sha256_file(official) != sha256_file(worlds[0]):
        raise PackagingError(f"OpenCV DLL이 라이선스를 가져올 배포본과 다릅니다: {official}")
    for source in (ARTIFACTS / BRIDGE, worlds[0]):
        if source.stat().st_size >= MAX_BINARY_BYTES:
            raise PackagingError(f"{source.name}가 Git 파일 한도인 100 MiB 이상입니다.")

    version = opencv_version(opencv)
    licenses = DESTINATION / "ThirdPartyLicenses"
    licenses.mkdir(parents=True, exist_ok=True)
    # Unity GUID를 유지하기 위해 .meta는 남기고 고지 원문만 다시 만든다.
    for old in licenses.iterdir():
        if old.suffix != ".meta":
            old.unlink()
    write_static_notices(licenses)
    write_opencv_notices(licenses, opencv, version)
    write_text(licenses / "mediapipe.txt", "Dependency: MediaPipe upstream\n\n" + read_text(UPSTREAM / "LICENSE"))
    for meta in licenses.glob("*.meta"):
        if not meta.with_suffix("").exists():
            meta.unlink()

    binaries = []
    for source in (ARTIFACTS / BRIDGE, worlds[0]):
        target = DESTINATION / source.name
        if target.exists():
            target.chmod(0o666)
        shutil.copyfile(source, target)
        binaries.append(target)
    notices = sorted(path for path in licenses.iterdir() if path.suffix != ".meta")
    write_text(
        DESTINATION / "THIRD_PARTY_LICENSES.txt",
        "MediaPipeUnityDots Windows native dependency notices\n"
        + "".join(f"\n\n######## {path.name} ########\n\n{read_text(path)}" for path in notices if path.suffix == ".txt"),
    )
    write_manifest(binaries, version, notices)
    print(f"[Package] {len(binaries)} DLL, {sum(path.stat().st_size for path in binaries)} bytes, {len(notices)} notices")
    print(f"[Package] {DESTINATION}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--opencv", type=Path, default=Path(os.environ.get("OPENCV_ROOT", r"C:\opencv\build")))
    args = parser.parse_args()
    try:
        package(args.opencv)
    except (OSError, PackagingError) as error:
        print(f"[Error] {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
