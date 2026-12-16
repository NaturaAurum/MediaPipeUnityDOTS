using System.Reflection;
using System.Text.RegularExpressions;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Models;
using MediaPipeUnityDots.Runtime.Tracking;
using NUnit.Framework;
using Unity.Entities;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MediaPipeUnityDots.Tests.EditMode
{
    public sealed class DepthQueryLifetimeTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        [TestCase(false)]
        [TestCase(true)]
        public void DisabledStart_SkipsWorkerAndSnapshots(bool explicitSettings)
        {
            WithProvider((provider, camera, em, tick) =>
            {
                if (explicitSettings)
                {
                    em.CreateEntity(typeof(DepthSettings));
                }

                tick();
                var type = typeof(DepthFrameProvider);
                Assert.IsNull(type.GetField("_service", Private).GetValue(provider));
                Assert.IsNull(type.GetField("_ring", Private).GetValue(provider));
                Assert.IsTrue(provider.enabled);
            });
        }

        [Test]
        public void FirstActivation_InvalidModel_LogsErrorDisablesAndReleasesResources()
        {
            var invalidModel = ScriptableObject.CreateInstance<ModelAsset>();
            try
            {
                WithProvider((provider, camera, em, tick) =>
                {
                    var type = typeof(DepthFrameProvider);
                    type.GetField("_modelAsset", Private).SetValue(provider, invalidModel);
                    type.GetField("_useGpu", Private).SetValue(provider, false);
                    tick();
                    Assert.IsTrue(provider.enabled);
                    Assert.IsTrue((bool)type.GetField("_queriesCreated", Private).GetValue(provider));

                    em.SetComponentData(em.CreateEntity(typeof(DepthSettings)), new DepthSettings { Enabled = 1 });
                    LogAssert.Expect(LogType.Error, new Regex(@"Depth worker failed \(CPU\):"));
                    LogAssert.Expect(LogType.Error, new Regex("Failed to initialize depth provider: .*Depth worker not ready:"));
                    tick();

                    Assert.IsFalse(provider.enabled);
                    Assert.IsNull(type.GetField("_service", Private).GetValue(provider));
                    Assert.IsFalse((bool)type.GetField("_queriesCreated", Private).GetValue(provider));
                    Assert.IsNull(type.GetField("_queryWorld", Private).GetValue(provider));
                    Assert.IsNull(type.GetField("_ecsWorld", Private).GetValue(provider));
                    Assert.AreEqual(Entity.Null, type.GetField("_singletonEntity", Private).GetValue(provider));
                });
            }
            finally
            {
                Object.DestroyImmediate(invalidModel);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LeavingLiveWorld_ClearsSampleAndReleasesOwnership(bool replaceWorld)
        {
            using var replacement = replaceWorld ? new World("Replacement") : null;
            WithProvider((provider, camera, em, tick) =>
            {
                var sample = SetOwnedSample(provider, em, camera.CaptureEpoch);
                World.DefaultGameObjectInjectionWorld = replacement;
                tick();

                var status = em.GetComponentData<DepthSampleStatus>(sample);
                Assert.IsFalse(status.IsValid);
                Assert.AreEqual(0L, status.CaptureId);
                Assert.AreEqual(TrackingWriterOwnershipUtil.Unowned, em.GetComponentData<TrackingWriterOwnership>(sample).Owner);
            });
        }

        [Test]
        public void CaptureEpochChanged_ClearsFreshSampleOnFirstUpdate()
        {
            var asset = LoadDepthModel();
            WithProvider((provider, camera, em, tick) =>
            {
                var type = typeof(DepthFrameProvider);
                type.GetField("_modelAsset", Private).SetValue(provider, asset);
                type.GetField("_useGpu", Private).SetValue(provider, false);
                em.SetComponentData(em.CreateEntity(typeof(DepthSettings)),
                    new DepthSettings { Enabled = 1, MaxSampleAgeUs = long.MaxValue });
                tick();
                var sample = SetOwnedSample(provider, em, camera.CaptureEpoch);
                tick();
                Assert.IsTrue(em.GetComponentData<DepthSampleStatus>(sample).IsValid);

                camera.BumpCaptureEpoch();
                tick();

                var status = em.GetComponentData<DepthSampleStatus>(sample);
                Assert.IsFalse(status.IsValid);
                Assert.AreEqual(0L, status.CaptureId);
            });
        }

        private static Entity SetOwnedSample(DepthFrameProvider provider, EntityManager em, long epoch)
        {
            var sample = DepthSamplingSingletonUtil.GetOrCreateSingleton(em);
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, sample, EntityId.ToULong(provider.GetEntityId())));
            em.SetComponentData(sample, new DepthSampleStatus
            {
                IsValid = true,
                CaptureId = 1,
                CaptureEpoch = epoch,
                CaptureTimestampUs = 1
            });
            typeof(DepthFrameProvider).GetField("_publishedCaptureTimestampUs", Private).SetValue(provider, 1L);
            return sample;
        }

        private static void WithProvider(System.Action<DepthFrameProvider, WebcamFrameProvider, EntityManager, System.Action> test)
        {
            var previous = World.DefaultGameObjectInjectionWorld;
            using var world = new World("Depth disabled");
            World.DefaultGameObjectInjectionWorld = world;
            var go = new GameObject("Depth", typeof(WebcamFrameProvider), typeof(DepthFrameProvider));
            go.TryGetComponent(out DepthFrameProvider provider);
            go.TryGetComponent(out WebcamFrameProvider camera);
            var type = typeof(DepthFrameProvider);
            try
            {
                type.GetField("_webcamSource", Private).SetValue(provider, camera);
                type.GetMethod("InitializeResources", Private).Invoke(provider, null);
                var tick = (System.Action)type.GetMethod("LateUpdate", Private).CreateDelegate(typeof(System.Action), provider);
                test(provider, camera, world.EntityManager, tick);
            }
            finally
            {
                type.GetMethod("OnDisable", Private).Invoke(provider, null);
                World.DefaultGameObjectInjectionWorld = previous;
                Object.DestroyImmediate(go);
            }
        }

        private static ModelAsset LoadDepthModel()
        {
            var asset = AssetDatabase.LoadAssetAtPath<ModelAsset>(ModelPaths.DepthAssetPath);
            if (asset == null)
            {
                Assert.Ignore("MediaPipe/Download Depth Model (DA-V2 Small)로 모델을 먼저 받으세요.");
            }

            return asset;
        }

        [Test]
        public void ToggleAndReplaceWorld_DiscardsPendingResultsAndReusesWorker()
        {
            var asset = LoadDepthModel();

            var previous = World.DefaultGameObjectInjectionWorld;
            using var world = new World("Depth");
            using var next = new World("Depth replacement");
            World.DefaultGameObjectInjectionWorld = world;
            var go = new GameObject("Depth", typeof(WebcamFrameProvider), typeof(DepthFrameProvider));
            go.TryGetComponent(out DepthFrameProvider provider);
            go.TryGetComponent(out WebcamFrameProvider camera);
            var type = typeof(DepthFrameProvider);
            try
            {
                type.GetField("_webcamSource", Private).SetValue(provider, camera);
                type.GetField("_modelAsset", Private).SetValue(provider, asset);
                type.GetField("_useGpu", Private).SetValue(provider, false);
                var tick = (System.Action)type.GetMethod("LateUpdate", Private).CreateDelegate(typeof(System.Action), provider);
                var em = world.EntityManager;
                var settings = em.CreateEntity(typeof(DepthSettings));
                var hand = em.CreateEntity(typeof(HandTrackingStatus), typeof(LandmarkElement));
                var pose = em.CreateEntity(typeof(PoseTrackingStatus), typeof(PoseLandmarkElement));
                var epoch = camera.CaptureEpoch;
                em.SetComponentData(hand, new HandTrackingStatus { CaptureId = 1, CaptureEpoch = epoch });
                em.SetComponentData(pose, new PoseTrackingStatus { CaptureId = 2, CaptureEpoch = epoch });
                type.GetMethod("InitializeResources", Private).Invoke(provider, null);
                tick();
                Assert.IsNull(type.GetField("_service", Private).GetValue(provider));
                em.SetComponentData(settings, new DepthSettings { Enabled = 1 });
                tick();
                var service = (DepthInferenceService)type.GetField("_service", Private).GetValue(provider);
                var ring = (CaptureSnapshotRing)type.GetField("_ring", Private).GetValue(provider);
                Assert.IsTrue(ring.TryGet(1, epoch, out _));
                Assert.IsTrue(ring.TryGet(2, epoch, out _));

                var sample = SetOwnedSample(provider, em, epoch);
                const int size = 140;
                var input = new float[3 * size * size];
                Assert.IsTrue(service.TrySubmit(input, size, size, 1, 1000, epoch));
                em.SetComponentData(settings, DepthSettings.Default);
                em.SetComponentData(hand, new HandTrackingStatus { CaptureId = 3, CaptureEpoch = epoch });
                em.SetComponentData(pose, new PoseTrackingStatus { CaptureId = 4, CaptureEpoch = epoch });
                Drain(service, tick);
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
                Assert.IsFalse(ring.TryGet(3, epoch, out _));
                Assert.IsFalse(ring.TryGet(4, epoch, out _));

                em.SetComponentData(settings, new DepthSettings { Enabled = 1 });
                tick();
                Assert.AreSame(service, type.GetField("_service", Private).GetValue(provider));
                Assert.IsTrue(ring.TryGet(3, epoch, out _));
                em.SetComponentData(settings, DepthSettings.Default);
                tick();
                em.SetComponentData(settings, new DepthSettings { Enabled = 1 });
                tick();
                Assert.AreSame(service, type.GetField("_service", Private).GetValue(provider));
                var completed = service.CompletedCount;
                Assert.IsTrue(service.TrySubmit(input, size, size, 3, 3000, epoch));
                World.DefaultGameObjectInjectionWorld = next;
                var other = next.EntityManager;
                other.SetComponentData(other.CreateEntity(typeof(DepthSettings)), new DepthSettings { Enabled = 1 });
                Drain(service, tick);
                Assert.AreEqual(completed, service.CompletedCount);
                var otherSample = DepthSamplingSingletonUtil.GetOrCreateSingleton(other);
                Assert.AreEqual(0L, other.GetComponentData<DepthSampleStatus>(otherSample).CaptureId);
                Assert.IsFalse(((CaptureSnapshotRing)type.GetField("_ring", Private).GetValue(provider)).TryGet(3, epoch, out _));
            }
            finally
            {
                type.GetMethod("OnDisable", Private).Invoke(provider, null);
                World.DefaultGameObjectInjectionWorld = previous;
                Object.DestroyImmediate(go);
            }
        }

        private static void Drain(DepthInferenceService service, System.Action tick)
        {
            var deadline = System.DateTime.UtcNow.AddSeconds(30);
            while (service.IsBusy && System.DateTime.UtcNow < deadline)
            {
                tick();
                if (service.IsBusy) System.Threading.Thread.Sleep(10);
            }

            Assert.IsFalse(service.IsBusy);
        }

        [Test]
        public void DestroyedQueryWorld_DisableDoesNotDisposeDeadQueries()
        {
            var go = new GameObject("Depth query lifetime");
            go.SetActive(false);
            var provider = go.AddComponent<DepthFrameProvider>();
            var world = new World("Depth query owner");
            try
            {
                var type = typeof(DepthFrameProvider);
                type.GetField("_ecsWorld", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(provider, world);
                type.GetMethod("EnsureQueries", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(provider, new object[] { world.EntityManager });
                world.Dispose();
                // 원래 World가 먼저 파괴되는 Play 종료 순서를 재현한다.
                var disable = type.GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic);
                disable.Invoke(provider, null);
                disable.Invoke(provider, null);
                Assert.IsFalse((bool)type.GetField("_queriesCreated", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(provider));
            }
            finally
            {
                if (world.IsCreated) world.Dispose();
                Object.DestroyImmediate(go);
            }
        }
    }
}
