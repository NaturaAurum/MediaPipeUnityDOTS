using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Models;
using MediaPipeUnityDots.Runtime.Tracking;
using NUnit.Framework;
using Unity.Entities;
using Unity.InferenceEngine;
using Unity.Jobs;
using Unity.Transforms;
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
        public void LeavingLiveWorld_InvalidatesBeforeFirstRenderWithoutLateUpdate(bool replaceWorld)
        {
            using var replacement = replaceWorld ? new World("Replacement") : null;
            WithProvider((provider, camera, em, _) =>
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var expiry = world.GetOrCreateSystem<DepthSampleExpirySystem>();
                const long stamp = 1000000000000L;
                SetCaptureClock(camera, stamp);
                var sample = SetOwnedSample(provider, em, camera.CaptureEpoch, stamp);
                typeof(DepthFrameProvider).GetField("_lastWebcamEpoch", Private).SetValue(provider, camera.CaptureEpoch);
                expiry.Update(world.Unmanaged);
                Assert.IsTrue(em.GetComponentData<DepthSampleStatus>(sample).IsValid);

                World.DefaultGameObjectInjectionWorld = replacement;
                expiry.Update(world.Unmanaged);
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
            });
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

        private static void SetCaptureClock(WebcamFrameProvider camera, long timestampUs)
        {
            // 실제 경과 시간보다 큰 단조 시각을 지정해 경계에서 1μs도 흐르지 않게 한다.
            var clock = typeof(WebcamFrameProvider).GetField("_captureClock", Private).GetValue(camera);
            clock.GetType().GetField("_lastTimestampUs", Private).SetValue(clock, timestampUs);
        }

        private static Entity SetOwnedSample(DepthFrameProvider provider, EntityManager em, long epoch, long timestampUs = 1)
        {
            var sample = DepthSamplingSingletonUtil.GetOrCreateSingleton(em);
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, sample, EntityId.ToULong(provider.GetEntityId())));
            em.SetComponentData(sample, new DepthSampleStatus
            {
                IsValid = true,
                CaptureId = 1,
                CaptureEpoch = epoch,
                CaptureTimestampUs = timestampUs
            });
            typeof(DepthFrameProvider).GetField("_publishedCaptureTimestampUs", Private).SetValue(provider, timestampUs);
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

        [TestCase(199999, 0, false, 200001)]
        [TestCase(199999, 0, true)]
        [TestCase(200000, 0, true)]
        [TestCase(200001, 0, false)]
        [TestCase(150000, -99999, true)]
        [TestCase(150000, -100000, true)]
        [TestCase(150000, -100001, false)]
        [TestCase(150000, 99999, true)]
        [TestCase(150000, 100000, true)]
        [TestCase(150000, 100001, false)]
        public void CompletedDepth_UsesCaptureAgeAndLandmarkAlignment(int age, int delta, bool applies, int renderAge = 0)
        {
            WithProvider((provider, camera, em, _) =>
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var expiry = world.GetOrCreateSystem<DepthSampleExpirySystem>();
                var render = world.GetOrCreateSystem<LandmarkRenderSystem>();
                var point = em.CreateEntity(typeof(LandmarkPoint), typeof(LocalTransform), typeof(LandmarkDepthCorrection));
                var source = DepthRenderBlendTests.CreateHandSource(em);
                var settings = DepthSettings.Default;
                settings.Enabled = 1;
                settings.Weight = 1f;
                em.SetComponentData(source, settings);
                em.SetComponentData(source, new OneEuroFilterSettings { RenderMode = 1 });
                const long stamp = 1000000000000L;
                var raw = new HandTrackingStatus { IsValid = true, CaptureTimestampUs = stamp + delta };
                raw.HandednessList.Add(0);
                em.SetComponentData(source, raw);
                var sample = DepthSamplingSingletonUtil.GetOrCreateSingleton(em);
                var ring = new CaptureSnapshotRing();
                var xy = new float[CaptureSnapshotRing.HandLandmarks * 2];
                System.Array.Fill(xy, 0.5f);
                ring.UpsertHand(1, 0, 640, 480, 1, new[] { 1 }, xy);
                var type = typeof(DepthFrameProvider);
                type.GetField("_ring", Private).SetValue(provider, ring);
                type.GetField("_lastWebcamEpoch", Private).SetValue(provider, 0L);
                void SetAge(long us) => SetCaptureClock(camera, stamp + us);
                var completed = new DepthInferenceService.CompletedMap
                {
                    CaptureId = 1,
                    CaptureTimestampUs = stamp,
                    Width = 2,
                    Height = 2,
                    Values = new[] { 1f, 1f, 1f, 1f }
                };
                void Publish() => type.GetMethod("PublishSample", Private).Invoke(provider, new object[] { em, completed, settings });
                void Render(bool corrected)
                {
                    expiry.Update(world.Unmanaged);
                    render.Update(world.Unmanaged);
                    var state = em.GetComponentData<LandmarkDepthCorrection>(point);
                    Assert.AreEqual(corrected ? 1 : 0, state.Initialized);
                    Assert.AreEqual(corrected ? 5.35f : 5.3f, em.GetComponentData<LocalTransform>(point).Position.z, 1e-5f);
                }

                em.SetComponentData(point, new LandmarkDepthCorrection
                {
                    Initialized = 1,
                    Identity = 1,
                    LastDepthTimestampUs = stamp - 1
                });
                SetAge(age);
                Publish();
                Assert.AreEqual(age <= 200000, em.GetComponentData<DepthSampleStatus>(sample).IsValid);
                if (age <= 200000)
                {
                    Assert.AreEqual(1, em.GetBuffer<HandDepthSampleElement>(sample, true)[0].Handedness);
                }

                raw.HandednessList[0] = 1;
                em.SetComponentData(source, raw);
                if (renderAge != 0)
                {
                    SetAge(renderAge);
                }
                Render(applies);
                if (!applies)
                {
                    return;
                }

                SetAge(200000);
                Render(true);
                SetAge(200001);
                Render(false);
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);

                completed.CaptureTimestampUs += 200001;
                raw.CaptureTimestampUs = completed.CaptureTimestampUs;
                raw.CaptureEpoch = 1;
                em.SetComponentData(source, raw);
                Publish();
                Assert.IsTrue(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
                Render(false);
                camera.BumpCaptureEpoch();
                raw.CaptureEpoch = 0;
                em.SetComponentData(source, raw);
                Render(false);
                Publish();
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
            });
        }

        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        public void PublishSample_PreservesWritersObservedBeforeTrackingOwnershipChanged(int poseCount, bool reacquire)
        {
            WithProvider((provider, camera, em, _) =>
            {
                camera.RecordCapture(640, 480, false);
                const long stamp = 1000000000000L;
                SetCaptureClock(camera, stamp);
                var hands = em.CreateEntity(typeof(HandTrackingStatus), typeof(LandmarkElement), typeof(TrackingWriterOwnership));
                var poses = em.CreateEntity(typeof(PoseTrackingStatus), typeof(PoseLandmarkElement), typeof(TrackingWriterOwnership));
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, hands, 11));
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, poses, 12));
                var handGeneration = em.GetComponentData<TrackingWriterOwnership>(hands).Generation;
                var poseGeneration = em.GetComponentData<TrackingWriterOwnership>(poses).Generation;
                var raw = new HandTrackingStatus { CaptureId = 1, HandCount = 1, IsValid = true };
                raw.HandednessList.Add(1);
                em.SetComponentData(hands, raw);
                em.SetComponentData(poses, new PoseTrackingStatus { CaptureId = 1, PoseCount = poseCount, IsValid = true });
                for (var i = 0; i < CaptureSnapshotRing.HandLandmarks; i++)
                {
                    em.GetBuffer<LandmarkElement>(hands).Add(new LandmarkElement { X = 0.5f, Y = 0.5f });
                }
                for (var i = 0; i < poseCount * CaptureSnapshotRing.PoseLandmarks; i++)
                {
                    em.GetBuffer<PoseLandmarkElement>(poses).Add(new PoseLandmarkElement
                    {
                        PoseIndex = i / CaptureSnapshotRing.PoseLandmarks,
                        X = 0.5f,
                        Y = 0.5f
                    });
                }

                var type = typeof(DepthFrameProvider);
                type.GetField("_ring", Private).SetValue(provider, new CaptureSnapshotRing());
                type.GetMethod("ObserveSnapshots", Private).Invoke(provider, new object[] { em });
                TrackingWriterOwnershipUtil.Release(em, hands, 11);
                TrackingWriterOwnershipUtil.Release(em, poses, 12);
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, hands, reacquire ? 11UL : 21UL));
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(em, poses, reacquire ? 12UL : 22UL));
                em.SetComponentData(poses, new PoseTrackingStatus { CaptureId = 2, PoseCount = 1, IsValid = true });
                var completed = new DepthInferenceService.CompletedMap
                {
                    CaptureId = 1,
                    CaptureTimestampUs = stamp,
                    Width = 2,
                    Height = 2,
                    Values = new[] { 1f, 1f, 1f, 1f }
                };
                type.GetMethod("PublishSample", Private).Invoke(provider, new object[] { em, completed, DepthSettings.Default });
                var sample = DepthSamplingSingletonUtil.GetOrCreateSingleton(em);
                var status = em.GetComponentData<DepthSampleStatus>(sample);
                Assert.AreEqual(1, status.HandValidMask);
                Assert.AreEqual(poseCount, status.PoseCount);
                Assert.AreEqual(poseCount == 1 ? 1 : 0, status.PoseValid);
                Assert.AreEqual(status.PoseValid, em.GetBuffer<PoseDepthSampleElement>(sample, true).Length);
                Assert.AreEqual(handGeneration, status.HandGeneration);
                Assert.AreEqual(poseGeneration, status.PoseGeneration);
                Assert.AreNotEqual(em.GetComponentData<TrackingWriterOwnership>(hands).Generation, status.HandGeneration);
                Assert.AreNotEqual(em.GetComponentData<TrackingWriterOwnership>(poses).Generation, status.PoseGeneration);
                Assert.AreEqual(11UL, status.HandWriter);
                Assert.AreEqual(12UL, status.PoseWriter);
                Assert.AreEqual(EntityId.ToULong(provider.GetEntityId()), status.DepthWriter);
            });
        }

        [Test]
        public void DepthProvider_ReactivationStartsNewOwnershipAndRejectsPendingOldResult()
        {
            WithProvider((provider, camera, em, _) =>
            {
                const long stamp = 1000000000000L;
                SetCaptureClock(camera, stamp);
                var type = typeof(DepthFrameProvider);
                var sample = DepthSamplingSingletonUtil.GetOrCreateSingleton(em);
                var completed = new DepthInferenceService.CompletedMap
                {
                    CaptureId = 1,
                    CaptureTimestampUs = stamp,
                    Width = 2,
                    Height = 2,
                    Values = new[] { 1f, 1f, 1f, 1f }
                };
                var ring = new CaptureSnapshotRing();
                var xy = new float[2 * CaptureSnapshotRing.PoseLandmarks];
                System.Array.Fill(xy, 0.5f);
                ring.UpsertPose(1, 0, 640, 480, 1, xy);
                void Publish()
                {
                    type.GetField("_ring", Private).SetValue(provider, ring);
                    type.GetMethod("PublishSample", Private).Invoke(provider, new object[] { em, completed, DepthSettings.Default });
                }

                Publish();
                var original = em.GetComponentData<DepthSampleStatus>(sample);
                Assert.IsTrue(original.IsValid);
                var previous = em.GetComponentData<TrackingWriterOwnership>(sample);
                type.GetMethod("OnDisable", Private).Invoke(provider, null);
                Assert.Zero(em.GetComponentData<TrackingWriterOwnership>(sample).Owner);
                type.GetMethod("InitializeResources", Private).Invoke(provider, null);
                Publish();
                var current = em.GetComponentData<DepthSampleStatus>(sample);
                Assert.IsTrue(current.IsValid);
                Assert.AreEqual(original.DepthWriter, current.DepthWriter);
                Assert.AreNotEqual(original.DepthGeneration, current.DepthGeneration);

                type.GetField("_submittedWriter", Private).SetValue(provider, previous);
                type.GetField("_lastSubmittedCaptureId", Private).SetValue(provider, 1L);
                em.SetComponentData(sample, default(DepthSampleStatus));
                Publish();
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
            });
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

        private static readonly System.Threading.ManualResetEventSlim ReleaseReader = new(true);

        private struct InputReader : IJob
        {
            public void Execute() => ReleaseReader.Wait(5000);
        }

        [UnityTest]
        public IEnumerator DiscardAcrossTransitions_PreservesMapAndCountsEachCaptureOnce(
            [Values(BackendType.CPU, BackendType.GPUCompute)] BackendType backend)
        {
            if (backend == BackendType.GPUCompute &&
                (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback))
            {
                Assert.Ignore("GPUCompute 비동기 리드백을 지원하지 않습니다.");
            }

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
                type.GetField("_useGpu", Private).SetValue(provider, backend == BackendType.GPUCompute);
                var tick = (System.Action)type.GetMethod("LateUpdate", Private).CreateDelegate(typeof(System.Action), provider);
                var em = world.EntityManager;
                var settings = em.CreateEntity(typeof(DepthSettings));
                var on = new DepthSettings { Enabled = 1, MaxSampleAgeUs = long.MaxValue };
                em.SetComponentData(settings, on);
                var other = next.EntityManager;
                other.SetComponentData(other.CreateEntity(typeof(DepthSettings)), on);
                tick();
                var service = (DepthInferenceService)type.GetField("_service", Private).GetValue(provider);
                var worker = (Worker)typeof(DepthInferenceService).GetField("_worker", Private).GetValue(service);
                var dropped = type.GetField("_droppedCount", Private);
                const int size = 140;
                var input = new float[3 * size * size];
                var epoch = camera.CaptureEpoch;
                var deadline = System.DateTime.UtcNow.AddSeconds(90);
                Assert.IsTrue(service.TrySubmit(input, size, size, 1, 1000, epoch));
                DepthInferenceService.CompletedMap first;
                while (!service.TryTakeCompleted(out first))
                {
                    Assert.Less(System.DateTime.UtcNow, deadline);
                    yield return null;
                }

                var original = (float[])first.Values.Clone();
                System.Array.Fill(input, 1f);
                var sample = SetOwnedSample(provider, em, epoch);
                Assert.IsTrue(service.TrySubmit(input, size, size, 2, 2000, epoch));
                if (backend == BackendType.CPU)
                {
                    // 첫 출력이 준비된 뒤에도 입력을 참조하는 Job이 남아 있는 경우.
                    while (!worker.PeekOutput().IsReadbackRequestDone())
                    {
                        Assert.Less(System.DateTime.UtcNow, deadline);
                        yield return null;
                    }

                    var tensor = (Tensor<float>)typeof(DepthInferenceService).GetField("_inputTensor", Private).GetValue(service);
                    ReleaseReader.Reset();
                    ((CPUTensorData)tensor.dataOnBackend).reuse = new InputReader().Schedule();
                }

                em.SetComponentData(settings, DepthSettings.Default);
                tick();
                Assert.IsTrue(service.IsBusy);
                Assert.IsFalse(service.TrySubmit(input, size, size, 3, 3000, epoch));
                Assert.AreEqual(0L, dropped.GetValue(provider));
                Assert.IsFalse(em.GetComponentData<DepthSampleStatus>(sample).IsValid);
                ReleaseReader.Set();
                em.SetComponentData(settings, on);
                while (service.IsBusy)
                {
                    Assert.Less(System.DateTime.UtcNow, deadline);
                    tick();
                    yield return null;
                }

                Assert.AreEqual(1L, dropped.GetValue(provider));
                for (var id = 3; id <= 5; id++)
                {
                    Assert.IsTrue(service.TrySubmit(input, size, size, id, id * 1000, epoch));
                    while (!worker.PeekOutput().IsReadbackRequestDone())
                    {
                        Assert.Less(System.DateTime.UtcNow, deadline);
                        yield return null;
                    }

                    if (id == 3)
                    {
                        em.SetComponentData(settings, DepthSettings.Default);
                    }
                    else
                    {
                        World.DefaultGameObjectInjectionWorld = id == 4 ? null : next;
                    }

                    tick();
                    Assert.IsFalse(service.IsBusy);
                    tick();
                    Assert.AreEqual(id - 1, dropped.GetValue(provider));
                    Assert.AreEqual(0L, type.GetField("_completedCount", Private).GetValue(provider));
                    Assert.AreEqual(1L, service.CompletedCount);
                    Assert.AreEqual(0L, service.ReadbackFailures);
                    CollectionAssert.AreEqual(original, first.Values);
                    if (id < 5)
                    {
                        World.DefaultGameObjectInjectionWorld = world;
                        em.SetComponentData(settings, on);
                        tick();
                    }
                }

                var target = DepthSamplingSingletonUtil.GetOrCreateSingleton(other);
                Assert.AreEqual(0L, other.GetComponentData<DepthSampleStatus>(target).CaptureId);
                var ring = (CaptureSnapshotRing)type.GetField("_ring", Private).GetValue(provider);
                ring.UpsertPose(6, epoch, size, size, 1, null);
                Assert.IsTrue(service.TrySubmit(input, size, size, 6, 6000, epoch));
                while (service.IsBusy)
                {
                    Assert.Less(System.DateTime.UtcNow, deadline);
                    tick();
                    if (service.IsBusy) yield return null;
                }

                Assert.AreEqual(6L, other.GetComponentData<DepthSampleStatus>(target).CaptureId);
                Assert.AreEqual(4L, dropped.GetValue(provider));
                Assert.AreEqual(1L, type.GetField("_completedCount", Private).GetValue(provider));
                Assert.AreEqual(2L, service.CompletedCount);
            }
            finally
            {
                ReleaseReader.Set();
                type.GetMethod("OnDisable", Private).Invoke(provider, null);
                World.DefaultGameObjectInjectionWorld = previous;
                Object.DestroyImmediate(go);
            }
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
