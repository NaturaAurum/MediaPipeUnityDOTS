using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Interop;
using MediaPipeUnityDots.Runtime.Tracking;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.TestTools;

namespace MediaPipeUnityDots.Tests.EditMode
{
    /// <summary>
    /// 네이티브 DLL 없이 결과 상태 전환과 caller-owned 복사 계약을 검증한다.
    /// </summary>
    public sealed class TrackingResultContractTests
    {
        private const int WaitTimeoutMs = 5000;

        [TestCase(nameof(WebcamFrameProvider.LatestPixels))]
        [TestCase(nameof(WebcamFrameProvider.LatestCaptureId))]
        [TestCase(nameof(WebcamFrameProvider.LatestCaptureTimestampUs))]
        [TestCase(nameof(WebcamFrameProvider.LatestPixelWidth))]
        [TestCase(nameof(WebcamFrameProvider.LatestPixelHeight))]
        [TestCase(nameof(WebcamFrameProvider.LatestFlipVertically))]
        [TestCase(nameof(WebcamFrameProvider.LatestStamp))]
        public void Webcam_EarlyReadBeforeUpdate_UsesNewCaptureOnce(string first)
        {
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider));
            try
            {
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var source));
                var update = typeof(WebcamFrameProvider).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
                var frame = 1;
                var updated = true;
                var width = 2;
                var height = 3;
                var mirrored = false;
                byte cameraPixel = 10;
                var reads = 0;
                source.FrameIndex = () => frame;
                source.ReadMetadata = () => (updated, width, height, mirrored);
                source.ReadPixels = buffer =>
                {
                    reads++;
                    buffer[0].r = cameraPixel;
                    return buffer;
                };

                update.Invoke(source, null);
                var a = source.LatestStamp;
                Assert.AreEqual(1, a.CaptureId);
                Assert.Zero(reads);

                // 카메라만 B로 바꾼다. 아직 프로바이더의 Update를 호출하지 않는다.
                frame++;
                width = 4;
                height = 2;
                mirrored = true;
                cameraPixel = 20;
                switch (first)
                {
                    case nameof(WebcamFrameProvider.LatestPixels):
                        Assert.AreEqual(20, source.LatestPixels[0].r);
                        break;
                    case nameof(WebcamFrameProvider.LatestCaptureId):
                        Assert.AreEqual(2, source.LatestCaptureId);
                        break;
                    case nameof(WebcamFrameProvider.LatestCaptureTimestampUs):
                        Assert.Greater(source.LatestCaptureTimestampUs, a.CaptureTimestampUs);
                        break;
                    case nameof(WebcamFrameProvider.LatestPixelWidth):
                        Assert.AreEqual(width, source.LatestPixelWidth);
                        break;
                    case nameof(WebcamFrameProvider.LatestPixelHeight):
                        Assert.AreEqual(height, source.LatestPixelHeight);
                        break;
                    case nameof(WebcamFrameProvider.LatestFlipVertically):
                        Assert.IsFalse(source.LatestFlipVertically);
                        break;
                    case nameof(WebcamFrameProvider.LatestStamp):
                        Assert.AreEqual(2, source.LatestStamp.CaptureId);
                        break;
                }

                Assert.AreEqual(first == nameof(WebcamFrameProvider.LatestPixels) ? 1 : 0, reads);
                var b = source.LatestStamp;
                Assert.AreEqual(2, b.CaptureId);
                Assert.Greater(b.CaptureTimestampUs, a.CaptureTimestampUs);
                var raw = source.LatestPixels;
                Assert.AreEqual(8, raw.Length);
                Assert.AreEqual(20, raw[0].r);
                update.Invoke(source, null);
                Assert.AreEqual(b, source.LatestStamp);
                Assert.AreSame(raw, source.LatestPixels);
                Assert.AreEqual(width, source.LatestPixelWidth);
                Assert.AreEqual(height, source.LatestPixelHeight);
                Assert.IsFalse(source.LatestFlipVertically);

                var body = new ScriptedBody<MpudHandResult>();
                using var service = new HandTrackingService(body);
                body.Add(HandResult(100, 0, 0, 0f));
                Assert.IsTrue(service.TrySubmitLatest(source));
                Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
                Assert.AreEqual(b.CaptureId, service.LatestMetadata.CaptureId);
                Assert.AreEqual(b.CaptureTimestampUs, service.LatestMetadata.CaptureTimestampUs);

                frame++;
                updated = false;
                update.Invoke(source, null);
                Assert.AreEqual(b, source.LatestStamp);
                Assert.AreSame(raw, source.LatestPixels);
                Assert.IsFalse(service.TrySubmitLatest(source));
                Assert.AreEqual(1, reads);

                // 새 영상이 없는 다음 프레임에도 아직 읽지 않은 캡처를 소비할 수 있다.
                frame++;
                updated = true;
                cameraPixel = 30;
                update.Invoke(source, null);
                Assert.AreEqual(1, reads);
                frame++;
                updated = false;
                Assert.AreEqual(30, source.LatestPixels[0].r);
                Assert.AreEqual(3, source.LatestCaptureId);
                Assert.AreEqual(2, reads);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [TestCase(false, 30, 40, 10, 20)]
        [TestCase(true, 10, 20, 30, 40)]
        public void Webcam_SubmitsTopRowFirst(bool mirrored, byte a, byte b, byte c, byte d)
        {
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider));
            try
            {
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var source));
                source.ReadMetadata = () => (true, 2, 2, mirrored);
                source.ReadPixels = pixels =>
                {
                    pixels[0].r = a;
                    pixels[1].r = b;
                    pixels[2].r = c;
                    pixels[3].r = d;
                    return pixels;
                };
                Color32[] submitted = null;
                var body = new ScriptedBody<MpudHandResult> { OnInvoke = item => submitted = item.Pixels };
                using var service = new HandTrackingService(body);
                body.Add(HandResult(100, 0, 0, 0f));
                Assert.IsTrue(service.TrySubmitLatest(source));
                Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
                CollectionAssert.AreEqual(new byte[] { 10, 20, 30, 40 }, Array.ConvertAll(submitted, p => p.r));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Webcam_ReadsOnlyOnDemand_AndPreservesSubmittedRows(bool flip)
        {
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            try
            {
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var source));
                var reads = 0;
                source.ReadPixels = buffer =>
                {
                    reads++;
                    for (var i = 0; i < buffer.Length; i++)
                    {
                        buffer[i].r = (byte)(source.LatestCaptureId * 10 + i);
                    }
                    return buffer;
                };

                var body = new ScriptedBody<MpudHandResult>();
                Color32[] submitted = null;
                body.OnInvoke = item =>
                {
                    entered.Set();
                    release.Wait(WaitTimeoutMs);
                    submitted = item.Pixels;
                };
                using var service = new HandTrackingService(body);
                source.RecordCapture(2, 2, false);
                var firstTime = source.LatestCaptureTimestampUs;
                source.RecordCapture(2, 3, flip);
                var stamp = source.LatestStamp;
                Assert.Greater(stamp.CaptureTimestampUs, firstTime);
                Assert.Zero(reads);

                body.Add(HandResult(100, 0, 0, 0f));
                Assert.IsTrue(service.TrySubmitLatest(source));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                var raw = source.LatestPixels;
                Assert.AreEqual(20, raw[0].r);
                Assert.AreEqual(1, reads);
                source.RecordCapture(2, 3, false);
                Assert.IsFalse(service.TrySubmitLatest(source));
                Assert.AreEqual(1, reads);
                Assert.AreSame(raw, source.LatestPixels);
                Assert.AreEqual(30, raw[0].r);
                release.Set();
                Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
                Assert.AreEqual(stamp.CaptureTimestampUs, service.LatestMetadata.CaptureTimestampUs);
                CollectionAssert.AreEqual(flip ? new byte[] { 24, 25, 22, 23, 20, 21 }
                    : new byte[] { 20, 21, 22, 23, 24, 25 }, Array.ConvertAll(submitted, p => p.r));

                body.Add(HandResult(200, 0, 0, 0f));
                Assert.IsTrue(service.TrySubmitLatest(source));
                Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
                Assert.IsFalse(service.TrySubmitLatest(source));
                service.ResetTracker();
                source.BumpCaptureEpoch();
                body.Add(HandResult(300, 0, 0, 0f));
                Assert.IsTrue(SpinWait.SpinUntil(() => service.TrySubmitLatest(source), WaitTimeoutMs));
                Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
                Assert.AreEqual(source.CaptureEpoch, service.LatestMetadata.CaptureEpoch);
                Assert.AreEqual(2, reads);
                source.RecordCapture(3, 1, true);
                Assert.AreEqual(3, source.LatestPixels.Length);
                Assert.AreEqual(40, source.LatestPixels[0].r);
                Assert.AreEqual(3, reads);
            }
            finally
            {
                release.Set();
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void HandService_PollDistinguishesResultLossFaultResetStaleAndDisposed()
        {
            var body = new ScriptedBody<MpudHandResult>();
            using var service = new HandTrackingService(body);
            var pixels = new Color32[4];
            var destination = new MpudNormalizedLandmark[HandTrackingSnapshot.LandmarkCapacity];

            body.Add(HandResult(100, 1, 1, 0.25f));
            Assert.IsTrue(service.TrySubmit(pixels, 2, 2, false, new CaptureStamp(1, 10, 7)));
            Assert.AreEqual(TrackingResultStatus.Success, Take(service));
            Assert.AreEqual(1, service.LatestMetadata.CaptureId);
            Assert.AreEqual(1, service.CopyLatestHandLandmarksTo(0, destination));
            Assert.AreEqual(0.25f, destination[0].x, 1e-6f);

            body.Add(HandResult(200, 0, 0, 0f));
            Assert.IsTrue(service.TrySubmit(pixels, 2, 2, false, new CaptureStamp(2, 20, 7)));
            Assert.AreEqual(TrackingResultStatus.NoDetection, Take(service));
            Assert.IsFalse(service.LatestIsValid);
            Assert.AreEqual(0, service.CopyLatestHandLandmarksTo(0, destination));
            AssertZero(destination);

            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("native failure"));
            body.Add(HandResult(0, 0, 0, 0f), false, "native failure");
            Assert.IsTrue(service.TrySubmit(pixels, 2, 2, false, new CaptureStamp(3, 30, 7)));
            Assert.AreEqual(TrackingResultStatus.Error, Take(service));
            Assert.IsFalse(service.LatestIsValid);
            StringAssert.Contains("native failure", service.LatestError);
            Assert.AreEqual(0, service.CopyLatestHandLandmarksTo(0, destination));
            AssertZero(destination);

            service.ResetTracker();
            Assert.AreEqual(TrackingResultStatus.Reset, service.LatestStatus);
            body.Add(HandResult(300, 1, 1, 0.75f));
            Assert.IsTrue(SpinWait.SpinUntil(
                () => service.TrySubmit(pixels, 2, 2, false, new CaptureStamp(4, 40, 8)),
                WaitTimeoutMs), "tracker did not reopen after reset");
            Assert.AreEqual(TrackingResultStatus.Success, Take(service));

            body.Add(HandResult(300, 1, 1, 0.9f));
            Assert.IsTrue(service.TrySubmit(pixels, 2, 2, false, new CaptureStamp(5, 50, 8)));
            Assert.AreEqual(TrackingResultStatus.Stale, Take(service));
            Assert.IsFalse(service.LatestIsValid);
            Assert.AreEqual(0, service.CopyLatestHandLandmarksTo(0, destination));
            AssertZero(destination);

            service.Dispose();
            Assert.AreEqual(TrackingResultStatus.Disposed, service.LatestStatus);
            Assert.AreEqual(TrackingResultStatus.Disposed, service.Poll());
            Assert.Throws<ObjectDisposedException>(() => service.CopyLatestHandLandmarksTo(0, destination));
        }

        [Test]
        public void TrackingMetadata_SeparatesWaitingDetectionFaultAndLifecycleStates()
        {
            var resultStatuses = new[]
            {
                TrackingResultStatus.Waiting,
                TrackingResultStatus.Success,
                TrackingResultStatus.NoDetection,
                TrackingResultStatus.Error,
                TrackingResultStatus.Stale,
                TrackingResultStatus.Reset,
                TrackingResultStatus.Disposed,
            };

            foreach (var resultStatus in resultStatuses)
            {
                var metadata = new TrackingResultMetadata(
                    resultStatus, 100, 2, 200, 3, 4, 5, 6);
                Assert.AreEqual(resultStatus, metadata.Status);
                Assert.AreEqual(resultStatus == TrackingResultStatus.Success
                    || resultStatus == TrackingResultStatus.NoDetection, metadata.HasResult);
                Assert.AreEqual(resultStatus == TrackingResultStatus.Error
                    || resultStatus == TrackingResultStatus.Disposed, metadata.IsTerminal);
            }
        }

        [Test]
        public void HandSnapshot_ClampsPayloadAndClearsCallerBufferOnEmptyAndReset()
        {
            var snapshot = new HandTrackingSnapshot();
            var result = HandResult(10, 1, 1, 0.5f);
            snapshot.UpdateFrom(ref result);
            var destination = new MpudNormalizedLandmark[HandTrackingSnapshot.LandmarkCapacity];
            Assert.AreEqual(1, snapshot.CopyHandLandmarksTo(0, destination));
            Assert.AreEqual(0.5f, destination[0].x, 1e-6f);

            result = HandResult(20, 1, 0, 0f);
            snapshot.UpdateFrom(ref result);
            Assert.AreEqual(0, snapshot.CopyHandLandmarksTo(0, destination));
            AssertZero(destination);

            snapshot.ResetToEmpty();
            Assert.AreEqual(0, snapshot.CopyHandWorldLandmarksTo(0, destination));
            AssertZero(destination);
        }

        [Test]
        public void FacePoseAndHolisticSnapshotsCopyRawPayloadAndResetToEmpty()
        {
            var face = new FaceTrackingSnapshot();
            FaceResult(11, out var faceResult);
            face.UpdateFrom(ref faceResult);
            var faceLandmarks = new MpudNormalizedLandmark[FaceTrackingSnapshot.LandmarkCapacity];
            var blendshapes = new float[FaceTrackingSnapshot.BlendshapeCapacity];
            Assert.AreEqual(1, face.CopyFaceLandmarksTo(0, faceLandmarks));
            Assert.AreEqual(1, face.CopyFaceBlendshapesTo(0, blendshapes));
            Assert.AreEqual(0.1f, faceLandmarks[0].x, 1e-6f);
            Assert.AreEqual(0.75f, blendshapes[0], 1e-6f);
            face.ResetToEmpty();
            Assert.AreEqual(0, face.CopyFaceLandmarksTo(0, faceLandmarks));
            Assert.AreEqual(0, face.CopyFaceBlendshapesTo(0, blendshapes));
            AssertZero(faceLandmarks);
            AssertZero(blendshapes);

            var pose = new PoseTrackingSnapshot();
            PoseResult(12, out var poseResult);
            pose.UpdateFrom(ref poseResult);
            var poseLandmarks = new MpudNormalizedLandmark[PoseTrackingSnapshot.LandmarkCapacity];
            Assert.AreEqual(1, pose.CopyPoseLandmarksTo(0, poseLandmarks));
            Assert.AreEqual(1, pose.CopyPoseWorldLandmarksTo(0, poseLandmarks));
            Assert.AreEqual(0.4f, poseLandmarks[0].x, 1e-6f);
            pose.ResetToEmpty();
            Assert.AreEqual(0, pose.CopyPoseLandmarksTo(0, poseLandmarks));
            AssertZero(poseLandmarks);

            var holistic = new HolisticTrackingSnapshot();
            HolisticResult(13, out var holisticResult);
            holistic.UpdateFrom(ref holisticResult);
            var holisticFace = new MpudNormalizedLandmark[HolisticTrackingSnapshot.FaceLandmarkCapacity];
            var holisticPose = new MpudNormalizedLandmark[HolisticTrackingSnapshot.PoseLandmarkCapacity];
            var holisticHand = new MpudNormalizedLandmark[HolisticTrackingSnapshot.HandLandmarkCapacity];
            Assert.AreEqual(1, holistic.CopyFaceTo(holisticFace));
            Assert.AreEqual(1, holistic.CopyPoseWorldTo(holisticPose));
            Assert.AreEqual(1, holistic.CopyRightHandWorldTo(holisticHand));
            Assert.AreEqual(0.3f, holisticFace[0].x, 1e-6f);
            holistic.ResetToEmpty();
            Assert.AreEqual(0, holistic.CopyFaceTo(holisticFace));
            Assert.AreEqual(0, holistic.CopyPoseWorldTo(holisticPose));
            Assert.AreEqual(0, holistic.CopyRightHandWorldTo(holisticHand));
            AssertZero(holisticFace);
            AssertZero(holisticPose);
            AssertZero(holisticHand);
        }

        [TestCase(typeof(HandFrameProvider), LandmarkTracker.Hand, false)]
        [TestCase(typeof(HandFrameProvider), LandmarkTracker.Hand, true)]
        [TestCase(typeof(FaceFrameProvider), LandmarkTracker.Face, false)]
        [TestCase(typeof(FaceFrameProvider), LandmarkTracker.Face, true)]
        [TestCase(typeof(PoseFrameProvider), LandmarkTracker.Pose, false)]
        [TestCase(typeof(PoseFrameProvider), LandmarkTracker.Pose, true)]
        [TestCase(typeof(HolisticFrameProvider), LandmarkTracker.Hand, false)]
        [TestCase(typeof(HolisticFrameProvider), LandmarkTracker.Hand, true)]
        public void Provider_PublishesBeforeSimulationAndKeepsSubmissionFrame(Type type, LandmarkTracker tracker, bool replaceWorld)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            using var original = new World("Original");
            using var replacement = new World("Replacement");
            var previous = World.DefaultGameObjectInjectionWorld;
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider), type);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            try
            {
                World.DefaultGameObjectInjectionWorld = original;
                Assert.IsTrue(owner.TryGetComponent(type, out var provider));
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                var frame = 1;
                camera.FrameIndex = () => frame;
                camera.ReadMetadata = () => (frame <= 2, 1, 1, false);
                camera.ReadPixels = pixels => pixels;
                var cameraUpdate = typeof(WebcamFrameProvider).GetMethod("Update", flags);
                void Invoke(string method) => type.GetMethod(method, flags | BindingFlags.Public).Invoke(provider, null);
                var service = CreateService(type, item =>
                {
                    if (item.Stamp.CaptureId == 1)
                    {
                        entered.Set();
                        release.Wait(WaitTimeoutMs);
                    }
                });
                ConfigureProvider(provider, camera, service);

                Invoke("Update");
                cameraUpdate.Invoke(camera, null);
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                Assert.AreEqual(1, camera.LatestCaptureId);
                Invoke("LateUpdate");
                frame++;
                cameraUpdate.Invoke(camera, null);
                Invoke("Update");
                Assert.AreEqual(2, camera.LatestCaptureId);
                var buffered = type == typeof(HolisticFrameProvider);
                var submitted = type.GetField("_submitCount", flags);
                Assert.AreEqual(buffered ? 2 : 1, submitted.GetValue(provider));
                release.Set();
                WaitForCompleted(service, buffered ? 2 : 1);
                Invoke("LateUpdate");
                Assert.AreEqual(2, submitted.GetValue(provider));
                WaitForCompleted(service, 2);

                frame++;
                Invoke("Update");
                var manager = original.EntityManager;
                var mapping = manager.CreateEntity(typeof(LandmarkOverlayMapping));
                manager.SetComponentData(mapping, new LandmarkOverlayMapping
                {
                    IsValid = 1,
                    UvScaleX = 1,
                    UvScaleY = 1,
                    Origin = new float3(0, 0, 5),
                    AxisX = new float3(2, 0, 0),
                    AxisY = new float3(0, 2, 0),
                    Forward = new float3(0, 0, -1),
                    CameraPosition = new float3(0, 0, 10),
                });
                var point = manager.CreateEntity(typeof(LandmarkPoint), typeof(LocalTransform), typeof(LandmarkDepthCorrection));
                manager.SetComponentData(point, new LandmarkPoint { Tracker = tracker });
                var group = original.GetOrCreateSystemManaged<SimulationSystemGroup>();
                group.AddSystemToUpdateList(original.GetOrCreateSystem<LandmarkRenderSystem>());
                group.AddSystemToUpdateList(original.GetOrCreateSystem<LandmarkFilterSystem>());
                group.SortSystems();
                group.Update();
                using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
                using var outputs = query.ToComponentDataArray<FilteredLandmarkStatus>(Allocator.Temp);
                var matched = false;
                foreach (var output in outputs)
                {
                    if (output.Tracker != tracker) continue;
                    Assert.AreEqual(1, output.CaptureId);
                    Assert.AreEqual(1, output.IsValid);
                    matched = true;
                }
                Assert.IsTrue(matched);
                Assert.Greater(manager.GetComponentData<LocalTransform>(point).Scale, 0f);

                // 두 번째 완료가 남은 상태에서 세대를 바꾼다.
                if (replaceWorld)
                    World.DefaultGameObjectInjectionWorld = replacement;
                else
                    Invoke("ResetTracker");
                frame++;
                Invoke("Update");
                Assert.AreEqual(TrackingResultStatus.Reset, service.GetType().GetProperty("LatestStatus").GetValue(service));
                group.Update();
                Assert.Zero(manager.GetComponentData<LocalTransform>(point).Scale);
                if (replaceWorld)
                {
                    var filter = replacement.GetOrCreateSystem<LandmarkFilterSystem>();
                    filter.Update(replacement.Unmanaged);
                    using var next = replacement.EntityManager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
                    using var statuses = next.ToComponentDataArray<FilteredLandmarkStatus>(Allocator.Temp);
                    foreach (var status in statuses) Assert.Zero(status.IsValid);
                }
            }
            finally
            {
                release.Set();
                UnityEngine.Object.DestroyImmediate(owner);
                World.DefaultGameObjectInjectionWorld = previous;
            }
        }

        [Test]
        public void HandLogs_ResumeWithCurrentStateAndKeepChangesAndInterval()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            using var world = new World("Hand logs");
            var previous = World.DefaultGameObjectInjectionWorld;
            var logging = MpudLog.Enabled;
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider), typeof(HandFrameProvider));
            var body = new ScriptedBody<MpudHandResult>();
            using var service = new HandTrackingService(body);
            try
            {
                World.DefaultGameObjectInjectionWorld = world;
                var system = world.GetOrCreateSystem<HandTrackingReadValidationSystem>();
                var manager = world.EntityManager;
                var entity = HandTrackingSingletonUtil.GetOrCreateSingleton(manager);
                Assert.IsTrue(owner.TryGetComponent<HandFrameProvider>(out var provider));
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                ConfigureProvider(provider, camera, service);
                camera.ReadPixels = pixels => pixels;
                typeof(HandFrameProvider).GetField("_logIntervalFrames", flags).SetValue(provider, 4);
                var update = typeof(HandFrameProvider).GetMethod("Update", flags);
                void Publish(int frame, int hands = 1, int side = 1, int points = 21)
                {
                    body.Add(HandResult(frame, hands, points, 0.25f, side));
                    camera.RecordCapture(1, 1, false);
                    update.Invoke(provider, null);
                    WaitForCompleted(service, 1);
                    update.Invoke(provider, null);
                    system.Update(world.Unmanaged);
                    LogAssert.NoUnexpectedReceived();
                }

                void ExpectSummary(int frame) => LogAssert.Expect(LogType.Log,
                    new System.Text.RegularExpressions.Regex($@"^\[MPUD\] Frame #{frame} \| .*ts={frame}$"));
                void ExpectState(int frame) => LogAssert.Expect(LogType.Log,
                    new System.Text.RegularExpressions.Regex($@"^\[MPUD ECS\] Frame #{frame} \| .*ts={frame}$"));

                MpudLog.Enabled = false;
                Publish(1);
                Assert.IsTrue(manager.GetComponentData<HandTrackingStatus>(entity).IsValid);

                MpudLog.Enabled = true;
                ExpectSummary(2);
                ExpectState(2);
                Publish(2);
                Publish(3);
                LogAssert.Expect(LogType.Log, "[MPUD] Submit #4, ts=3");
                ExpectSummary(4);
                Publish(4);
                ExpectSummary(5);
                ExpectState(5);
                Publish(5, side: 0);
                ExpectState(6);
                Publish(6, 2, 0);
                ExpectSummary(7);
                ExpectState(7);
                Publish(7, 2, 0, 20);

                MpudLog.Enabled = false;
                Publish(8, 2, 0, 20);
                MpudLog.Enabled = true;
                ExpectState(8);
                system.Update(world.Unmanaged);
                system.Update(world.Unmanaged);
                ExpectSummary(9);
                Publish(9, 2, 0, 20);
                ExpectSummary(10);
                ExpectState(10);
                Publish(10, 0, -1, 0);

                MpudLog.Enabled = false;
                update.Invoke(provider, null);
                MpudLog.Enabled = true;
                ExpectSummary(11);
                Publish(11, 0, -1, 0);

                MpudLog.Enabled = false;
                TrackingWriterOwnershipUtil.Release(manager, entity, EntityId.ToULong(provider.GetEntityId()));
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, entity, 7UL));
                LogAssert.Expect(LogType.Warning, "[MPUD] Hand 싱글턴이 다른 프로바이더 소유라 기록을 건너뛴다.");
                Publish(12);
                Assert.AreEqual(11, manager.GetComponentData<HandTrackingStatus>(entity).FrameCount);
            }
            finally
            {
                MpudLog.Enabled = logging;
                World.DefaultGameObjectInjectionWorld = previous;
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void HandLogs_DisabledStillReportsMissingBufferAndDuplicateSingleton()
        {
            using var world = new World("Hand validation");
            var logging = MpudLog.Enabled;
            try
            {
                MpudLog.Enabled = false;
                var system = world.GetOrCreateSystem<HandTrackingReadValidationSystem>();
                world.EntityManager.CreateEntity(typeof(HandTrackingStatus));
                LogAssert.Expect(LogType.Error, "[MPUD ECS] HandTrackingReadValidationSystem could not find LandmarkElement buffer.");
                system.Update(world.Unmanaged);
                world.EntityManager.CreateEntity(typeof(HandTrackingStatus));
                LogAssert.Expect(LogType.Error, "[MPUD ECS] HandTrackingReadValidationSystem found multiple HandTrackingStatus entities.");
                system.Update(world.Unmanaged);
            }
            finally
            {
                MpudLog.Enabled = logging;
            }
        }

        private static void ConfigureProvider(Component provider, WebcamFrameProvider camera, IDisposable service)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = provider.GetType();
            void Set(string field, object value) => type.GetField(field, flags).SetValue(provider, value);
            Set("_service", service);
            Set("_webcamSource", camera);
            foreach (var field in type.GetFields(flags))
            {
                if (field.FieldType == typeof(MpudNormalizedLandmark[]))
                    field.SetValue(provider, new MpudNormalizedLandmark[MpudFaceResult.LandmarksPerFace]);
            }
            if (type == typeof(FaceFrameProvider))
                Set("_blendshapeCopyBuffer", new float[MpudFaceResult.BlendshapesPerFace]);
        }

        [TestCase(TrackingResultStatus.Success, true, false)]
        [TestCase(TrackingResultStatus.Success, false, true)]
        [TestCase(TrackingResultStatus.Success, false, false, 0)]
        [TestCase(TrackingResultStatus.Success, false, false, 1)]
        [TestCase(TrackingResultStatus.Success, false, false, 0, 1)]
        [TestCase(TrackingResultStatus.NoDetection, false, false)]
        [TestCase(TrackingResultStatus.Error, false, false)]
        [TestCase(TrackingResultStatus.Stale, false, false)]
        [TestCase(TrackingResultStatus.Reset, false, false)]
        [TestCase(TrackingResultStatus.Waiting, true, true, 0, 1)]
        public void HolisticProvider_PublishesPerPartAfterFullDetection(
            TrackingResultStatus next, bool hasFace, bool hasPose, params int[] sides)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            const int handSize = MpudHolisticResult.HandLandmarks;
            using var world = new World("Holistic publication");
            var previous = World.DefaultGameObjectInjectionWorld;
            var type = typeof(HolisticFrameProvider);
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider), type);
            var body = new ScriptedBody<MpudHolisticResult>();
            using var service = new HolisticTrackingService(body);
            try
            {
                World.DefaultGameObjectInjectionWorld = world;
                Assert.IsTrue(owner.TryGetComponent<HolisticFrameProvider>(out var provider));
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                ConfigureProvider(provider, camera, service);
                type.GetField("_publishContinuity", flags).SetValue(provider, true);
                var update = type.GetMethod("Update", flags);
                camera.BumpCaptureEpoch();
                camera.ReadPixels = pixels => pixels;
                HolisticResult(1_000_000, out var result, handSize);
                result.faceLandmarkCount = MpudHolisticResult.FaceLandmarks;
                result.poseLandmarkCount = MpudHolisticResult.PoseLandmarks;

                void Publish(string error = null)
                {
                    body.Add(result, error == null, error);
                    camera.RecordCapture(1, 1, false);
                    Assert.IsTrue(service.TrySubmitLatest(camera));
                    WaitForCompleted(service, 1);
                    update.Invoke(provider, null);
                }

                Publish();
                var manager = world.EntityManager;
                var face = FaceTrackingSingletonUtil.GetOrCreateSingleton(manager);
                var pose = PoseTrackingSingletonUtil.GetOrCreateSingleton(manager);
                var hand = HandTrackingSingletonUtil.GetOrCreateSingleton(manager);
                DynamicBuffer<LandmarkContinuityElement> Tokens(Entity entity) =>
                    manager.GetBuffer<LandmarkContinuityElement>(entity, true);
                Assert.AreEqual(MpudHolisticResult.FaceLandmarks, manager.GetBuffer<FaceLandmarkElement>(face).Length);
                Assert.AreEqual(MpudHolisticResult.PoseLandmarks, manager.GetBuffer<PoseWorldLandmarkElement>(pose).Length);
                Assert.AreEqual(2 * handSize, manager.GetBuffer<HandWorldLandmarkElement>(hand).Length);
                Assert.AreEqual((1, 1, 2), (Tokens(face).Length, Tokens(pose).Length, Tokens(hand).Length));

                switch (next)
                {
                    case TrackingResultStatus.Waiting:
                        // 같은 결과를 다시 쓰면 같은 시각에 새 토큰이 생긴다.
                        var before = (Tokens(face)[0].Token, Tokens(pose)[0].Token, Tokens(hand)[0].Token);
                        update.Invoke(provider, null);
                        Assert.AreEqual(before, (Tokens(face)[0].Token, Tokens(pose)[0].Token, Tokens(hand)[0].Token));
                        break;
                    case TrackingResultStatus.Reset:
                        provider.ResetTracker();
                        break;
                    case TrackingResultStatus.Error:
                        LogAssert.Expect(LogType.Error, "[MPUD] holistic failure");
                        Publish("holistic failure");
                        break;
                    case TrackingResultStatus.Stale:
                        Publish();
                        break;
                    default:
                        result.timestampUs += 33_333;
                        result.faceLandmarkCount = hasFace ? MpudHolisticResult.FaceLandmarks : 0;
                        result.poseLandmarkCount = hasPose ? MpudHolisticResult.PoseLandmarks : 0;
                        result.leftHandLandmarkCount = Array.IndexOf(sides, 0) >= 0 ? handSize : 0;
                        result.rightHandLandmarkCount = Array.IndexOf(sides, 1) >= 0 ? handSize : 0;
                        Publish();
                        break;
                }

                var overall = next == TrackingResultStatus.Waiting ? TrackingResultStatus.Success : next;
                Assert.AreEqual(overall, service.LatestStatus);
                var missing = overall == TrackingResultStatus.Success ? TrackingResultStatus.NoDetection : overall;
                var stamp = camera.LatestStamp;
                var capture = service.LatestMetadata.HasResult
                    ? (result.timestampUs, next == TrackingResultStatus.Waiting ? 1L : 2L, stamp.CaptureId, stamp.CaptureTimestampUs, stamp.CaptureEpoch)
                    : default;

                var f = manager.GetComponentData<FaceTrackingStatus>(face);
                Assert.AreEqual(hasFace ? TrackingResultStatus.Success : missing, f.ResultStatus);
                Assert.AreEqual((hasFace, hasFace ? 1 : 0, hasFace ? MpudHolisticResult.FaceLandmarks : 0),
                    (f.IsValid, f.FaceCount, f.LandmarkCount));
                Assert.AreEqual(capture, (f.TimestampUs, f.FrameCount, f.CaptureId, f.CaptureTimestampUs, f.CaptureEpoch));
                var facePoints = manager.GetBuffer<FaceLandmarkElement>(face, true);
                Assert.AreEqual(f.LandmarkCount, facePoints.Length);
                Assert.Zero(manager.GetBuffer<FaceBlendshapeElement>(face, true).Length);
                Assert.AreEqual(f.FaceCount, Tokens(face).Length);
                if (hasFace) Assert.AreEqual(0.3f, facePoints[0].X);

                var p = manager.GetComponentData<PoseTrackingStatus>(pose);
                Assert.AreEqual(hasPose ? TrackingResultStatus.Success : missing, p.ResultStatus);
                Assert.AreEqual((hasPose, hasPose ? 1 : 0, hasPose ? MpudHolisticResult.PoseLandmarks : 0),
                    (p.IsValid, p.PoseCount, p.LandmarkCount));
                Assert.AreEqual(capture, (p.TimestampUs, p.FrameCount, p.CaptureId, p.CaptureTimestampUs, p.CaptureEpoch));
                var posePoints = manager.GetBuffer<PoseLandmarkElement>(pose, true);
                var poseWorld = manager.GetBuffer<PoseWorldLandmarkElement>(pose, true);
                Assert.AreEqual(p.LandmarkCount, posePoints.Length);
                Assert.AreEqual(p.LandmarkCount, poseWorld.Length);
                Assert.AreEqual(p.PoseCount, Tokens(pose).Length);
                if (hasPose) Assert.AreEqual((0.4f, 0.7f), (posePoints[0].X, poseWorld[0].X));

                var h = manager.GetComponentData<HandTrackingStatus>(hand);
                var hasHands = sides.Length > 0;
                Assert.AreEqual(hasHands ? TrackingResultStatus.Success : missing, h.ResultStatus);
                Assert.AreEqual((hasHands, sides.Length, hasHands ? handSize : 0),
                    (h.IsValid, h.HandCount, h.LandmarkCount));
                Assert.AreEqual(capture, (h.TimestampUs, h.FrameCount, h.CaptureId, h.CaptureTimestampUs, h.CaptureEpoch));
                Assert.AreEqual(hasHands ? sides[0] : -1, h.Handedness);
                Assert.AreEqual(sides.Length, h.HandednessList.Length);
                Assert.AreEqual(sides.Length, h.ScoreList.Length);
                Assert.Zero(h.Score);
                Assert.AreEqual(sides.Length, Tokens(hand).Length);
                var points = manager.GetBuffer<LandmarkElement>(hand, true);
                var model = manager.GetBuffer<HandWorldLandmarkElement>(hand, true);
                Assert.AreEqual(sides.Length * handSize, points.Length);
                Assert.AreEqual(points.Length, model.Length);
                for (var slot = 0; slot < sides.Length; slot++)
                {
                    Assert.AreEqual(sides[slot], h.HandednessList[slot]);
                    Assert.Zero(h.ScoreList[slot]);
                    var start = slot * handSize;
                    Assert.AreEqual(sides[slot] == 0 ? 0.5f : 0.6f, points[start].X);
                    Assert.AreEqual(sides[slot] == 0 ? 0.8f : 0.9f, model[start].X);
                    for (var i = start; i < start + handSize; i++)
                    {
                        Assert.AreEqual(slot, points[i].HandIndex);
                        Assert.AreEqual(slot, model[i].HandIndex);
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
                World.DefaultGameObjectInjectionWorld = previous;
            }
        }

        private static IDisposable CreateService(Type type, Action<TrackerWorkItem> invoke)
        {
            if (type == typeof(HandFrameProvider))
                return new HandTrackingService(new ResultBody<MpudHandResult>(invoke,
                    (long timestamp, out MpudHandResult result) => result = HandResult(timestamp, 1, 21, 0.2f)));
            if (type == typeof(FaceFrameProvider))
                return new FaceTrackingService(new ResultBody<MpudFaceResult>(invoke,
                    (long timestamp, out MpudFaceResult result) => FaceResult(timestamp, out result, MpudFaceResult.LandmarksPerFace)));
            if (type == typeof(PoseFrameProvider))
                return new PoseTrackingService(new ResultBody<MpudPoseResult>(invoke,
                    (long timestamp, out MpudPoseResult result) => PoseResult(timestamp, out result, MpudPoseResult.LandmarksPerPose)));
            return new HolisticTrackingService(new ResultBody<MpudHolisticResult>(invoke,
                (long timestamp, out MpudHolisticResult result) => HolisticResult(timestamp, out result, MpudHolisticResult.HandLandmarks)));
        }

        private sealed class ResultBody<T> : ITrackerWorkerBody<T> where T : unmanaged
        {
            public delegate void FillResult(long timestamp, out T result);
            private readonly Action<TrackerWorkItem> _invoke;
            private readonly FillResult _fill;

            public ResultBody(Action<TrackerWorkItem> invoke, FillResult fill)
            {
                _invoke = invoke;
                _fill = fill;
            }

            public bool Invoke(in TrackerWorkItem item, out T completed, out string error)
            {
                _invoke(item);
                _fill(item.SubmitTimestampUs, out completed);
                error = null;
                return true;
            }

            public void Create() { }
            public void ResetBody() { }
            public void Destroy() { }
        }

        private static void WaitForCompleted(object service, int expected)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var worker = service.GetType().GetField("_worker", flags).GetValue(service);
            var gate = worker.GetType().GetField("_gate", flags).GetValue(worker);
            var count = worker.GetType().GetField("_count", flags);
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                lock (gate)
                    return (int)count.GetValue(worker) == expected;
            }, WaitTimeoutMs));
        }

        [Test]
        public void Holistic_Backlog_ReturnsToPreviousFrameWithoutDroppingCompletedResults()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var body = new HolisticBody();
            body.OnInvoke = item =>
            {
                if (item.Stamp.CaptureId != 2)
                    return;
                entered.Set();
                release.Wait();
            };
            using var service = new HolisticTrackingService(body);
            var pixels = new Color32[1];
            bool Submit(int frame) => service.TrySubmit(pixels, 1, 1, false, new CaptureStamp(frame, frame * 33333L, 7));

            void Poll(int expected)
            {
                Assert.AreEqual(TrackingResultStatus.Success, service.Poll());
                Assert.AreEqual(expected, service.LatestCaptureId);
            }

            Assert.IsTrue(Submit(1));
            WaitForCompleted(service, 1);
            Poll(1);
            try
            {
                Assert.IsTrue(Submit(2));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
                Assert.IsTrue(Submit(3));
            }
            finally
            {
                release.Set();
            }

            WaitForCompleted(service, 2);
            Poll(2);
            Assert.IsFalse(Submit(4));
            Poll(3);
            for (int frame = 5; frame <= 9; frame++)
            {
                Assert.IsTrue(Submit(frame));
                WaitForCompleted(service, 1);
                Poll(frame);
            }
            Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
        }

        [Test]
        public void Holistic_CompletionBetweenPollAndSubmit_RejectsOnlyUntilNextPoll()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var body = new HolisticBody();
            body.OnInvoke = _ =>
            {
                entered.Set();
                release.Wait();
            };
            using var service = new HolisticTrackingService(body);
            var pixels = new Color32[1];
            bool Submit(int id) => service.TrySubmit(pixels, 1, 1, false, new CaptureStamp(id, id * 33333L, 7));

            try
            {
                Assert.IsTrue(Submit(1));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
            }
            finally
            {
                release.Set();
            }

            WaitForCompleted(service, 1);
            Assert.IsFalse(Submit(2));
            Assert.AreEqual(TrackingResultStatus.Success, service.Poll());
            Assert.AreEqual(1, service.LatestCaptureId);
            Assert.IsTrue(Submit(3));
            WaitForCompleted(service, 1);
            Assert.AreEqual(TrackingResultStatus.Success, service.Poll());
            Assert.AreEqual(3, service.LatestCaptureId);
        }

        [Test]
        public void Holistic_LatePoll_AcceptsNextCaptureAndKeepsPixelsAndResultsInOrder()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var second = new ManualResetEventSlim();
            var body = new HolisticBody();
            var observed = new List<byte>();
            body.OnInvoke = item =>
            {
                if (item.Stamp.CaptureId == 110)
                {
                    entered.Set();
                    release.Wait();
                }

                observed.Add(item.Pixels[0].r);
                if (item.Stamp.CaptureId == 111)
                    second.Set();
            };

            using var service = new HolisticTrackingService(body);
            var pixels = new Color32[1];
            bool Submit(byte id)
            {
                pixels[0].r = id;
                return service.TrySubmit(pixels, 1, 1, false, new CaptureStamp(id, id * 1000L, 7));
            }

            void TakeCapture(int id)
            {
                Assert.IsTrue(SpinWait.SpinUntil(() => service.Poll() != TrackingResultStatus.Waiting, WaitTimeoutMs));
                Assert.AreEqual(TrackingResultStatus.Success, service.LatestStatus);
                Assert.AreEqual(id, service.LatestCaptureId);
                Assert.AreEqual(7, service.LatestCaptureEpoch);
                Assert.AreEqual(id * 1000L, service.LatestCaptureTimestampUs);
            }

            try
            {
                Assert.IsTrue(Submit(110));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                Assert.IsFalse(Submit(110));
                Assert.IsTrue(Submit(111));
                Assert.IsFalse(Submit(112));
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
            }
            finally
            {
                release.Set();
            }

            // 메인에서 첫 결과를 회수하지 않아도 직렬 워커가 다음 입력을 처리한다.
            Assert.IsTrue(second.Wait(WaitTimeoutMs));
            WaitForCompleted(service, 2);
            Assert.IsFalse(Submit(112));
            TakeCapture(110);
            Assert.IsFalse(Submit(112));
            TakeCapture(111);
            Assert.IsTrue(Submit(112));
            TakeCapture(112);
            CollectionAssert.AreEqual(new byte[] { 110, 111, 112 }, observed);
            Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
        }

        [Test]
        public void Holistic_LateRetry_PreservesThreeCompletedResultsInSubmissionOrder()
        {
            using var first = new ManualResetEventSlim();
            using var second = new ManualResetEventSlim();
            using var releaseFirst = new ManualResetEventSlim();
            using var releaseSecond = new ManualResetEventSlim();
            var body = new HolisticBody();
            body.OnInvoke = item =>
            {
                if (item.Stamp.CaptureId == 1)
                {
                    first.Set();
                    releaseFirst.Wait();
                }
                else if (item.Stamp.CaptureId == 2)
                {
                    second.Set();
                    releaseSecond.Wait();
                }
            };

            using var service = new HolisticTrackingService(body);
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider));
            try
            {
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                camera.ReadPixels = pixels => pixels;
                camera.RecordCapture(1, 1, false);
                Assert.IsTrue(service.TrySubmitLatest(camera));
                Assert.IsTrue(first.Wait(WaitTimeoutMs));
                camera.RecordCapture(1, 1, false);
                Assert.IsTrue(service.TrySubmitLatest(camera));
                camera.RecordCapture(1, 1, false);
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
                Assert.IsFalse(service.TrySubmitLatest(camera));

                releaseFirst.Set();
                Assert.IsTrue(second.Wait(WaitTimeoutMs));
                // 새 워커의 첫 완료는 비교 기준만 설정하므로 대기 시간과 무관하게 사전 접수가 가능하다.
                WaitForCompleted(service, 1);
                Assert.IsTrue(service.TrySubmitLatest(camera, lateRetry: true));
                releaseSecond.Set();

                WaitForCompleted(service, 3);
                for (var id = 1; id <= 3; id++)
                {
                    Assert.AreEqual(TrackingResultStatus.Success, service.Poll(), service.LatestError);
                    Assert.AreEqual(id, service.LatestCaptureId);
                    Assert.IsNull(service.LatestError);
                }
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
            }
            finally
            {
                releaseFirst.Set();
                releaseSecond.Set();
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Holistic_FinalRejection_DoesNotReopenAcceptedCaptures(bool lateRetry)
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var stamps = new List<CaptureStamp>();
            var invoked = new List<long>();
            var inputs = new List<Color32[]>();
            var published = new List<long>();
            var body = new HolisticBody();
            body.OnInvoke = item =>
            {
                if (item.Stamp.CaptureId == 2)
                {
                    entered.Set();
                    release.Wait();
                }

                // B를 복사한 뒤에 읽어 실행 중인 입력이 덮이지 않았는지도 확인한다.
                invoked.Add(item.Pixels[0].r);
                inputs.Add(item.Pixels);
            };

            using var service = new HolisticTrackingService(body);
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider));
            try
            {
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                camera.ReadPixels = pixels =>
                {
                    pixels[0].r = (byte)camera.LatestCaptureId;
                    return pixels;
                };

                void Capture()
                {
                    camera.RecordCapture(1, 1, false);
                    stamps.Add(camera.LatestStamp);
                }

                void Drain(int count)
                {
                    WaitForCompleted(service, count);
                    for (; count > 0; count--)
                    {
                        Assert.AreEqual(TrackingResultStatus.Success, service.Poll(), service.LatestError);
                        var id = service.LatestCaptureId;
                        Assert.AreEqual(stamps[(int)id - 1],
                            new CaptureStamp(id, service.LatestCaptureTimestampUs, service.LatestCaptureEpoch));
                        published.Add(id);
                    }
                }

                bool Replay(int id)
                {
                    var pixels = new[] { new Color32((byte)id, 0, 0, 0) };
                    if (!service.TrySubmit(pixels, 1, 1, false, stamps[id - 1]))
                        return false;
                    Drain(1);
                    return true;
                }

                Capture();
                Assert.IsTrue(service.TrySubmitLatest(camera));
                // 일반 제출은 남은 완료가 1건, LateUpdate 재시도는 2건일 때 거절된다.
                var completed = lateRetry ? 2 : 1;
                if (lateRetry)
                    WaitForCompleted(service, 1);
                else
                    Drain(1);
                Capture();
                Assert.IsTrue(service.TrySubmitLatest(camera, lateRetry));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));

                Capture();
                Assert.IsFalse(CompleteBeforeFinalSubmit(
                    service, camera, () => service.TrySubmitLatest(camera, lateRetry), release, completed));
                Drain(completed);

                // 오래된 순서로 넣어야 기록이 지워졌을 때 두 캡처의 재접수가 모두 드러난다.
                var older = Replay(1);
                var accepted = Replay(2);
                Assert.IsTrue(service.TrySubmitLatest(camera, lateRetry), "rejected capture must be retryable");
                Drain(1);
                Capture();
                Assert.IsTrue(service.TrySubmitLatest(camera, lateRetry), "newer capture must be accepted");
                Drain(1);
                Assert.AreEqual(
                    (false, false, "1,2,3,4", "1,2,3,4"),
                    (older, accepted, string.Join(",", invoked), string.Join(",", published)),
                    "(older reaccepted, accepted reaccepted, invoked, published)");
                Assert.AreEqual(TrackingResultStatus.Waiting, service.Poll());
                for (var i = 1; i < inputs.Count; i++)
                    Assert.AreNotSame(inputs[i - 1], inputs[i]);

                camera.BumpCaptureEpoch();
                stamps[3] = camera.LatestStamp;
                Assert.IsTrue(service.TrySubmitLatest(camera, lateRetry), "new epoch must reopen");
                Drain(1);
                Assert.IsFalse(Replay(1));
                service.ResetTracker();
                Assert.IsTrue(SpinWait.SpinUntil(() => Replay(1), WaitTimeoutMs), "explicit reset must reopen");
            }
            finally
            {
                release.Set();
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        /// <summary>
        /// submit의 사전 확인과 최종 접수 사이에 실행 중인 입력을 완료시킨다.
        /// lock은 진입할 때마다 _gate를 읽으므로, 사전 확인에서 멈춘 동안 잠금을 바꾸면
        /// 제품 코드에 훅을 두지 않고 최종 접수 직전에 다시 멈출 수 있다.
        /// </summary>
        private static bool CompleteBeforeFinalSubmit(
            HolisticTrackingService service, WebcamFrameProvider camera, Func<bool> submit, ManualResetEventSlim release, int completed)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var worker = typeof(HolisticTrackingService).GetField("_worker", flags).GetValue(service);
            var gateField = worker.GetType().GetField("_gate", flags);
            var workerGate = gateField.GetValue(worker);
            var finalGate = new object();
            var clock = typeof(HolisticTrackingService).GetField("_timestampGenerator", flags).GetValue(service);
            var lastTimestamp = clock.GetType().GetField("_lastTimestampUs", flags);
            var previousTimestamp = (long)lastTimestamp.GetValue(clock);
            var submitter = Thread.CurrentThread;
            bool IsBlocked() => (submitter.ThreadState & ThreadState.WaitSleepJoin) != 0;

            using var reading = new ManualResetEventSlim();
            using var locked = new ManualResetEventSlim();
            var resumed = 0;
            var readPixels = camera.ReadPixels;
            // 픽셀 읽기는 TrySubmitLatest의 첫 확인 뒤, TrySubmit의 사전 확인 앞에 있다.
            camera.ReadPixels = pixels =>
            {
                reading.Set();
                locked.Wait(WaitTimeoutMs);
                Volatile.Write(ref resumed, 1);
                return readPixels(pixels);
            };
            var control = Task.Run(() =>
            {
                Assert.IsTrue(reading.Wait(WaitTimeoutMs), "submit did not read pixels");
                lock (finalGate)
                {
                    try
                    {
                        lock (workerGate)
                        {
                            locked.Set();
                            Assert.IsTrue(SpinWait.SpinUntil(
                                () => Volatile.Read(ref resumed) == 1 && IsBlocked(), WaitTimeoutMs), "precheck not reached");
                            gateField.SetValue(worker, finalGate);
                        }

                        // 제출 시각은 사전 확인을 통과한 뒤에만 발급되므로 이후 대기는 최종 접수뿐이다.
                        Assert.IsTrue(SpinWait.SpinUntil(
                            () => (long)lastTimestamp.GetValue(clock) != previousTimestamp && IsBlocked(), WaitTimeoutMs),
                            "final submit not reached");
                    }
                    finally
                    {
                        gateField.SetValue(worker, workerGate);
                    }

                    release.Set();
                    WaitForCompleted(service, completed);
                }
            });

            try
            {
                return submit();
            }
            finally
            {
                camera.ReadPixels = readPixels;
                control.GetAwaiter().GetResult();
            }
        }

        [Test]
        public void Holistic_WorldReplacementDiscardsBothInputsAndDisableClosesService()
        {
            using var original = new Unity.Entities.World("Original");
            using var replacement = new Unity.Entities.World("Replacement");
            var previous = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            var owner = new GameObject("Synthetic", typeof(WebcamFrameProvider), typeof(HolisticFrameProvider));
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var body = new HolisticBody();
            var invoked = new List<long>();
            body.OnInvoke = item =>
            {
                entered.Set();
                release.Wait();
                invoked.Add(item.Stamp.CaptureId);
            };
            using var service = new HolisticTrackingService(body);
            try
            {
                Assert.IsTrue(owner.TryGetComponent<HolisticFrameProvider>(out var provider));
                Assert.IsTrue(owner.TryGetComponent<WebcamFrameProvider>(out var camera));
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var type = typeof(HolisticFrameProvider);
                type.GetField("_service", flags).SetValue(provider, service);
                type.GetField("_webcamSource", flags).SetValue(provider, camera);
                type.GetField("_ecsWorld", flags).SetValue(provider, original);
                var pixels = new Color32[1];
                bool Submit(long id) => service.TrySubmit(pixels, 1, 1, false, new CaptureStamp(id, id * 1000L, 1));
                Assert.IsTrue(Submit(1));
                Assert.IsTrue(entered.Wait(WaitTimeoutMs));
                Assert.IsTrue(Submit(2));
                Unity.Entities.World.DefaultGameObjectInjectionWorld = replacement;
                type.GetMethod("Update", flags).Invoke(provider, null);
                Assert.AreEqual(TrackingResultStatus.Reset, service.LatestStatus);
                release.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => Submit(3), WaitTimeoutMs));
                Assert.IsTrue(SpinWait.SpinUntil(() => service.Poll() != TrackingResultStatus.Waiting, WaitTimeoutMs));
                Assert.AreEqual(3, service.LatestCaptureId);
                CollectionAssert.AreEqual(new long[] { 1, 3 }, invoked);
                type.GetMethod("OnDisable", flags).Invoke(provider, null);
                Assert.AreEqual(TrackingResultStatus.Disposed, service.Poll());
            }
            finally
            {
                release.Set();
                Unity.Entities.World.DefaultGameObjectInjectionWorld = previous;
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        private static TrackingResultStatus Take(HandTrackingService service)
        {
            var status = TrackingResultStatus.Waiting;
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                status = service.Poll();
                return status != TrackingResultStatus.Waiting;
            }, WaitTimeoutMs), "tracker completion was not delivered");
            return status;
        }

        private static void AssertZero(MpudNormalizedLandmark[] values)
        {
            foreach (var value in values)
            {
                Assert.AreEqual(0f, value.x, 1e-6f);
                Assert.AreEqual(0f, value.y, 1e-6f);
                Assert.AreEqual(0f, value.z, 1e-6f);
                Assert.AreEqual(0f, value.visibility, 1e-6f);
                Assert.AreEqual(0f, value.presence, 1e-6f);
            }
        }

        private static void AssertZero(float[] values)
        {
            foreach (var value in values)
            {
                Assert.AreEqual(0f, value, 1e-6f);
            }
        }

        private static MpudHandResult HandResult(long timestampUs, int handCount, int landmarkCount, float x, int handedness = 1)
        {
            var result = default(MpudHandResult);
            Fill(ref result, pointer =>
            {
                WriteInt32(pointer, typeof(MpudHandResult), "handCount", handCount);
                WriteInt64(pointer, typeof(MpudHandResult), "timestampUs", timestampUs);
                var data = Offset(typeof(MpudHandResult), "handData");
                Marshal.WriteInt32(pointer, data, landmarkCount);
                Marshal.WriteInt32(pointer, data + 4, handedness);
                if (handCount == 2)
                {
                    var second = data + (MpudHandResult.ExpectedSize - data) / MpudHandResult.MaxHands;
                    Marshal.WriteInt32(pointer, second, landmarkCount);
                    Marshal.WriteInt32(pointer, second + 4, 1 - handedness);
                }
                WriteFloat(pointer, data + 8, 0.9f);
                if (landmarkCount > 0)
                {
                    WriteLandmark(pointer, data + 12, x);
                    WriteLandmark(pointer, data + 12 + 21 * 5 * sizeof(float), x + 1f);
                }
            });
            return result;
        }

        private static void FaceResult(long timestampUs, out MpudFaceResult result, int count = 1)
        {
            result = default;
            Fill(ref result, pointer =>
            {
                WriteInt32(pointer, typeof(MpudFaceResult), "faceCount", 1);
                WriteInt64(pointer, typeof(MpudFaceResult), "timestampUs", timestampUs);
                var data = Offset(typeof(MpudFaceResult), "faceData");
                Marshal.WriteInt32(pointer, data, count);
                WriteLandmark(pointer, data + 4, 0.1f);
                var blendshapeCount = data + 4 + 478 * 5 * sizeof(float);
                Marshal.WriteInt32(pointer, blendshapeCount, 1);
                WriteFloat(pointer, blendshapeCount + 4, 0.75f);
            });
        }

        private static void PoseResult(long timestampUs, out MpudPoseResult result, int count = 1)
        {
            result = default;
            Fill(ref result, pointer =>
            {
                WriteInt32(pointer, typeof(MpudPoseResult), "poseCount", 1);
                WriteInt64(pointer, typeof(MpudPoseResult), "timestampUs", timestampUs);
                var data = Offset(typeof(MpudPoseResult), "poseData");
                Marshal.WriteInt32(pointer, data, count);
                WriteLandmark(pointer, data + 4, 0.2f);
                WriteLandmark(pointer, data + 4 + 33 * 5 * sizeof(float), 0.4f);
            });
        }

        private static void HolisticResult(long timestampUs, out MpudHolisticResult result, int handCount = 1)
        {
            result = default;
            Fill(ref result, pointer =>
            {
                WriteInt32(pointer, typeof(MpudHolisticResult), "faceLandmarkCount", 1);
                WriteInt32(pointer, typeof(MpudHolisticResult), "poseLandmarkCount", 1);
                WriteInt32(pointer, typeof(MpudHolisticResult), "leftHandLandmarkCount", handCount);
                WriteInt32(pointer, typeof(MpudHolisticResult), "rightHandLandmarkCount", handCount);
                WriteInt64(pointer, typeof(MpudHolisticResult), "timestampUs", timestampUs);
                var data = Offset(typeof(MpudHolisticResult), "landmarkData");
                WriteLandmark(pointer, data, 0.3f);
                var pose = data + 478 * 5 * sizeof(float);
                WriteLandmark(pointer, pose, 0.4f);
                var left = pose + 33 * 5 * sizeof(float);
                var right = left + 21 * 5 * sizeof(float);
                // 양손의 영역을 분리해 각 슬롯에 연속성 토큰이 생기게 한다.
                for (var i = 0; i < handCount; i++)
                {
                    var offset = i * 5 * sizeof(float);
                    WriteLandmark(pointer, left + offset, 0.5f + i * 0.002f);
                    WriteLandmark(pointer, right + offset, 0.6f + i * 0.002f);
                }
                var poseWorld = right + 21 * 5 * sizeof(float);
                WriteLandmark(pointer, poseWorld, 0.7f);
                var leftWorld = poseWorld + 33 * 5 * sizeof(float);
                WriteLandmark(pointer, leftWorld, 0.8f);
                var rightWorld = leftWorld + 21 * 5 * sizeof(float);
                WriteLandmark(pointer, rightWorld, 0.9f);
            });
        }

        private static unsafe void Fill<T>(ref T value, Action<IntPtr> write) where T : unmanaged
        {
            // 큰 native 결과를 값 인자로 복사하지 않고 원래 저장소를 채운다.
            fixed (T* pointer = &value)
            {
                write((IntPtr)pointer);
            }
        }

        private static int Offset(Type type, string field)
        {
            return Marshal.OffsetOf(type, field).ToInt32();
        }

        private static void WriteInt32(IntPtr pointer, Type type, string field, int value)
        {
            Marshal.WriteInt32(pointer, Offset(type, field), value);
        }

        private static void WriteInt64(IntPtr pointer, Type type, string field, long value)
        {
            Marshal.WriteInt64(pointer, Offset(type, field), value);
        }

        private static void WriteFloat(IntPtr pointer, int offset, float value)
        {
            Marshal.Copy(new[] { value }, 0, IntPtr.Add(pointer, offset), 1);
        }

        private static void WriteLandmark(IntPtr pointer, int offset, float x)
        {
            WriteFloat(pointer, offset, x);
            WriteFloat(pointer, offset + 4, x + 0.01f);
            WriteFloat(pointer, offset + 8, x + 0.02f);
            WriteFloat(pointer, offset + 12, 1f);
            WriteFloat(pointer, offset + 16, 1f);
        }

        private sealed class HolisticBody : ITrackerWorkerBody<MpudHolisticResult>
        {
            public Action<TrackerWorkItem> OnInvoke;

            public bool Invoke(in TrackerWorkItem item, out MpudHolisticResult completed, out string error)
            {
                OnInvoke(item);
                HolisticResult(item.SubmitTimestampUs, out completed);
                error = null;
                return true;
            }

            public void Create() { }
            public void ResetBody() { }
            public void Destroy() { }
        }

        private sealed class ScriptedBody<T> : ITrackerWorkerBody<T> where T : unmanaged
        {
            private readonly Queue<Plan> _plans = new();
            public Action<TrackerWorkItem> OnInvoke;

            // Mono의 값 인자 복사 한도를 넘는 Holistic 결과는 큐에 넣을 때도 참조로 전달한다.
            public void Add(in T result, bool ok = true, string error = null)
            {
                _plans.Enqueue(new Plan { Result = result, Ok = ok, Error = error });
            }

            public void Create()
            {
            }

            public bool Invoke(in TrackerWorkItem item, out T completed, out string error)
            {
                OnInvoke?.Invoke(item);
                var plan = _plans.Dequeue();
                completed = plan.Result;
                error = plan.Error;
                return plan.Ok;
            }

            public void ResetBody()
            {
            }

            public void Destroy()
            {
            }

            private sealed class Plan
            {
                public T Result;
                public bool Ok;
                public string Error;
            }
        }
    }
}
