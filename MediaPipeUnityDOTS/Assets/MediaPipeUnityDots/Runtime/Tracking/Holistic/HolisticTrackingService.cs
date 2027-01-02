using System;
using System.Runtime.InteropServices;
using MediaPipeUnityDots.Runtime.Input;
using MediaPipeUnityDots.Runtime.Interop;
using UnityEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 네이티브 holistic tracker의 유일한 핸들 소유자.
    /// create -> submit/poll 반복 -> destroy 순서를 보장한다.
    /// </summary>
    public sealed class HolisticTrackingService : IDisposable
    {
        private readonly HolisticTrackingSnapshot _snapshot;
        private readonly MonotonicTimestampGenerator _timestampGenerator;
        private readonly SubmitStampMap _stampMap = new();
        private readonly SubmitGate _submitGate = new();
        private readonly SubmitGate _alternateInput = new();
        private bool _useAlternate;
        private readonly TrackerWorker<MpudHolisticResult> _worker;
        private bool _disposed;
        private TrackingResultStatus _latestStatus;
        private TrackingResultMetadata _latestMetadata;
        private string _latestError;
        private long _lastSubmittedTimestampUs;
        private long _lastResultTimestampUs;

        public HolisticTrackingService(
            string modelPath,
            float minDetectionConfidence = 0.5f,
            float minPresenceConfidence = 0.5f)
            : this(new HolisticWorkerBody(modelPath, minDetectionConfidence, minPresenceConfidence))
        {
        }

        internal HolisticTrackingService(ITrackerWorkerBody<MpudHolisticResult> body)
        {
            Debug.Assert(
                Marshal.SizeOf<MpudHolisticResult>() == MpudHolisticResult.ExpectedSize,
                "MpudHolisticResult ABI mismatch with native bridge.");
            _snapshot = new HolisticTrackingSnapshot();
            _timestampGenerator = new MonotonicTimestampGenerator();
            _worker = new TrackerWorker<MpudHolisticResult>("HolisticTracker", body, bufferNext: true);
            _latestStatus = TrackingResultStatus.Waiting;
            _latestMetadata = TrackingResultMetadata.Empty(_latestStatus);
        }

        public bool LatestIsValid => _snapshot.IsValid;

        public TrackingResultStatus LatestStatus => _latestStatus;

        public TrackingResultMetadata LatestMetadata => _latestMetadata;

        public string LatestError => _latestError;

        public int LatestFaceLandmarkCount => _snapshot.FaceLandmarkCount;

        public int LatestPoseLandmarkCount => _snapshot.PoseLandmarkCount;

        public int LatestLeftHandLandmarkCount => _snapshot.LeftHandLandmarkCount;

        public int LatestRightHandLandmarkCount => _snapshot.RightHandLandmarkCount;

        public long LatestTimestampUs => _snapshot.TimestampUs;

        public long LatestFrameCount => _snapshot.FrameCount;

        public long LatestCaptureId => _snapshot.CaptureId;

        public long LatestCaptureTimestampUs => _snapshot.CaptureTimestampUs;

        public long LatestCaptureEpoch => _snapshot.CaptureEpoch;

        /// <summary>
        /// 추론은 직렬로 실행하고 새 캡처 한 건까지 미리 접수한다.
        /// 호출자 픽셀은 워커 소유 슬롯에 복사한다.
        /// </summary>
        public bool TrySubmit(Color32[] pixels, int width, int height, bool flipVertically, CaptureStamp stamp)
            => TrySubmit(pixels, width, height, flipVertically, stamp, false);

        private bool TrySubmit(Color32[] pixels, int width, int height, bool flipVertically, CaptureStamp stamp, bool lateRetry)
        {
            ThrowIfDisposed();

            // IsAccepting 확인 전에는 호출자 버퍼를 읽거나 복사하지 않는다.
            if (!_worker.CanSubmit(lateRetry))
            {
                return false;
            }

            if (stamp.CaptureId == 0)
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

            if (!_submitGate.CanOffer(stamp))
            {
                return false;
            }

            // 직전 입력은 아직 네이티브에서 읽을 수 있다. 수락한 순서대로 두 버퍼를 교대한다.
            var slot = _useAlternate ? _alternateInput : _submitGate;
            slot.CopyInput(pixels, width, height, flipVertically);
            var submitTimestampUs = _timestampGenerator.NextTimestampUs();
            _lastSubmittedTimestampUs = submitTimestampUs;
            var item = new TrackerWorkItem
            {
                Stamp = stamp,
                Pixels = slot.Input,
                Width = width,
                Height = height,
                SubmitTimestampUs = submitTimestampUs,
            };

            // 사전 확인 뒤 이전 추론이 끝나면 거절될 수 있다. 수락된 캡처만 기록한다.
            if (!_worker.TrySubmit(in item, lateRetry))
            {
                return false;
            }

            _submitGate.Offer(stamp);
            _useAlternate = !_useAlternate;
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
                _latestError = completion.Error ?? _worker.FaultError ?? "holistic worker failed.";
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


        public int CopyLatestFaceTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyFaceTo(destination);
        }

        public int CopyLatestPoseTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyPoseTo(destination);
        }

        public int CopyLatestLeftHandTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyLeftHandTo(destination);
        }

        public int CopyLatestRightHandTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyRightHandTo(destination);
        }

        public int CopyLatestPoseWorldTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyPoseWorldTo(destination);
        }

        public int CopyLatestLeftHandWorldTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyLeftHandWorldTo(destination);
        }

        public int CopyLatestRightHandWorldTo(MpudNormalizedLandmark[] destination)
        {
            ThrowIfDisposed();
            return _snapshot.CopyRightHandWorldTo(destination);
        }

        /// <summary>
        /// 워커 세대를 먼저 무효화한 뒤 메인 스레드 스냅샷을 비운다.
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
                MpudLog.Error($"[MPUD] holistic worker shutdown: {_worker.ShutdownError}");
            }
        }

        // 네이티브 호출 전담. 모든 메서드는 워커 스레드에서 실행된다(Unity API 호출 금지).
        private sealed class HolisticWorkerBody : ITrackerWorkerBody<MpudHolisticResult>
        {
            private readonly string _modelPath;
            private readonly float _minDetectionConfidence;
            private readonly float _minPresenceConfidence;
            private IntPtr _trackerHandle;

            public HolisticWorkerBody(string modelPath, float minDetectionConfidence, float minPresenceConfidence)
            {
                if (string.IsNullOrWhiteSpace(modelPath))
                {
                    throw new ArgumentException("modelPath must not be null or empty.", nameof(modelPath));
                }

                _modelPath = modelPath;
                _minDetectionConfidence = minDetectionConfidence;
                _minPresenceConfidence = minPresenceConfidence;
            }

            public void Create()
            {
                var modelPathNative = MarshalStringToUtf8(_modelPath);
                try
                {
                    var config = new MpudHolisticTrackerConfig
                    {
                        modelAssetPath = modelPathNative,
                        minDetectionConfidence = _minDetectionConfidence,
                        minPresenceConfidence = _minPresenceConfidence,
                    };

                    var createStatus = MpudHolisticBridge.mpud_create_holistic_tracker(ref config, out var trackerHandle);
                    if (createStatus != MpudStatus.Ok)
                    {
                        throw new InvalidOperationException(
                            $"[MPUD] create_holistic_tracker failed ({createStatus}): {MpudHolisticBridge.GetLastHolisticError()}");
                    }

                    _trackerHandle = trackerHandle;
                }
                finally
                {
                    Marshal.FreeHGlobal(modelPathNative);
                }
            }

            public bool Invoke(in TrackerWorkItem item, out MpudHolisticResult completed, out string error)
            {
                completed = default;
                error = null;

                var pixelCount = checked(item.Width * item.Height);
                if (item.Pixels == null || item.Pixels.Length < pixelCount)
                {
                    error = "[MPUD] holistic submit skipped: invalid input buffer.";
                    return false;
                }

                var submitPixels = item.Pixels;
                GCHandle pinnedHandle = default;
                try
                {
                    pinnedHandle = GCHandle.Alloc(submitPixels, GCHandleType.Pinned);
                    var frame = ImageFrameConverter.CreateFrame(
                        pinnedHandle,
                        item.Width,
                        item.Height,
                        item.SubmitTimestampUs);

                    var submitStatus = MpudHolisticBridge.mpud_submit_holistic_frame(_trackerHandle, ref frame);
                    if (submitStatus != MpudStatus.Ok)
                    {
                        error = $"[MPUD] submit_holistic_frame failed ({submitStatus}): {MpudHolisticBridge.GetLastHolisticError()}";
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

                var pollStatus = MpudHolisticBridge.mpud_try_get_latest_holistic_result(_trackerHandle, out var result);
                if (pollStatus == MpudStatus.Ok)
                {
                    completed = result;
                    return true;
                }

                if (pollStatus != MpudStatus.NoResult)
                {
                    error = $"[MPUD] try_get_latest_holistic_result failed ({pollStatus}): {MpudHolisticBridge.GetLastHolisticError()}";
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

                MpudHolisticBridge.mpud_destroy_holistic_tracker(_trackerHandle);
                _trackerHandle = IntPtr.Zero;
            }

            private static IntPtr MarshalStringToUtf8(string value)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(value);
                var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                Marshal.WriteByte(ptr, bytes.Length, 0);
                return ptr;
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
                throw new ObjectDisposedException(nameof(HolisticTrackingService));
            }
        }
    }
}
