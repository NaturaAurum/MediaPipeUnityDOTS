using MediaPipeUnityDots.Runtime.Ecs;
using Unity.Entities;
using UnityEngine;
using UnityEngine.UIElements;

namespace MediaPipeUnityDots.Sample.HandTracking.Scripts
{
    /// <summary>
    /// UI Toolkit을 통해 깊이 보정 설정을 조절하고 ECS 싱글턴에 반영하는 패널.
    /// 레이아웃은 DepthSettings.uxml/uss, C#은 바인딩과 ECS 푸시만 담당한다.
    /// </summary>
    public sealed class DepthSettingsPanel : MonoBehaviour
    {
        [SerializeField]
        private PanelRenderer _panelRenderer;

        [SerializeField]
        private VisualTreeAsset _settingsUxml;

        private DepthSettings _settings = DepthSettings.Default;

        private World _cachedWorld;
        private Entity _settingsEntity;
        private World _sampleWorld;
        private EntityQuery _sampleQuery;
        private long? _displayedCaptureId;

        private VisualElement _panelElement;
        private Toggle _enabledToggle;
        private Slider _weightSlider;
        private Slider _gainSlider;
        private Slider _maxOffsetSlider;
        private Button _resetButton;
        private Label _statusLabel;

        private void OnEnable()
        {
            if (_panelRenderer == null)
            {
                MpudLog.Error("[MPUD] DepthSettingsPanel: _panelRenderer is not wired.");
                enabled = false;
                return;
            }

            _panelRenderer.RegisterUIReloadCallback(OnUIReload);
            PushSettingsToEcs();
        }

        private void OnDisable()
        {
            if (_panelRenderer != null)
            {
                _panelRenderer.UnregisterUIReloadCallback(OnUIReload);
            }

            UnbindEvents();
        }

        private void OnUIReload(PanelRenderer renderer, VisualElement root, int version)
        {
            BindToRoot(root);
        }

        public void BindToRoot(VisualElement root)
        {
            UnbindEvents();

            if (root == null)
            {
                return;
            }

            root.pickingMode = PickingMode.Ignore;

            _panelElement = root.Q<VisualElement>("depth-settings-panel");
            if (_panelElement == null && _settingsUxml != null)
            {
                _settingsUxml.CloneTree(root);
                _panelElement = root.Q<VisualElement>("depth-settings-panel");
            }

            if (_panelElement == null)
            {
                return;
            }

            _enabledToggle = _panelElement.Q<Toggle>("depth-enabled-toggle");
            _weightSlider = _panelElement.Q<Slider>("depth-weight-slider");
            _gainSlider = _panelElement.Q<Slider>("depth-gain-slider");
            _maxOffsetSlider = _panelElement.Q<Slider>("depth-max-offset-slider");
            _resetButton = _panelElement.Q<Button>("depth-reset-defaults-button");
            _statusLabel = _panelElement.Q<Label>("depth-status-label");

            SyncUiFromSettings();

            if (_enabledToggle != null)
            {
                _enabledToggle.RegisterValueChangedCallback(OnEnabledToggleChanged);
            }

            if (_weightSlider != null)
            {
                _weightSlider.RegisterValueChangedCallback(OnWeightChanged);
            }

            if (_gainSlider != null)
            {
                _gainSlider.RegisterValueChangedCallback(OnGainChanged);
            }

            if (_maxOffsetSlider != null)
            {
                _maxOffsetSlider.RegisterValueChangedCallback(OnMaxOffsetChanged);
            }

            if (_resetButton != null)
            {
                _resetButton.clicked += OnResetClicked;
            }
        }

        public void UnbindEvents()
        {
            if (_enabledToggle != null)
            {
                _enabledToggle.UnregisterValueChangedCallback(OnEnabledToggleChanged);
                _enabledToggle = null;
            }

            if (_weightSlider != null)
            {
                _weightSlider.UnregisterValueChangedCallback(OnWeightChanged);
                _weightSlider = null;
            }

            if (_gainSlider != null)
            {
                _gainSlider.UnregisterValueChangedCallback(OnGainChanged);
                _gainSlider = null;
            }

            if (_maxOffsetSlider != null)
            {
                _maxOffsetSlider.UnregisterValueChangedCallback(OnMaxOffsetChanged);
                _maxOffsetSlider = null;
            }

            if (_resetButton != null)
            {
                _resetButton.clicked -= OnResetClicked;
                _resetButton = null;
            }

            _statusLabel = null;
            _displayedCaptureId = null;
            ReleaseSampleQuery();

            if (_panelElement != null)
            {
                _panelElement.RemoveFromHierarchy();
                _panelElement = null;
            }
        }

        private void OnEnabledToggleChanged(ChangeEvent<bool> evt)
        {
            _settings.Enabled = evt.newValue ? 1 : 0;
            PushSettingsToEcs();
        }

        private void OnWeightChanged(ChangeEvent<float> evt)
        {
            if (!float.IsFinite(evt.newValue))
            {
                return;
            }

            _settings.Weight = Mathf.Clamp01(evt.newValue);
            PushSettingsToEcs();
        }

