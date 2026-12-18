using System;
using System.Diagnostics;
using Unity.Collections;
using Unity.InferenceEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 깊이 모델의 유일한 핸들 소유자. 진행 중 작업 1건 + 비동기 리드백 완료 폴링.
    /// GPU 실패 시 CPU로 자동 전환하지 않고 비활성 상태를 유지한다.
    /// </summary>
    public sealed class DepthInferenceService : IDisposable
    {
        public struct CompletedMap
        {
            public long CaptureId;
            public long CaptureTimestampUs;
            public long CaptureEpoch;
            public int Width;
            public int Height;
            public float[] Values;
            public float LatencyMs;
        }

        private readonly Worker _worker;
        private readonly Stopwatch _stopwatch = new();

        private Tensor<float> _inputTensor;
        private float[] _values;
        private bool _busy;
        private bool _stale;
        private bool _disposed;

        private long _pendingCaptureId;
        private long _pendingCaptureTimestampUs;
        private long _pendingCaptureEpoch;
        private long _completedCount;
        private long _readbackFailures;
        private const long ReadbackRetryTimeoutMs = 500;

        public DepthInferenceService(ModelAsset modelAsset, BackendType backendType)
        {
            if (modelAsset == null)
            {
                throw new ArgumentNullException(nameof(modelAsset));
            }


            try
            {
                var model = ModelLoader.Load(modelAsset);
                try
                {
                    _worker = new Worker(model, backendType);
                }
                finally
                {
                    (model as IDisposable)?.Dispose();
                }
            }
            catch (Exception exception)
            {
                LastError = exception.Message;
                MpudLog.Error($"[MPUD] Depth worker failed ({backendType}): {exception.Message}");
            }
        }
        public bool IsReady => _worker != null;

        public bool IsBusy => _busy;

        internal bool IsDiscardPending => _busy && _stale;

        public string LastError { get; private set; }

        public float LastLatencyMs { get; private set; }

        public long CompletedCount => _completedCount;

        public long ReadbackFailures => _readbackFailures;

        /// <summary>
        /// Idle일 때만 새 캡처를 제출한다. 호출자 배열은 복사되므로 재사용해도 된다.
        /// </summary>
        public bool TrySubmit(float[] nchw, int width, int height, long captureId, long captureTimestampUs, long captureEpoch)
        {
            ThrowIfDisposed();
            if (!IsReady || _busy || nchw == null || width <= 0 || height <= 0
                || nchw.Length != 3 * width * height)
            {
                return false;
            }

            var shape = new TensorShape(1, 3, height, width);
            if (_inputTensor == null || _inputTensor.shape != shape)
            {
                ReleaseInput();
                _inputTensor = new Tensor<float>(shape, nchw);
            }
            else if (_inputTensor.dataOnBackend is CPUTensorData cpu)
            {
                // CPU Upload는 복사 Job을 예약하므로 호출자 배열을 반환 전에 직접 복사한다.
                NativeTensorArray.Copy(nchw, 0, cpu.array, 0, nchw.Length);
            }
            else if (_inputTensor.dataOnBackend is ComputeTensorData gpu)
            {
                gpu.buffer.SetData(nchw);
            }
            else
            {
                _inputTensor.Upload(nchw);
            }

            _worker.Schedule(_inputTensor);
            (_worker.PeekOutput() as Tensor<float>)?.ReadbackRequest();
            _pendingCaptureId = captureId;
            _pendingCaptureTimestampUs = captureTimestampUs;
            _pendingCaptureEpoch = captureEpoch;
            _busy = true;
            _stale = false;
            _stopwatch.Restart();
            return true;
        }

        /// <summary>
        /// 완료된 결과 1건을 가져온다. 미완료·무효화분은 false. Values는 다음 결과까지 유효하다.
        /// </summary>
        public bool TryTakeCompleted(out CompletedMap completed)
        {
            completed = default;
            ThrowIfDisposed();
            if (!IsReady || !_busy)
            {
                return false;
            }

            // 첫 출력과 입력을 읽는 마지막 Job의 완료 시점은 다를 수 있다.
            if (_inputTensor.dataOnBackend is CPUTensorData cpu && !cpu.reuse.IsCompleted)
            {
                return false;
            }

            var output = _worker.PeekOutput() as Tensor<float>;
            if (output == null || !output.IsReadbackRequestDone())
            {
                return false;
            }

            if (_stale)
            {
                _busy = false;
                LastLatencyMs = (float)_stopwatch.Elapsed.TotalMilliseconds;
                return false;
            }

            var shape = output.shape;
            if (_values == null || _values.Length != shape.length)
            {
                _values = new float[shape.length];
            }

            try
            {
                if (output.dataOnBackend is CPUTensorData)
                {
                    output.AsReadOnlySpan().CopyTo(_values);
                }
                else
                {
                    // 2.6.1의 완료된 GPU 요청은 요청 소유 뷰를 반환한다. 풀 용량 대신 실제 원소만 복사한다.
                    NativeArray<float>.Copy(output.DownloadToNativeArray(), _values, shape.length);
                }
            }
            catch (Exception exception)
            {
                // 마감 초과면 새 요청 없이 폐기한다. 새 요청을 남기고 busy를 풀지 않는다.
                if (_stopwatch.Elapsed.TotalMilliseconds > ReadbackRetryTimeoutMs)
                {
                    return FailReadback(exception.Message);
                }

                output.ReadbackRequest();
                return false;
            }

            var (mapWidth, mapHeight) = shape.rank == 4
                ? (shape[3], shape[2])
                : (shape[shape.rank - 1], shape[shape.rank - 2]);
            _busy = false;
            LastLatencyMs = (float)_stopwatch.Elapsed.TotalMilliseconds;

            _completedCount++;
            _readbackFailures = 0;
            completed = new CompletedMap
            {
                CaptureId = _pendingCaptureId,
                CaptureTimestampUs = _pendingCaptureTimestampUs,
                CaptureEpoch = _pendingCaptureEpoch,
                Width = mapWidth,
                Height = mapHeight,
                Values = _values,
                LatencyMs = LastLatencyMs,
            };
            return true;
        }

        // 게시 대기 중인 출력은 다음 회수에서 덮지 않고 빈 슬롯의 배열을 재사용한다.
        internal void ReuseOutput(float[] buffer) => _values = buffer;

        // 완료 표시 후 데이터 접근 실패(GPU 리드백 레이스) 시 해당 결과만 폐기한다.
        private bool FailReadback(string reason)
        {
            ReleaseInput();
            _busy = false;
            _readbackFailures++;
            if (_readbackFailures == 1 || _readbackFailures % 60 == 0)
            {
                MpudLog.Warning($"[MPUD] Depth readback dropped ({_readbackFailures}): {reason}");
            }

            return false;
        }

        /// <summary>
        /// 실행 세대를 폐기한다. 진행 중 결과는 게시하지 않고 공개 샘플은 호출자가 무효화한다.
        /// </summary>
        public void Invalidate()
        {
            _stale = true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _busy = false;
            _stale = true;
            try
            {
                _worker?.Dispose();
            }
            finally
            {
                _values = null;
                ReleaseInput();
            }
        }

        private void ReleaseInput()
        {
            _inputTensor?.Dispose();
            _inputTensor = null;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(DepthInferenceService));
            }
        }
    }
}
