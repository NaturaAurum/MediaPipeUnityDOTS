# Native

네이티브 브리지 **개발/재빌드용** 문서입니다. UPM 소비자는 패키지에 동봉된 dylib/DLL을 사용하므로 Homebrew나 Bazel을 설치하지 않습니다.

## 빌드 기준

- MediaPipe submodule: `v1.5.0`, `e8d09278e6b868635011a1c95f2863772be20606`. `BuildMacosEditor.sh`가 다른 HEAD를 거부합니다.
- Bazel: upstream `.bazelversion`의 `7.7.0`. `BuildMacosEditor.sh`가 다른 버전을 거부합니다.
- 빌드 호스트: macOS Apple Silicon, Xcode/Command Line Tools, `python3`, `bazelisk`, Homebrew `opencv@4`.
- MediaPipe의 hermetic Python은 `3.11`로 고정합니다. 로컬 기본 Python 버전과 구분합니다.
- 동봉 OpenCV는 `4.14.0_6`, libomp는 `23.1.0`입니다. 빌드 호스트에 설치된 버전과 다를 수 있습니다.

```bash
git submodule update --init
Native/Build/BuildMacosEditor.sh
Native/Build/CopyArtifactsToUnity.sh
```

모델은 컴파일에 필요하지 않습니다. 추론 검증 전에 별도로 `Native/Build/DownloadModels.sh` 또는 Unity의 모델 메뉴를 실행합니다. 다운로드 기준은 패키지의 `EditorTool/ModelManifest.txt` 하나를 공유합니다.

## Windows x64 빌드

실험 지원인 Windows 동봉 DLL은 macOS(`v1.5.0`)와 달리 MediaPipe `v1.0.0`(`6d31f1eb`)으로 빌드했습니다. 아래 명령은 현재 서브모듈을 사용하므로 기존 DLL을 재현하지 않습니다. Windows 매니페스트의 빌드 입력 해시는 DLL을 만들 당시의 기록이며 현재 공통 패치와 빌드 스크립트에는 일치하지 않습니다.

- 필요 도구: Visual Studio 2022 C++ 워크로드, `bazelisk`, Git for Windows, OpenCV 4.10 공식 Windows 배포본(`C:\opencv\build`, 다른 경로는 `OPENCV_ROOT`로 지정)
- 검증 환경: Windows 11, MSVC 14.44, Bazel 7.4.1, OpenCV 4.10.0. 의존성을 처음 컴파일할 때는 수십 분이 걸릴 수 있습니다.

```powershell
git submodule update --init
Native\Build\BuildWindowsEditor.ps1
Native\Build\CopyArtifactsToUnityWindows.ps1
```

Git Bash에서는 같은 이름의 `.sh`를 사용합니다. 모델은 Git Bash에서 `Native/Build/DownloadModels.sh`를 실행하거나 Unity의 모델 메뉴로 받습니다. 샘플이 필요하면 `python Tools/ImportSamples.py`를 실행합니다.

결과는 `Runtime/Plugins/Windows/x86_64/`의 `mpud_bridge.dll`과 `opencv_world4100.dll`입니다. 동봉본을 갱신해 커밋할 때는 빌드 직후 아래 명령으로 라이선스 고지와 해시 기록까지 함께 만듭니다.

```powershell
python Native\Build\PackageWindowsNative.py
```

현재 번들은 DLL 2개, 74,163,200바이트입니다. OpenCV 공식 빌드(`opencv_world`)가 64,653,312바이트로 대부분을 차지합니다. 브리지는 동적 CRT(`/MD`)를 사용하므로 배포 대상 PC에는 Visual C++ 2015–2022 재배포 패키지가 필요합니다.

## 산출물

```text
Native/Bridge + Patches → Native/Upstream/mediapipe/mediapipe/mpud_bridge
    → Bazel
Native/Artifacts/MacosEditor/libmpud_bridge.dylib
    → PackageMacosNative.py
MediaPipeUnityDOTS/Assets/MediaPipeUnityDots/Runtime/Plugins/macOS/
    libmpud_bridge.dylib + 비시스템 전이 의존 dylib
    native-dependency-manifest.txt
    THIRD_PARTY_LICENSES.txt + ThirdPartyLicenses/
```

빌드 중간 산출물은 Git에서 제외하고, **패키지 내 완성된 dylib와 importer metadata는 Git에 포함**합니다. 현재 번들은 12개 arm64 dylib, 49,501,312바이트입니다. `.task`·`.onnx` 모델은 Git에 포함하지 않습니다.

`CopyArtifactsToUnity.sh`는 `PackageMacosNative.py`를 호출합니다. 패키징은 다음을 검사합니다.

1. 설치된 Homebrew 라이브러리로 교체하면 최소 OS가 올라갈 수 있어 기본적으로 저장소의 `Runtime/Plugins/macOS` 번들에서 의존 dylib 11개와 해당 고지를 재사용합니다. 매니페스트 해시를 확인하고 브리지만 재배치·서명합니다.
2. 의존 그래프의 arm64, 서명, `@loader_path`와 누락 파일을 검사합니다. 하나라도 Mach-O `minos`가 26.0을 넘으면 기존 번들을 교체하지 않습니다.
3. 빌드 입력 기록을 대조하고 Bazel 정적 고지, Unity importer, 바이너리 해시·크기·최소 OS를 갱신합니다.

