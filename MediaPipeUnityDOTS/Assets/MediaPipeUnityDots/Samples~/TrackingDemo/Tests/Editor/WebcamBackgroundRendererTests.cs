using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Tracking;
using MediaPipeUnityDots.Sample.HandTracking.Scripts;
using NUnit.Framework;
using Unity.Entities;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace MediaPipeUnityDots.Tests.EditMode
{
    public sealed class WebcamBackgroundRendererTests
    {
        private const string SceneGuid = "99c9720ab356a0642a771bea13969a05";
        private static readonly FieldInfo VideoField = typeof(WebcamFrameProvider).GetField(
            "_webCamTexture", BindingFlags.Instance | BindingFlags.NonPublic);

        private Scene _scene;
        private World _previousWorld;
        private World _world;
        private EntityQuery _query;
        private WebcamBackgroundRenderer _background;
        private WebcamFrameProvider _provider;
        private MeshRenderer _quad;
        private Camera _camera;
        private WebCamTexture _video;

        private LandmarkOverlayMapping Mapping => _query.GetSingleton<LandmarkOverlayMapping>();

        [SetUp]
        public void SetUp()
        {
            _previousWorld = World.DefaultGameObjectInjectionWorld;
            _world = new World(nameof(WebcamBackgroundRendererTests));
            World.DefaultGameObjectInjectionWorld = _world;
            _query = _world.EntityManager.CreateEntityQuery(typeof(LandmarkOverlayMapping));
            _scene = EditorSceneManager.OpenPreviewScene(AssetDatabase.GUIDToAssetPath(SceneGuid));
            var root = _scene.GetRootGameObjects().Single(go => go.name == "WebcamBackground");
            Assert.That(root.TryGetComponent(out _background), Is.True);
            using var bindings = new SerializedObject(_background);
            _camera = (Camera)bindings.FindProperty("_camera").objectReferenceValue;
            _quad = (MeshRenderer)bindings.FindProperty("_quadRenderer").objectReferenceValue;
            _provider = (WebcamFrameProvider)bindings.FindProperty("_provider").objectReferenceValue;
            _camera.orthographic = false;
            _camera.aspect = 2f;
            // 재생하지 않은 정사각형 텍스처로 실제 카메라 장치 없이 렌더러를 구동한다.
            _video = new WebCamTexture();
            VideoField.SetValue(_provider, _video);
            InvokeRenderer("OnEnable");
            Tick();
            Assert.That(Mapping.IsValid, Is.EqualTo(1));
        }

        [TearDown]
        public void TearDown()
        {
            World.DefaultGameObjectInjectionWorld = _previousWorld;
            _query.Dispose();
            _world.Dispose();
            Object.DestroyImmediate(_video);
            if (_quad != null && !EditorUtility.IsPersistent(_quad.sharedMaterial))
            {
                Object.DestroyImmediate(_quad.sharedMaterial);
            }
            EditorSceneManager.ClosePreviewScene(_scene);
        }

        [Test]
        public void SampleSceneCreatesUrpMaterialsForBackgroundAndAllTrackers()
        {
            Assert.That(_quad.sharedMaterial.shader.name, Is.EqualTo("Universal Render Pipeline/Unlit"));
            var root = _scene.GetRootGameObjects().Single(go => go.name == "LandmarkPointSpawner");
            Assert.That(root.TryGetComponent<LandmarkPointSpawner>(out var spawner), Is.True);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(LandmarkPointSpawner).GetMethod("OnEnable", flags).Invoke(spawner, null);
            var materials = (Material[])typeof(LandmarkPointSpawner).GetField("_materials", flags).GetValue(spawner);
            Assert.That(materials, Is.Not.Null);
            try
            {
                Assert.That(materials.Select(m => m.shader.name), Is.All.EqualTo("Universal Render Pipeline/Lit"));
                Assert.That(materials.Select(m => m.color), Is.EqualTo(new[] { Color.green, Color.cyan, new Color(1f, 1f, 0f) }));
            }
            finally
            {
                foreach (var material in materials)
                {
                    Object.DestroyImmediate(material);
                }
            }
        }

        [Test]
        public void MissingBackgroundShaderDisablesRendererEvenAfterShow()
        {
            Object.DestroyImmediate(_quad.sharedMaterial);
            using var bindings = new SerializedObject(_background);
            bindings.FindProperty("_backgroundShader").objectReferenceValue = null;
            bindings.ApplyModifiedPropertiesWithoutUndo();

            LogAssert.Expect(LogType.Error, new Regex("WebcamBackgroundRenderer.*URP Unlit"));
            InvokeRenderer("OnEnable");
            Assert.That(_background.enabled, Is.False);
            Assert.That(_quad.enabled, Is.False);
            _background.SetVisible(true);
            Assert.That(_quad.enabled, Is.False);
        }

        [Test]
        public void MissingLitShaderDisablesSpawnerBeforeCreatingPointsOrMaterials()
        {
            var root = _scene.GetRootGameObjects().Single(go => go.name == "LandmarkPointSpawner");
            Assert.That(root.TryGetComponent<LandmarkPointSpawner>(out var spawner), Is.True);
            using var points = _world.EntityManager.CreateEntityQuery(typeof(LandmarkPoint));
            var template = Resources.Load<Material>("MpudLandmarkPoint");
            var original = EditorJsonUtility.ToJson(template);
            var wasDirty = EditorUtility.IsDirty(template);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                // 실제 에셋을 이동하지 않고 필수 Lit 참조가 없는 상태를 만든다.
                template.shader = _quad.sharedMaterial.shader;
                LogAssert.Expect(LogType.Error, new Regex("LandmarkPointSpawner.*URP Lit"));
                typeof(LandmarkPointSpawner).GetMethod("OnEnable", flags).Invoke(spawner, null);
                Assert.That(spawner.enabled, Is.False);
                Assert.That(points.CalculateEntityCount(), Is.Zero);
                Assert.That(typeof(LandmarkPointSpawner).GetField("_materials", flags).GetValue(spawner), Is.Null);
            }
            finally
            {
                EditorJsonUtility.FromJsonOverwrite(original, template);
                if (!wasDirty)
                {
                    EditorUtility.ClearDirty(template);
                }
            }
        }

        private void InvokeRenderer(string method)
        {
            typeof(WebcamBackgroundRenderer).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(_background, null);
        }

        private void Tick() => InvokeRenderer("LateUpdate");

        private uint MappingVersion()
        {
            var manager = _world.EntityManager;
            var handle = manager.GetComponentTypeHandle<LandmarkOverlayMapping>(true);
            return manager.GetChunk(_query.GetSingletonEntity()).GetChangeVersion(ref handle);
        }

        private void AssertNoWrite()
        {
            var version = MappingVersion();
            // 같은 시스템 버전 안에서 다시 쓰면 변경 버전만으로 구분할 수 없다.
            _world.GetOrCreateSystemManaged<SimulationSystemGroup>().Update();
            Assert.That(_world.EntityManager.GlobalSystemVersion, Is.Not.EqualTo(version));
            Tick();
            Assert.That(MappingVersion(), Is.EqualTo(version));
        }

        [Test]
        public void StableFrames_SkipWritesUntilVideoReturns()
        {
            AssertNoWrite();
            VideoField.SetValue(_provider, null);
            Tick();
            Assert.That(Mapping.IsValid, Is.Zero);
            Assert.That(_quad.enabled, Is.False);
            AssertNoWrite();
            VideoField.SetValue(_provider, _video);
            Tick();
            Assert.That(Mapping.IsValid, Is.EqualTo(1));
            Assert.That(_quad.enabled, Is.True);
            Assert.That(_quad.sharedMaterial.mainTexture, Is.EqualTo(_video));
            AssertNoWrite();
        }

        [TestCase(false, 0.625f)]
        [TestCase(true, 0.375f)]
        public void UpperPixel_LandmarkProjectsOntoBackground(bool mirrored, float textureV)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            System.Func<(bool, int, int, bool)> metadata = () => (true, 4, 4, mirrored);
            typeof(WebcamFrameProvider).GetField("ReadMetadata", flags).SetValue(_provider, metadata);
            typeof(WebcamBackgroundRenderer).GetMethod("UpdateMapping", flags)
                .Invoke(_background, new object[] { 1f, mirrored });
            InvokeRenderer("PublishOverlayMapping");

            // 4×4의 왼쪽 위부터 두 번째 열·두 번째 행. 2:1 화면에서는 위아래 한 행씩 잘린다.
            var world = LandmarkOverlayMapping.Map(0.375f, 0.375f, Mapping);
            var point = _camera.WorldToViewportPoint(world);
            Assert.That(point.x, Is.EqualTo(0.375f).Within(1e-5f));
            Assert.That(point.y, Is.EqualTo(0.75f).Within(1e-5f));
            var material = _quad.sharedMaterial;
            var uv = Vector2.Scale(point, material.mainTextureScale) + material.mainTextureOffset;
            Assert.That(uv.x, Is.EqualTo(0.375f).Within(1e-5f));
            Assert.That(uv.y, Is.EqualTo(textureV).Within(1e-5f));
        }

        [Test]
        public void CameraChanges_UpdateQuadAndCrop()
        {
            Assert.That(Mapping.UvScaleY, Is.EqualTo(0.5f));
            _camera.transform.SetPositionAndRotation(new Vector3(1f, 2f, 3f), Quaternion.Euler(20f, 50f, 10f));
            Tick();
            var expected = _camera.transform.position + _camera.transform.forward * 15f;
            Assert.That(Vector3.Distance(_quad.transform.position, expected), Is.LessThan(1e-5f));
            Assert.That((Vector3)Mapping.Origin, Is.EqualTo(_quad.transform.position));
            Assert.That((Vector3)Mapping.CameraPosition, Is.EqualTo(_camera.transform.position));
            _camera.orthographic = true;
            _camera.orthographicSize = 4f;
            Tick();
            Assert.That(Mapping.IsPerspective, Is.Zero);
            Assert.That(_quad.transform.localScale.y, Is.EqualTo(8f));
            _camera.aspect = 0.5f;
            Tick();
            Assert.That(_quad.transform.localScale.x, Is.EqualTo(4f));
            Assert.That(((Vector3)Mapping.AxisX).magnitude, Is.EqualTo(4f).Within(1e-5f));
            Assert.That(Mapping.UvScaleX, Is.EqualTo(0.5f));
            Assert.That(Mapping.UvOffsetX, Is.EqualTo(0.25f));
            Assert.That(_quad.sharedMaterial.mainTextureScale.x, Is.EqualTo(Mapping.UvScaleX));
            AssertNoWrite();
        }

        [Test]
        public void ExternalQuadChanges_RestoreEachTransformWithoutCameraChanges()
        {
            var quad = _quad.transform;
            var scale = quad.localScale;
            quad.position += Vector3.right;
            AssertRestored(scale);
            quad.rotation *= Quaternion.Euler(0f, 0f, 30f);
            AssertRestored(scale);
            quad.localScale *= 2f;
            AssertRestored(scale);
        }

        [Test]
        public void ParentMotion_RestoresWorldAlignmentWithoutRepeatedWrites()
        {
            var parent = _scene.GetRootGameObjects().Single(go => go.name == "WebcamBackgroundToggle").transform;
            var scale = _quad.transform.localScale;
            _quad.transform.SetParent(parent, true);
            parent.position = new Vector3(2f, -3f, 7f);
            AssertRestored(scale);
            parent.rotation = Quaternion.Euler(23f, 41f, -17f);
            AssertRestored(scale);
        }

        private void AssertRestored(Vector3 scale)
        {
            Tick();
            var quad = _quad.transform;
            var camera = _camera.transform;
            var expected = camera.position + camera.forward * 15f;
            Assert.That(Vector3.Distance(quad.position, expected), Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(quad.forward, camera.forward), Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(quad.right, camera.right), Is.LessThan(1e-5f));
            Assert.That(quad.localScale, Is.EqualTo(scale));
            var mapping = Mapping;
            Assert.That(mapping.IsValid, Is.EqualTo(1));
            Assert.That((Vector3)mapping.Origin, Is.EqualTo(quad.position));
            Assert.That((Vector3)mapping.Forward, Is.EqualTo(quad.forward));
            Assert.That((Vector3)mapping.AxisX, Is.EqualTo(quad.right * scale.x));
            Assert.That((Vector3)mapping.AxisY, Is.EqualTo(quad.up * scale.y));

            // 테스트가 소유한 미리보기 씬에서만 플래그를 초기화해 다음 프레임의 쓰기를 감지한다.
            Assert.That(quad.hasChanged, Is.True);
            quad.hasChanged = false;
            var material = _quad.sharedMaterial;
            var uvScale = material.mainTextureScale;
            var uvOffset = material.mainTextureOffset;
            material.mainTextureScale = Vector2.zero;
            material.mainTextureOffset = Vector2.one;
            AssertNoWrite();
            Assert.That(quad.hasChanged, Is.False);
            Assert.That(material.mainTextureScale, Is.EqualTo(Vector2.zero));
            Assert.That(material.mainTextureOffset, Is.EqualTo(Vector2.one));
            material.mainTextureScale = uvScale;
            material.mainTextureOffset = uvOffset;
        }

        [Test]
        public void RecreatedEntity_ReceivesCurrentMappingImmediately()
        {
            var expected = Mapping;
            _world.EntityManager.DestroyEntity(_query.GetSingletonEntity());
            Tick();
            Assert.That(Mapping, Is.EqualTo(expected));
            AssertNoWrite();
        }

        [Test]
        public void ReplacementWorld_ReceivesCurrentMappingImmediately()
        {
            var expected = Mapping;
            using var replacement = new World("Replacement");
            using var query = replacement.EntityManager.CreateEntityQuery(typeof(LandmarkOverlayMapping));
            World.DefaultGameObjectInjectionWorld = replacement;
            Tick();
            Assert.That(query.GetSingleton<LandmarkOverlayMapping>(), Is.EqualTo(expected));
        }
    }
}
