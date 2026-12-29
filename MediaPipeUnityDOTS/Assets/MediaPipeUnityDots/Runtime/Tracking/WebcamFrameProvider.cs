using System;
using MediaPipeUnityDots.Runtime.Input;
using UnityEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// WebCamTexture로부터 프레임을 캡처하고 최신 픽셀·CaptureStamp를 제공한다. 추론은 하지 않는다.
    /// </summary>
    public class WebcamFrameProvider : MonoBehaviour
    {
        [SerializeField]
        private int _requestedWidth = 640;
        [SerializeField]
        private int _requestedHeight = 480;
        [SerializeField]
        private int _requestedFps = 30;

        /// <summary>
        /// 메인 스레드에서 처음 요청할 때만 읽는다. 다음 캡처에서 버퍼를 재사용한다.
        /// </summary>
        public Color32[] LatestPixels
        {
            get
            {
                RefreshCapture();
                if (_pixelsPending)
                {
                    var count = checked(_width * _height);
                    if (_pixelBuffer == null || _pixelBuffer.Length != count)
                    {
                        _pixelBuffer = new Color32[count];
                    }

                    _pixelBuffer = ReadPixels(_pixelBuffer);
                    _pixelsPending = false;
                }

                return _pixelBuffer;
            }
        }

        internal Func<Color32[], Color32[]> ReadPixels;
        internal Func<int> FrameIndex = () => Time.frameCount;
        internal Func<(bool Updated, int Width, int Height, bool Mirrored)> ReadMetadata;
        private int? _recordedFrame;
        private bool _pixelsPending;
        private int _width;
        private int _height;
        private bool _flipVertically;

        internal CaptureStamp LatestStamp
        {
            get
            {
                RefreshCapture();
                return new CaptureStamp(_latestCaptureId, _latestCaptureTimestampUs, _captureEpoch);
            }
        }

        internal float PixelHeightOverWidth => _width > 0 ? (float)_height / _width : 0f;

        public int LatestPixelWidth
        {
            get { RefreshCapture(); return _width; }
        }

        public int LatestPixelHeight
        {
            get { RefreshCapture(); return _height; }
        }

        public bool LatestFlipVertically
        {
            get { RefreshCapture(); return _flipVertically; }
        }

        public long LatestCaptureId => LatestStamp.CaptureId;

        public long LatestCaptureTimestampUs => LatestStamp.CaptureTimestampUs;

        public long CaptureEpoch => _captureEpoch;

        public long CaptureClockUs => _captureClock.PeekTimestampUs();

        private WebCamTexture _webCamTexture;
        private Color32[] _pixelBuffer;
        private readonly MonotonicTimestampGenerator _captureClock = new();
        private long _captureEpoch;
        private long _latestCaptureId;
        private long _latestCaptureTimestampUs;
        private bool _hasLoggedRuntimeMetadata;

        private void OnEnable()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            try
            {
                InitializeResources();
            }
            catch (Exception exception)
            {
                MpudLog.Error($"[MPUD] Failed to initialize webcam provider: {exception}");
                DisposeResources();
                enabled = false;
            }
        }

        private void Update() => RefreshCapture();

        // 다른 컴포넌트의 Update가 먼저 실행돼도 같은 Unity 프레임에서는 한 번만 기록한다.
        private void RefreshCapture()
        {
            if (ReadMetadata == null)
            {
                return;
            }

            var frame = FrameIndex();
            if (_recordedFrame == frame)
            {
                return;
            }

            var metadata = ReadMetadata();
            if (!metadata.Updated)
            {
                return;
            }

            if (metadata.Width <= 0 || metadata.Height <= 0)
            {
                _pixelsPending = false;
                _pixelBuffer = null;
                return;
            }

            _recordedFrame = frame;
            // GetPixels32는 텍스처 아래 행부터 읽는다. 상하 반전된 텍스처는 이미 영상의 위 행부터 나온다.
            RecordCapture(metadata.Width, metadata.Height, !metadata.Mirrored);
        }

        private (bool Updated, int Width, int Height, bool Mirrored) ReadWebcamMetadata()
        {
            if (!_webCamTexture.didUpdateThisFrame)
            {
                return default;
            }

            var width = _webCamTexture.width;
            var height = _webCamTexture.height;
            var mirrored = _webCamTexture.videoVerticallyMirrored;
            if (!_hasLoggedRuntimeMetadata && width > 0 && height > 0)
            {
                MpudLog.Log(
                    $"[MPUD] Webcam ready: {width}x{height} | mirrored={mirrored} | rotation={_webCamTexture.videoRotationAngle} | flipVerticalSubmit={!mirrored}");
                _hasLoggedRuntimeMetadata = true;
            }

            return (true, width, height, mirrored);
        }

        internal void RecordCapture(int width, int height, bool flipVertically)
        {
            _width = width;
            _height = height;
            _flipVertically = flipVertically;
            _latestCaptureId++;
            _latestCaptureTimestampUs = _captureClock.NextTimestampUs();
            _pixelsPending = true;
        }

        private void OnDisable()
        {
            DisposeResources();
        }

        private void OnDestroy() => DisposeResources();

        private void InitializeResources()
        {
            if (_webCamTexture != null)
            {
                return;
            }

            var devices = WebCamTexture.devices;
            if (devices == null || devices.Length == 0)
            {
                throw new InvalidOperationException("No webcam devices were found.");
            }

            _webCamTexture = new WebCamTexture(devices[0].name, _requestedWidth, _requestedHeight, _requestedFps);
            _webCamTexture.Play();
            ReadPixels = _webCamTexture.GetPixels32;
            ReadMetadata = ReadWebcamMetadata;

            _pixelBuffer = null;
            _captureEpoch++;
            _latestCaptureId = 0;
            _latestCaptureTimestampUs = 0;
            _hasLoggedRuntimeMetadata = false;

            MpudLog.Log($"[MPUD] Webcam provider started with device '{devices[0].name}'.");
        }

        private void DisposeResources()
        {
            if (_webCamTexture != null)
            {
                if (_webCamTexture.isPlaying)
                {
                    _webCamTexture.Stop();
                }

                Destroy(_webCamTexture);
                _webCamTexture = null;
            }

            ReadPixels = null;
            ReadMetadata = null;
            _recordedFrame = null;
            _pixelsPending = false;
            _pixelBuffer = null;
            _hasLoggedRuntimeMetadata = false;
        }

        /// <summary>
        /// 배경 렌더용 웹캠 텍스처. 초기화 전이거나 실패 시 null이다.
        /// </summary>
        public WebCamTexture VideoTexture => _webCamTexture;

        /// <summary>
        /// tracker Reset 시 Depth 무효화를 위해 캡처 세대를 증가시킨다.
        /// </summary>
        public void BumpCaptureEpoch()
        {
            _captureEpoch++;
        }
    }
}
