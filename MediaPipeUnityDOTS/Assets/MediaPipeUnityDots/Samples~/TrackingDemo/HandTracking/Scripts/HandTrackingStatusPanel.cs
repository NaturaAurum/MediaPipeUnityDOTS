using MediaPipeUnityDots.Runtime.Tracking;
using UnityEngine;
using UnityEngine.UIElements;

namespace MediaPipeUnityDots.Sample.HandTracking.Scripts
{
    /// <summary>
    /// tracker 상태/프레임/타임스탬프/handedness/confidence를 보여주는 UI Toolkit 패널.
    /// 레이아웃은 StatusPanel.uxml/uss, C#은 바인딩만 담당한다.
    /// adapter DTO만 읽고 EntityManager에 직접 접근하지 않는다.
    /// adapter/provider/panelRenderer는 씬에서 직렬화 참조로 배선한다.
    /// </summary>
    public sealed class HandTrackingStatusPanel : MonoBehaviour
    {
        [SerializeField]
        private HandTrackingAdapter _adapter;
        [SerializeField]
        private HandFrameProvider _provider;
        [SerializeField]
        private PanelRenderer _panelRenderer;

        private readonly HandTrackingDto _dto = new HandTrackingDto();
        private readonly (int Side, float Score)[] _hands = new (int, float)[HandTrackingDto.MaxHands];
        private readonly string[] _parts = new string[HandTrackingDto.MaxHands];
        private int _handCount;
        private long? _frame;
        private long? _timestamp;
        private int? _points;

        private Label _stateLabel;
        private Label _frameLabel;
        private Label _timestampLabel;
        private Label _handednessLabel;
        private Label _confidenceLabel;
        private Button _resetButton;

        private void OnEnable()
        {
            if (_adapter == null || _provider == null || _panelRenderer == null)
            {
                MpudLog.Error("[MPUD] HandTrackingStatusPanel references are not wired in the scene.");
                enabled = false;
                return;
            }

            _panelRenderer.RegisterUIReloadCallback(OnUIReload);
        }

        private void OnDisable()
        {
            UnbindResetButton();
            if (_panelRenderer != null)
            {
                _panelRenderer.UnregisterUIReloadCallback(OnUIReload);
            }

            _stateLabel = null;
            _frameLabel = null;
            _timestampLabel = null;
            _handednessLabel = null;
            _confidenceLabel = null;
        }

        // version은 무시하고 매번 리바인딩한다. OnDisable에서 참조를 비우므로 가드 시 stale 위험이 있다.
        private void OnUIReload(PanelRenderer renderer, VisualElement root, int version)
        {
            _frame = null;
            _timestamp = null;
            _points = null;
            _handCount = -1;
            _stateLabel = root.Q<Label>("state-label");
            _frameLabel = root.Q<Label>("frame-label");
            _timestampLabel = root.Q<Label>("timestamp-label");
            _handednessLabel = root.Q<Label>("hand-label");
            _confidenceLabel = root.Q<Label>("confidence-label");

            UnbindResetButton();
            _resetButton = root.Q<Button>("reset-button");
            if (_resetButton != null)
            {
                _resetButton.clicked += OnResetClicked;
            }

            if (_stateLabel == null || _frameLabel == null || _timestampLabel == null
                || _handednessLabel == null || _confidenceLabel == null || _resetButton == null)
            {
                MpudLog.Error("[MPUD] StatusPanel.uxml is missing expected elements.");
            }
        }

        private void LateUpdate()
        {
            if (_stateLabel == null || _adapter == null || !_adapter.TryRead(_dto))
            {
                return;
            }

            var state = _dto.IsValid ? "state: tracking" : "state: idle";
            if (_stateLabel.text != state)
            {
                _stateLabel.text = state;
            }

            if (_frame != _dto.FrameCount)
            {
                _frame = _dto.FrameCount;
                _frameLabel.text = $"frame: {_dto.FrameCount}";
            }

            if (_timestamp != _dto.TimestampUs)
            {
                _timestamp = _dto.TimestampUs;
                _timestampLabel.text = $"timestamp: {_dto.TimestampUs} us";
            }

            if (_points != _dto.PointCount)
            {
                _points = _dto.PointCount;
                _confidenceLabel.text = $"points: {_dto.PointCount}";
            }

            RefreshHands();
        }

        private void OnResetClicked()
        {
            if (_provider != null)
            {
                _provider.ResetTracker();
            }
        }

        private void UnbindResetButton()
        {
            if (_resetButton != null)
            {
                _resetButton.clicked -= OnResetClicked;
                _resetButton = null;
            }
        }

        private static string HandednessText(int handedness) => handedness switch
        {
            0 => "Left",
            1 => "Right",
            _ => "-",
        };

        private void RefreshHands()
        {
            var changed = _handCount != _dto.HandCount;
            for (var h = 0; h < _dto.HandCount; h++)
            {
                var side = _dto.Handedness[h];
                var score = _dto.Scores[h];
                if (h < _handCount && _hands[h] == (side, score))
                {
                    continue;
                }

                _hands[h] = (side, score);
                var part = $"{HandednessText(side)} {score:F2}";
                changed |= _parts[h] != part;
                _parts[h] = part;
            }

            if (changed)
            {
                _handCount = _dto.HandCount;
                _handednessLabel.text = _handCount == 0
                    ? "hands: -"
                    : "hands: " + string.Join(" | ", _parts, 0, _handCount);
            }
        }
    }
}
