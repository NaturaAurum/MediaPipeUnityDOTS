using System;
using System.Runtime.InteropServices;
using System.Text;
using MediaPipeUnityDots.Runtime.Input;
using MediaPipeUnityDots.Runtime.Interop;
using UnityEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 네이티브 hand tracker의 유일한 핸들 소유자.
    /// create -> start -> submit/poll 반복 -> destroy 순서를 보장한다.
    /// </summary>
    public sealed class HandTrackingService : IDisposable
    {
        private const float MinDetectionConfidence = 0.5f;
        private const float MinTrackingConfidence = 0.5f;
        private const int RunningModeVideo = 1;

        private readonly HandTrackingSnapshot _snapshot;
        private readonly MonotonicTimestampGenerator _timestampGenerator;
        private readonly SubmitStampMap _stampMap = new();
        private readonly SubmitGate _submitGate = new();
        private readonly TrackerWorker<MpudHandResult> _worker;
        private bool _disposed;
        private TrackingResultStatus _latestStatus;
        private TrackingResultMetadata _latestMetadata;
        private string _latestError;
        private long _lastSubmittedTimestampUs;
        private long _lastResultTimestampUs;


        public HandTrackingService(string modelPath, int numHands = 2)
        {
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                throw new ArgumentException("modelPath must not be null or empty.", nameof(modelPath));
            }

            if (numHands < 1)
            {
                numHands = 1;
            }
            else if (numHands > MpudHandResult.MaxHands)
            {
                numHands = MpudHandResult.MaxHands;
            }

            Debug.Assert(
                Marshal.SizeOf<MpudHandResult>() == MpudHandResult.ExpectedSize,
                "MpudHandResult ABI mismatch with native bridge.");
            _snapshot = new HandTrackingSnapshot();
            _timestampGenerator = new MonotonicTimestampGenerator();
            _worker = new TrackerWorker<MpudHandResult>("HandTracker", new HandWorkerBody(modelPath, numHands));
            _latestStatus = TrackingResultStatus.Waiting;
            _latestMetadata = TrackingResultMetadata.Empty(_latestStatus);
        }
        internal HandTrackingService(ITrackerWorkerBody<MpudHandResult> body)
        {
            if (body == null)
            {
                throw new ArgumentNullException(nameof(body));
            }

            _snapshot = new HandTrackingSnapshot();
            _timestampGenerator = new MonotonicTimestampGenerator();
            _worker = new TrackerWorker<MpudHandResult>("HandTracker.Test", body);
            _latestStatus = TrackingResultStatus.Waiting;
            _latestMetadata = TrackingResultMetadata.Empty(_latestStatus);
        }

        public bool LatestIsValid => _snapshot.IsValid;

        public TrackingResultStatus LatestStatus => _latestStatus;

        public TrackingResultMetadata LatestMetadata => _latestMetadata;

        public string LatestError => _latestError;

        public int LatestHandedness => _snapshot.Handedness;

        public float LatestScore => _snapshot.Score;

        public int LatestLandmarkCount => _snapshot.LandmarkCount;

        public long LatestTimestampUs => _snapshot.TimestampUs;

        public long LatestFrameCount => _snapshot.FrameCount;

        public long LatestCaptureId => _snapshot.CaptureId;

        public long LatestCaptureTimestampUs => _snapshot.CaptureTimestampUs;

        public long LatestCaptureEpoch => _snapshot.CaptureEpoch;

        public int LatestHandCount => _snapshot.HandCount;
        public int GetLatestHandedness(int hand)
        {
            ThrowIfDisposed();
            return _snapshot.GetHandedness(hand);
        }

        public float GetLatestScore(int hand)
        {
            ThrowIfDisposed();
            return _snapshot.GetScore(hand);
        }

        public int GetLatestLandmarkCount(int hand)
        {
            ThrowIfDisposed();
            return _snapshot.GetLandmarkCount(hand);
        }

        /// <summary>
        /// 새 캡처를 제출한다. 중복 캡처·미생성 시 false. 호출자 버퍼는 소유 슬롯에 복사된다.
        /// flipVertically=true이면 소유 슬롯에서 상하 반전 후 submit.
        /// </summary>
        public bool TrySubmit(Color32[] pixels, int width, int height, bool flipVertically, CaptureStamp stamp)
            => TrySubmit(pixels, width, height, flipVertically, stamp, false);

        private bool TrySubmit(Color32[] pixels, int width, int height, bool flipVertically, CaptureStamp stamp, bool lateRetry)
        {
            ThrowIfDisposed();

            if (!_worker.CanSubmit(lateRetry))
            {
                return false;
            }

            if (pixels == null)
            {
                throw new ArgumentNullException(nameof(pixels));
            }

            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height));
            }

            var pixelCount = checked(width * height);
            if (pixels.Length != pixelCount)
            {
                throw new ArgumentException("pixels length must match width * height.", nameof(pixels));
            }

            if (!_submitGate.Offer(stamp))
            {
                return false;
            }

            _submitGate.CopyInput(pixels, width, height, flipVertically);

            var submitTimestampUs = _timestampGenerator.NextTimestampUs();
            _lastSubmittedTimestampUs = submitTimestampUs;
            var item = new TrackerWorkItem
            {
                Stamp = stamp,
                Pixels = _submitGate.Input,
                Width = width,
                Height = height,
                SubmitTimestampUs = submitTimestampUs,
            };
            if (!_worker.TrySubmit(in item, lateRetry))
            {
                _submitGate.Reset();
                return false;
            }

            _stampMap.Register(submitTimestampUs, stamp);
            return true;
        }

        /// <summary>
        /// 완료 슬롯을 한 번만 소비한다. Waiting은 아직 완료가 없음을 뜻한다.
        /// </summary>
        public TrackingResultStatus Poll()
        {
            if (_disposed)
            {
                return TrackingResultStatus.Disposed;
            }

            if (!_worker.TryTake(out var completion))
            {
                return TrackingResultStatus.Waiting;
            }

            if (!completion.Ok)
            {
                _snapshot.ResetToEmpty();
                _latestError = completion.Error ?? _worker.FaultError ?? "hand worker failed.";
                _latestStatus = TrackingResultStatus.Error;
                _latestMetadata = new TrackingResultMetadata(
                    _latestStatus, 0, completion.Stamp.CaptureId, completion.Stamp.CaptureTimestampUs,
                    completion.Stamp.CaptureEpoch, 0, completion.Generation, _lastSubmittedTimestampUs);
                MpudLog.Error("[MPUD] " + _latestError);
                return _latestStatus;
            }

            var result = completion.Result;
            if (_lastResultTimestampUs > 0 && result.timestampUs <= _lastResultTimestampUs)
            {
                _snapshot.ResetToEmpty();
                _latestError = null;
                _latestStatus = TrackingResultStatus.Stale;
                _latestMetadata = new TrackingResultMetadata(
                    _latestStatus, result.timestampUs, completion.Stamp.CaptureId,
                    completion.Stamp.CaptureTimestampUs, completion.Stamp.CaptureEpoch,
                    0, completion.Generation, _lastSubmittedTimestampUs);
                return _latestStatus;
            }

            _lastResultTimestampUs = result.timestampUs;
            _snapshot.UpdateFrom(ref result);
            if (!_stampMap.TryTake(result.timestampUs, out var resolved))
            {
                resolved = completion.Stamp;
            }

            _snapshot.SetCaptureStamp(resolved);
            _latestError = null;
            _latestStatus = _snapshot.IsValid
                ? TrackingResultStatus.Success
                : TrackingResultStatus.NoDetection;
            _latestMetadata = new TrackingResultMetadata(
                _latestStatus, _snapshot.TimestampUs, _snapshot.CaptureId,
                _snapshot.CaptureTimestampUs, _snapshot.CaptureEpoch, _snapshot.FrameCount,
                completion.Generation, result.timestampUs);
            return _latestStatus;
        }


        /// <summary>
        /// 최신 스냅샷의 landmark를 caller-owned destination에 복사한다.
        /// HandTrackingSnapshot.CopyLandmarksTo 위임.
        /// </summary>
        public int CopyLatestLandmarksTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyLandmarksTo(destination);
        }

        /// <summary>
        /// 지정 손의 최신 landmark를 caller-owned destination에 복사한다.
        /// </summary>
        public int CopyLatestHandLandmarksTo(int hand, MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyHandLandmarksTo(hand, destination);
        }

        /// <summary>
        /// 지정 손의 최신 월드 landmark(미터)를 caller-owned destination에 복사한다.
        /// </summary>
        public int CopyLatestHandWorldLandmarksTo(int hand, MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyHandWorldLandmarksTo(hand, destination);
        }

        /// <summary>
        /// tracker를 destroy + recreate한다.
        /// snapshot과 timestampGen을 초기화한다.
        /// timestamp generator reset은 이 경로에서만 수행한다.
        /// </summary>
        public void ResetTracker()
        {
            ThrowIfDisposed();

            _worker.RequestReset();
            _snapshot.ResetToEmpty();
            _stampMap.Clear();
            _submitGate.Reset();
            _timestampGenerator.ResetForRecreate();
            _lastSubmittedTimestampUs = 0;
            _lastResultTimestampUs = 0;
            _latestError = null;
            _latestStatus = TrackingResultStatus.Reset;
            _latestMetadata = TrackingResultMetadata.Empty(_latestStatus, _worker.Generation);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _snapshot.ResetToEmpty();
            _disposed = true;
            _worker.Dispose();
            _latestError = null;
            _latestStatus = TrackingResultStatus.Disposed;
            _latestMetadata = TrackingResultMetadata.Empty(_latestStatus, _worker.Generation);
            if (_worker.ShutdownError != null)
            {
                MpudLog.Error($"[MPUD] hand worker shutdown: {_worker.ShutdownError}");
            }
        }

        // 네이티브 호출 전담. 모든 메서드는 워커 스레드에서 실행된다(Unity API 호출 금지).
        private sealed class HandWorkerBody : ITrackerWorkerBody<MpudHandResult>
        {
            private readonly string _modelPath;
            private readonly int _numHands;
            private IntPtr _trackerHandle;

            public HandWorkerBody(string modelPath, int numHands)
            {
                _modelPath = modelPath;
                _numHands = numHands;
            }

            public void Create()
            {
                var modelPathNative = MarshalStringToUtf8(_modelPath);
                try
                {
                    var config = new MpudHandTrackerConfig
                    {
                        modelAssetPath = modelPathNative,
                        numHands = _numHands,
                        minDetectionConfidence = MinDetectionConfidence,
                        minTrackingConfidence = MinTrackingConfidence,
                        runningMode = RunningModeVideo,
                    };

                    var createStatus = MpudBridge.mpud_create_hand_tracker(ref config, out var trackerHandle);
                    if (createStatus != MpudStatus.Ok)
                    {
                        throw new InvalidOperationException($"[MPUD] create_hand_tracker failed ({createStatus}): {MpudBridge.GetLastError()}");
                    }

                    var startStatus = MpudBridge.mpud_start_hand_tracker(trackerHandle);
                    if (startStatus != MpudStatus.Ok)
                    {
                        var error = MpudBridge.GetLastError();
                        MpudBridge.mpud_destroy_hand_tracker(trackerHandle);
                        throw new InvalidOperationException($"[MPUD] start_hand_tracker failed ({startStatus}): {error}");
                    }

                    _trackerHandle = trackerHandle;
                }
                finally
                {
                    Marshal.FreeHGlobal(modelPathNative);
                }
            }

            public bool Invoke(in TrackerWorkItem item, out MpudHandResult completed, out string error)
            {
                completed = default;
                error = null;

                var submitPixels = item.Pixels;
                var pixelCount = checked(item.Width * item.Height);
                if (submitPixels == null || submitPixels.Length < pixelCount)
                {
                    error = "[MPUD] submit_frame skipped: invalid input buffer.";
                    return false;
                }

                GCHandle pinnedHandle = default;
                try
                {
                    pinnedHandle = GCHandle.Alloc(submitPixels, GCHandleType.Pinned);
                    var frame = ImageFrameConverter.CreateFrame(
                        pinnedHandle,
                        item.Width,
                        item.Height,
                        item.SubmitTimestampUs);

                    var submitStatus = MpudBridge.mpud_submit_frame(_trackerHandle, ref frame);
                    if (submitStatus != MpudStatus.Ok)
                    {
                        error = $"[MPUD] submit_frame failed ({submitStatus}): {MpudBridge.GetLastError()}";
                        return false;
                    }
                }
                finally
                {
                    if (pinnedHandle.IsAllocated)
                    {
                        pinnedHandle.Free();
                    }
                }

                var pollStatus = MpudBridge.mpud_try_get_latest_result(_trackerHandle, out var result);
                if (pollStatus == MpudStatus.Ok)
                {
                    completed = result;
                    return true;
                }

                if (pollStatus != MpudStatus.NoResult)
                {
                    error = $"[MPUD] try_get_latest_result failed ({pollStatus}): {MpudBridge.GetLastError()}";
                }

                return false;
            }

            public void ResetBody()
            {
                DestroyTracker();
                Create();
            }

            public void Destroy()
            {
                DestroyTracker();
            }

            private void DestroyTracker()
            {
                if (_trackerHandle == IntPtr.Zero)
                {
                    return;
                }

                MpudBridge.mpud_destroy_hand_tracker(_trackerHandle);
                _trackerHandle = IntPtr.Zero;
            }
        }

        internal bool TrySubmitLatest(WebcamFrameProvider source, bool lateRetry = false)
        {
            var stamp = source.LatestStamp;
            return _submitGate.CanOffer(stamp) && _worker.CanSubmit(lateRetry)
                && source.LatestPixels is { } pixels
                && TrySubmit(pixels, source.LatestPixelWidth, source.LatestPixelHeight, source.LatestFlipVertically, stamp, lateRetry);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(HandTrackingService));
            }
        }

        private static IntPtr MarshalStringToUtf8(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }
    }
}
