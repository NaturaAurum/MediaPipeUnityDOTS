using System;
using System.Runtime.InteropServices;

namespace MediaPipeUnityDots.Runtime.Interop
{
    /// <summary>
    /// MediaPipe Hand Tracker 네이티브 브리지 P/Invoke 래퍼.
    /// 모든 메서드는 메인 스레드에서 호출할 것 (thread_local 에러 저장소 주의).
    /// Windows/macOS 모두 DllName = "mpud_bridge"로 통일 — Unity가 플랫폼별로
    /// libmpud_bridge.dylib (macOS) / mpud_bridge.dll (Windows)로 해석한다.
    /// </summary>
    public static class MpudBridge
    {
        private const string DllName = "mpud_bridge";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_create_hand_tracker(
            ref MpudHandTrackerConfig config, out IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_start_hand_tracker(IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpud_destroy_hand_tracker(IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_submit_frame(
            IntPtr tracker, ref MpudImageFrame frame);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_try_get_latest_result(
            IntPtr tracker, out MpudHandResult result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpud_get_last_error();

        /// <summary>
        /// 네이티브 라이브러리 로드 가능 여부. DllNotFound/BadImage/EntryPoint를 catch한다.
        /// </summary>
        public static bool IsAvailable
        {
            get
            {
                try
                {
                    IntPtr ptr = mpud_get_last_error();
                    return true;
                }
                catch (DllNotFoundException)
                {
                    return false;
                }
                catch (EntryPointNotFoundException)
                {
                    return false;
                }
                catch (BadImageFormatException)
                {
                    return false;
                }
            }
        }

        public static string GetLastError()
        {
            try
            {
                IntPtr ptr = mpud_get_last_error();
                return ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(ptr);
            }
            catch (DllNotFoundException exception)
            {
                return $"mpud_bridge not loaded: {exception.Message} — Windows: Native/Build/BuildWindowsEditor.ps1 + CopyArtifactsToUnityWindows.ps1 실행 필요 / macOS: Native/Build/BuildMacosEditor.sh + CopyArtifactsToUnity.sh";
            }
            catch (EntryPointNotFoundException exception)
            {
                return $"mpud_bridge entry point missing: {exception.Message}";
            }
            catch (BadImageFormatException exception)
            {
                return $"mpud_bridge bad image (x86/x64 mismatch?): {exception.Message} — Windows는 x86_64, macOS는 arm64 확인";
            }
        }

        public static string GetLoadErrorHint()
        {
            if (IsAvailable)
            {
                return string.Empty;
            }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return "mpud_bridge.dll not found. Run: Native/Build/BuildWindowsEditor.ps1 (+ CopyArtifactsToUnityWindows.ps1). Requires Visual Studio 2022, Bazelisk, Python 3.12, OpenCV (C:\\opencv\\build or set OPENCV_ROOT).";
#elif UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
            return "libmpud_bridge.dylib not found. Run: Native/Build/BuildMacosEditor.sh + CopyArtifactsToUnity.sh. Requires Xcode CLT, Bazelisk, Python 3.12, OpenCV 4 (brew install opencv).";
#else
            return "mpud_bridge not found. Check Native/README.md for platform build steps.";
#endif
        }
    }

    /// <summary>
    /// MediaPipe Face Tracker 네이티브 브리지 P/Invoke 래퍼.
    /// 모든 메서드는 메인 스레드에서 호출할 것 (thread_local 에러 저장소 주의, hand와 별개).
    /// </summary>
    public static class MpudFaceBridge
    {
        private const string DllName = "mpud_bridge";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_create_face_tracker(
            ref MpudFaceTrackerConfig config, out IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpud_destroy_face_tracker(IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_submit_face_frame(
            IntPtr tracker, ref MpudImageFrame frame);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_try_get_latest_face_result(
            IntPtr tracker, out MpudFaceResult result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpud_get_last_face_error();

        public static string GetLastFaceError()
        {
            var ptr = mpud_get_last_face_error();
            return ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(ptr);
        }
    }
    /// <summary>
    /// MediaPipe Pose Tracker 네이티브 브리지 P/Invoke 래퍼.
    /// 모든 메서드는 메인 스레드에서 호출할 것 (thread_local 에러 저장소 주의, hand/face와 별개).
    /// </summary>
    public static class MpudPoseBridge
    {
        private const string DllName = "mpud_bridge";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_create_pose_tracker(
            ref MpudPoseTrackerConfig config, out IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpud_destroy_pose_tracker(IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_submit_pose_frame(
            IntPtr tracker, ref MpudImageFrame frame);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_try_get_latest_pose_result(
            IntPtr tracker, out MpudPoseResult result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpud_get_last_pose_error();

        public static string GetLastPoseError()
        {
            var ptr = mpud_get_last_pose_error();
            return ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(ptr);
        }
    }
    /// <summary>
    /// MediaPipe Holistic Tracker 네이티브 브리지 P/Invoke 래퍼.
    /// 모든 메서드는 메인 스레드에서 호출할 것 (thread_local 에러 저장소 주의, 다른 bridge와 별개).
    /// </summary>
    public static class MpudHolisticBridge
    {
        private const string DllName = "mpud_bridge";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_create_holistic_tracker(
            ref MpudHolisticTrackerConfig config, out IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void mpud_destroy_holistic_tracker(IntPtr tracker);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_submit_holistic_frame(
            IntPtr tracker, ref MpudImageFrame frame);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int mpud_try_get_latest_holistic_result(
            IntPtr tracker, out MpudHolisticResult result);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr mpud_get_last_holistic_error();

        public static string GetLastHolisticError()
        {
            var ptr = mpud_get_last_holistic_error();
            return ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(ptr);
        }
    }
}
