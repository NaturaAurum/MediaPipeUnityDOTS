using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Tracking;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace MediaPipeUnityDots.Sample.HandTracking.Scripts
{
    /// <summary>
    /// 웹캠 영상을 랜드마크 뒤쪽 배경으로 그리는 Quad.
    /// 카메라 앞 일정 거리에 프러스텀 크기로 유지하고, 화면비에 맞춰 늘림 없이 덮어쓴다(cover-crop).
    /// Quad/카메라/provider는 씬에서 직렬화 참조로 배선한다.
    /// </summary>
    public sealed class WebcamBackgroundRenderer : MonoBehaviour
    {
        // 랜드마크는 이 Quad 평면(+앞 0.05)에 정합 배치한다. UV 크롭식과 함께 매핑을 발행한다.
        private const float BackgroundDistance = 15f;
        private const string QuadMeshName = "Quad.fbx";

        [SerializeField]
        private WebcamFrameProvider _provider;
        [SerializeField]
        private Camera _camera;
        [SerializeField]
        private MeshFilter _quadFilter;
        [SerializeField]
        private MeshRenderer _quadRenderer;
        [SerializeField]
        private Shader _backgroundShader;

        private World _cachedWorld;
        private Entity _mappingEntity;
        private LandmarkOverlayMapping _mapping;
        private Quaternion _rotation;
        private Quaternion _quadRotation;
        private Vector3 _quadScale;
        private float _screenAspect;
        private float _videoAspect;
        private bool _published;

        private Material _material;
        private bool _visible = true;
        public bool IsVisible => _visible;

        public void SetVisible(bool visible)
        {
            _visible = visible;
            if (_quadRenderer != null)
            {
                _quadRenderer.enabled = visible && _material != null;
            }
        }

        private void OnEnable()
        {
            if (_provider == null || _camera == null || _quadFilter == null || _quadRenderer == null)
            {
                MpudLog.Error("[MPUD] Webcam background references are not wired in the scene.");
                enabled = false;
                return;
            }

            var quadMesh = Resources.GetBuiltinResource<Mesh>(QuadMeshName);
            if (quadMesh == null)
            {
                MpudLog.Error("[MPUD] Built-in Quad mesh was not found.");
                enabled = false;
                return;
            }

            if (_backgroundShader == null || !_backgroundShader.isSupported)
            {
                MpudLog.Error("[MPUD] WebcamBackgroundRenderer requires a supported URP Unlit shader. Check the scene reference, URP installation and active pipeline.");
                _quadRenderer.enabled = false;
                enabled = false;
                return;
            }

            _quadFilter.sharedMesh = quadMesh;
            _material = new Material(_backgroundShader);
            _quadRenderer.material = _material;
            _quadRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _quadRenderer.receiveShadows = false;
            _quadRenderer.enabled = _visible;
            _mapping.IsValid = 0;
            _published = false;
        }

        private void LateUpdate()
        {
            if (_provider == null || _camera == null || _quadRenderer == null || _material == null)
            {
                return;
            }

            var video = _provider.VideoTexture;
            var width = video != null ? video.width : 0;
            var height = video != null ? video.height : 0;
            var valid = width > 0 && height > 0;
            var show = valid && _visible;
            if (_quadRenderer.enabled != show)
            {
                _quadRenderer.enabled = show;
            }

            if (valid)
            {
                if (_material.mainTexture != video)
                {
                    _material.mainTexture = video;
                }

                UpdateMapping((float)width / height, video.videoVerticallyMirrored);
            }
            else if (_mapping.IsValid != 0)
            {
                _mapping.IsValid = 0;
                _published = false;
            }

            PublishOverlayMapping();
        }

        private void OnDisable()
        {
            if (_material != null)
            {
                Destroy(_material);
                _material = null;
            }
        }

        private void UpdateMapping(float videoAspect, bool mirrored)
        {
            _camera.transform.GetPositionAndRotation(out var position, out var rotation);
            var aspect = _camera.aspect;
            var orthographic = _camera.orthographic;
            var height = orthographic
                ? 2f * _camera.orthographicSize
                : 2f * BackgroundDistance * Mathf.Tan(_camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            var near = _camera.nearClipPlane;
            var first = _mapping.IsValid == 0;
            var quad = _quadRenderer.transform;
            quad.GetPositionAndRotation(out var quadPosition, out var quadRotation);
            var poseChanged = first || !position.Equals((Vector3)_mapping.CameraPosition) || !rotation.Equals(_rotation) ||
                              !quadPosition.Equals((Vector3)_mapping.Origin) || !quadRotation.Equals(_quadRotation);
            var scale = new Vector3(height * aspect, height, 1f);
            var resize = !quad.localScale.Equals(scale);
            var sizeChanged = resize || !_quadScale.Equals(scale);
            var flipped = _provider.LatestFlipVertically;
            var uvChanged = first || aspect != _screenAspect || videoAspect != _videoAspect ||
                            mirrored != (_mapping.UvScaleY < 0f) || flipped != (_mapping.Flipped != 0);
            if (!poseChanged && !sizeChanged && !uvChanged && near == _mapping.NearClipPlane &&
                orthographic == (_mapping.IsPerspective == 0))
            {
                return;
            }

            if (poseChanged || sizeChanged)
            {
                if (poseChanged)
                {
                    quad.SetPositionAndRotation(position + rotation * Vector3.forward * BackgroundDistance, rotation);
                    _rotation = rotation;
                    _mapping.CameraPosition = position;
                    // 부모 좌표계 변환의 반올림 오차까지 포함한 실제 적용값을 비교한다.
                    quad.GetPositionAndRotation(out var origin, out _quadRotation);
                    _mapping.Origin = origin;
                    _mapping.Forward = quad.forward;
                }

                if (resize)
                {
                    quad.localScale = scale;
                }

                _quadScale = scale;

                _mapping.AxisX = (float3)quad.right * scale.x;
                _mapping.AxisY = (float3)quad.up * scale.y;
            }

            if (uvChanged)
            {
                UpdateCoverUv(videoAspect, aspect, mirrored);
                _mapping.Flipped = flipped ? 1 : 0;
                _videoAspect = videoAspect;
                _screenAspect = aspect;
            }

            _mapping.IsValid = 1;
            _mapping.NearClipPlane = near;
            _mapping.IsPerspective = orthographic ? 0 : 1;
            _published = false;
        }

        private void UpdateCoverUv(float videoAspect, float screenAspect, bool mirrored)
        {
            var scale = Vector2.one;
            var offset = Vector2.zero;
            if (videoAspect > screenAspect)
            {
                scale.x = screenAspect / videoAspect;
                offset.x = (1f - scale.x) * 0.5f;
            }
            else
            {
                scale.y = videoAspect / screenAspect;
                offset.y = (1f - scale.y) * 0.5f;
            }

            // ponytail: videoRotationAngle 보정 없음, landscape 웹캠 가정. portrait 필요 시 반영.
            if (mirrored)
            {
                offset.y += scale.y;
                scale.y = -scale.y;
            }

            _material.mainTextureScale = scale;
            _material.mainTextureOffset = offset;
            _mapping.UvScaleX = scale.x;
            _mapping.UvOffsetX = offset.x;
            _mapping.UvScaleY = scale.y;
            _mapping.UvOffsetY = offset.y;
        }

        private void PublishOverlayMapping()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world is not { IsCreated: true })
            {
                return;
            }

            var entityManager = world.EntityManager;
            if (_cachedWorld != world || !entityManager.HasComponent<LandmarkOverlayMapping>(_mappingEntity))
            {
                _cachedWorld = world;
                _published = false;
                _mappingEntity = Entity.Null;
                var query = entityManager.CreateEntityQuery(typeof(LandmarkOverlayMapping));
                try
                {
                    if (query.CalculateEntityCount() == 1)
                    {
                        _mappingEntity = query.GetSingletonEntity();
                    }
                }
                finally
                {
                    query.Dispose();
                }

                if (_mappingEntity == Entity.Null)
                {
                    _mappingEntity = entityManager.CreateEntity(typeof(LandmarkOverlayMapping));
                }
            }

            if (_published)
            {
                return;
            }

            var mapping = _mapping;
            if (mapping.IsValid == 0)
            {
                mapping = entityManager.GetComponentData<LandmarkOverlayMapping>(_mappingEntity);
                mapping.IsValid = 0;
            }

            entityManager.SetComponentData(_mappingEntity, mapping);
            _published = true;
        }
    }
}