다른 검증된 번들을 쓰려면 `MPUD_MACOS_BUNDLE`에 해당 디렉터리를 지정합니다. Homebrew에서 의존성을 갱신할 때는 `PackageMacosNative.sh`의 Python 명령에서 `--reuse-bundle` 인자만 빼고 실행한 뒤 고지·버전·지원 하한과 추론 결과를 확인합니다.

**최소 macOS 26.0**은 바이너리 기준입니다. `v1.5.0`을 macOS 26에서 직접 실행해 보지는 않았습니다. 최종 앱 서명·공증은 배포자가 담당합니다.

## 패치와 빌드 보정

`SyncBridgeIntoWorkspace.sh`는 `Native/Bridge/`를 복사하고 다음 패치를 멱등 적용합니다.

| 패치 | 역할 |
| --- | --- |
| `macos_arm64_compat.diff` | Apple Silicon Homebrew 경로와 `opencv@4` 지정 |
| `module_compat.diff` | `rules_java` 7.10.0에서 누락된 `tools/jdk` 패키지를 위해 7.11.0 사용 |
| `windows_cc20_compat.diff` | MSVC C++20 문법 호환 (Windows 전용) |
| `windows_opencv4_compat.diff` | OpenCV 3.4/4.x 라이브러리 이름 자동 탐지 (Windows 전용) |
| `windows_protobuf_compat.diff` | MSVC에서 쓰지 않는 `gzip_stream.h`(zlib) include 제외 (Windows 전용) |
| `opencv_minimal_macos.diff` | MediaPipe에서 실제 사용하는 OpenCV core/imgproc/calib3d 및 전이 의존으로 링크 범위 축소 |

v1.5.0은 Apple 도구 체인을 먼저 등록하고 OpenCV 4 헤더 경로를 사용합니다. Apple 도구 체인에 `LC_UUID`가 있고 zlib 1.3.1에는 충돌하던 `fdopen` 매크로가 없습니다. XNNPACK도 `XNN_ENABLE_ARM_SME=0`을 올바르게 지정하므로 fetch 후 소스를 수정하지 않습니다. `.bazelrc`의 `xnn_enable_arm_sme=false`, `xnn_enable_arm_sme2=false`는 Holistic에서 재현된 `SIGILL`을 피하기 위해 유지합니다.

Windows 전용 설정은 `.bazelrc`의 `windows` config에 있습니다. `rules_swift`가 요구하는 `swiftc.exe`는 `Native/Build/Stubs/swift_local_config`의 빈 저장소로 대체하고, protobuf JSON 파일 3개는 C++17로, `fused_batch_norm.cc`는 Eigen 강제 인라인 없이 컴파일합니다. 이름에 `macos`가 들어간 패치는 Windows에서 건너뜁니다.

submodule HEAD는 고정하고 동기화 복사본/패치 적용 결과를 upstream 커밋으로 만들지 않습니다. 기존 작업 디렉터리에 사용자 수정이 있으면 별도 깨끗한 checkout에서 재현하세요.

## 검증

### 실제 결과가 필요한 릴리스 검증

저장소의 `Tools/ConsumerSmoke/consumer_smoke.py`로 **지정 Git 리비전**을 빈 프로젝트에 설치합니다. 실제 사진으로 Hand/Face/Pose/Holistic 검출, raw/world 복사, One Euro 평활화, 소비자 필터, reset·미검출·dispose, macOS Mono Player를 검사합니다. Player는 네트워크와 Homebrew 파일 읽기를 차단합니다. 명령은 [루트 README](../README.md)에 있습니다.

현재 브리지의 SHA-256은 `native-dependency-manifest.txt`에서 확인합니다. 컴파일러·SDK·Homebrew 버전이 다르면 같은 소스에서도 해시가 달라질 수 있습니다.

### 네이티브 ABI 스모크

빌드와 모델 준비 후 upstream workspace에서 실행합니다.

```bash
bazelisk --bazelrc=../../Build/.bazelrc build -c opt //mediapipe/mpud_bridge:mpud_smoke_test
bazel-bin/mediapipe/mpud_bridge/mpud_smoke_test ../../../MediaPipeUnityDOTS/Assets/StreamingAssets/MediaPipe/Models
```

합성 입력의 create/submit/poll/destroy를 확인하며 성공 표시는 `SMOKE OK`입니다. 실제 랜드마크 검출 성공을 대신하는 검사는 아닙니다.

## 라이선스

[패키지 Third Party Notices](../MediaPipeUnityDOTS/Assets/MediaPipeUnityDots/Third%20Party%20Notices.md)를 확인하세요. 특히 OpenBLAS를 통해 동봉되는 GNU 런타임에는 GNU 라이선스와 해당 예외가 적용됩니다. 라이선스 원문·NOTICE·대응 소스 안내를 유지해야 하며 전체 번들을 MIT로 재표기하지 않습니다. 바이너리를 교체하면 의존 그래프, 고지, 대응 소스, 지원 하한과 소비자 검증을 함께 갱신합니다.