        private void OnGainChanged(ChangeEvent<float> evt)
        {
            if (!float.IsFinite(evt.newValue))
            {
                return;
            }

            _settings.DepthGain = Mathf.Max(0f, evt.newValue);
            PushSettingsToEcs();
        }

        private void OnMaxOffsetChanged(ChangeEvent<float> evt)
        {
            if (!float.IsFinite(evt.newValue))
            {
                return;
            }

            _settings.MaxOffset = Mathf.Max(0f, evt.newValue);
            PushSettingsToEcs();
        }

        private void OnResetClicked()
        {
            _settings = DepthSettings.Default;
            SyncUiFromSettings();
            PushSettingsToEcs();
        }

        private void SyncUiFromSettings()
        {
            _enabledToggle?.SetValueWithoutNotify(_settings.Enabled != 0);
            _weightSlider?.SetValueWithoutNotify(_settings.Weight);
            _gainSlider?.SetValueWithoutNotify(_settings.DepthGain);
            _maxOffsetSlider?.SetValueWithoutNotify(_settings.MaxOffset);
            RefreshStatusLabel();
        }

        private float _statusRefreshTimer;

        // 상태 패널 선례를 따라 주기적으로 라벨만 갱신한다. 샘플 도착·만료를 뒤늦게 반영하기 위함이다.
        private void LateUpdate()
        {
            if (_statusLabel == null)
            {
                return;
            }

            _statusRefreshTimer += Time.unscaledDeltaTime;
            if (_statusRefreshTimer < 0.5f)
            {
                return;
            }

            _statusRefreshTimer = 0f;
            RefreshStatusLabel();
        }

        private void RefreshStatusLabel()
        {
            if (_statusLabel == null)
            {
                return;
            }

            var valid = false;
            long captureId = 0;
            var found = _settings.Enabled != 0 && TryGetSampleSnapshot(out valid, out captureId);
            long? displayedId = found && valid && captureId != 0 ? captureId : null;
            if (displayedId.HasValue && _displayedCaptureId == displayedId)
            {
                return;
            }

            _displayedCaptureId = displayedId;
            var text = StatusText(_settings.Enabled, found, valid, captureId);
            if (_statusLabel.text != text)
            {
                _statusLabel.text = text;
            }
        }

        public static string StatusText(int enabled, bool found, bool valid, long captureId)
        {
            if (enabled == 0)
            {
                return "상태: 비활성";
            }

            if (!found || captureId == 0)
            {
                return "상태: 대기 중";
            }

            return valid ? $"상태: 유효 capture #{captureId}" : "상태: 대상 없음";
        }

        private void PushSettingsToEcs()
        {
            RefreshStatusLabel();
            if (TryGetSettingsEntity(out var entityManager, out var entity))
            {
                entityManager.SetComponentData(entity, _settings);
            }
        }

        private bool TryGetSampleSnapshot(out bool valid, out long captureId)
        {
            valid = false;
            captureId = 0;

            var world = World.DefaultGameObjectInjectionWorld;
            if (_sampleWorld != world)
            {
                ReleaseSampleQuery();
            }

            if (world is not { IsCreated: true })
            {
                return false;
            }

            if (_sampleWorld == null)
            {
                _sampleQuery = world.EntityManager.CreateEntityQuery(typeof(DepthSampleStatus));
                _sampleWorld = world;
            }

            if (_sampleQuery.CalculateEntityCount() != 1)
            {
                return false;
            }

            var status = world.EntityManager.GetComponentData<DepthSampleStatus>(_sampleQuery.GetSingletonEntity());
            valid = status.IsValid;
            captureId = status.CaptureId;
            return true;
        }

        private void ReleaseSampleQuery()
        {
            if (_sampleWorld is { IsCreated: true })
            {
                _sampleQuery.Dispose();
            }

            _sampleWorld = null;
            _sampleQuery = default;
        }

        private bool TryGetSettingsEntity(out EntityManager entityManager, out Entity entity)
        {
            entityManager = default;
            entity = Entity.Null;

            var world = World.DefaultGameObjectInjectionWorld;
            if (world is not { IsCreated: true })
            {
                return false;
            }

            if (_cachedWorld != world || _settingsEntity == Entity.Null
                || !world.EntityManager.Exists(_settingsEntity))
            {
                _cachedWorld = world;
                _settingsEntity = Entity.Null;
                var query = world.EntityManager.CreateEntityQuery(typeof(DepthSettings));
                try
                {
                    if (query.CalculateEntityCount() == 1)
                    {
                        _settingsEntity = query.GetSingletonEntity();
                    }
                }
                finally
                {
                    query.Dispose();
                }

                if (_settingsEntity == Entity.Null)
                {
                    _settingsEntity = world.EntityManager.CreateEntity(typeof(DepthSettings));
                    world.EntityManager.SetComponentData(_settingsEntity, _settings);
                }
            }

            entityManager = world.EntityManager;
            entity = _settingsEntity;
            return true;
        }
    }
}
