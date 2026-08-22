using System;
using System.Runtime.InteropServices;
using System.Text;
using MediaPipeUnityDots.Runtime.Interop;
using UnityEngine;

namespace MediaPipeUnityDots.Sample.HandTracking.Scripts
{
    public class NativeSmokeTest : MonoBehaviour
    {
        private void Start()
        {
            Debug.Log("[MPUD Smoke] === Native Bridge Smoke Test ===");

            if (!MpudBridge.IsAvailable)
            {
                Debug.LogWarning($"[MPUD Smoke] Native library not available: {MpudBridge.GetLoadErrorHint()} — GetLastError: {MpudBridge.GetLastError()}");
                Debug.Log("[MPUD Smoke] === Smoke Test Complete (no crash - library missing) ===");
                return;
            }

            var err = MpudBridge.GetLastError();
            Debug.Log($"[MPUD Smoke] Initial error state: {err}");

            var modelPath = System.IO.Path.Combine(
                Application.streamingAssetsPath,
                "MediaPipe/Models/hand_landmarker.task");

            var modelPathNative = MarshalStringToUtf8(modelPath);
            try
            {
                var config = new MpudHandTrackerConfig
                {
                    modelAssetPath = modelPathNative,
                    numHands = 1,
                    minDetectionConfidence = 0.5f,
                    minTrackingConfidence = 0.5f,
                    runningMode = 1,
                };

                IntPtr tracker = IntPtr.Zero;
                int status;
                try
                {
                    status = MpudBridge.mpud_create_hand_tracker(ref config, out tracker);
                }
                catch (DllNotFoundException exception)
                {
                    Debug.LogError($"[MPUD Smoke] DllNotFound: {exception.Message} — {MpudBridge.GetLoadErrorHint()}");
                    Debug.Log("[MPUD Smoke] === Smoke Test Complete (DllNotFound - build required) ===");
                    return;
                }
                catch (EntryPointNotFoundException exception)
                {
                    Debug.LogError($"[MPUD Smoke] EntryPointNotFound: {exception.Message}");
                    return;
                }
                catch (BadImageFormatException exception)
                {
                    Debug.LogError($"[MPUD Smoke] BadImageFormat: {exception.Message}");
                    return;
                }

                Debug.Log($"[MPUD Smoke] create_hand_tracker status: {status}");

                if (status != MpudStatus.Ok)
                {
                    Debug.LogWarning($"[MPUD Smoke] create failed: {MpudBridge.GetLastError()}");
                }
                else
                {
                    try
                    {
                        MpudBridge.mpud_destroy_hand_tracker(tracker);
                        Debug.Log("[MPUD Smoke] destroy_hand_tracker completed");
                    }
                    catch (Exception exception)
                    {
                        Debug.LogWarning($"[MPUD Smoke] destroy failed: {exception.Message}");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(modelPathNative);
            }

            Debug.Log("[MPUD Smoke] === Smoke Test Complete (no crash) ===");
        }

        private static IntPtr MarshalStringToUtf8(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }
    }
}
