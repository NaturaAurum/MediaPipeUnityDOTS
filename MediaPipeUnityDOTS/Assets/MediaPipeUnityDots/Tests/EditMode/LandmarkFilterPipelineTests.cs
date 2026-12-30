using System;
using MediaPipeUnityDots.Runtime.Ecs;
using Unity.Collections;
using Unity.Entities;
using MediaPipeUnityDots.Runtime.Interop;
using MediaPipeUnityDots.Runtime.Tracking.Filtering;
using NUnit.Framework;

namespace MediaPipeUnityDots.Tests.EditMode
{
    public sealed class LandmarkFilterPipelineTests
    {
        [Test]
        public void EcsFilter_MissingSources_KeepOutputsEmptyWithoutRepeatedResets()
        {
            using var world = new World("Missing landmark sources");
            var system = world.GetOrCreateSystem<LandmarkFilterSystem>();
            var manager = world.EntityManager;
            using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
            using var outputs = query.ToEntityArray(Allocator.Temp);
            Assert.AreEqual(3, outputs.Length);
            system.Update(world.Unmanaged);
            foreach (var entity in outputs)
            {
                AssertEmpty(manager, entity);
                // 상태 버퍼를 다시 지우면 이 표식도 사라진다.
                var states = manager.GetBuffer<FilteredLandmarkStateElement>(entity);
                states[0] = new FilteredLandmarkStateElement { ContinuityToken = 42 };
            }

            system.Update(world.Unmanaged);
            foreach (var entity in outputs)
            {
                AssertEmpty(manager, entity);
                Assert.AreEqual(42UL, manager.GetBuffer<FilteredLandmarkStateElement>(entity)[0].ContinuityToken);
            }
        }

        private static void AssertEmpty(EntityManager manager, Entity entity)
        {
            var status = manager.GetComponentData<FilteredLandmarkStatus>(entity);
            Assert.Zero(status.IsValid);
            Assert.Zero(status.Count);
            Assert.Zero(manager.GetBuffer<FilteredLandmarkElement>(entity).Length);
            Assert.Zero(manager.GetBuffer<FilteredWorldLandmarkElement>(entity).Length);
        }

        [Test]
        public void CustomFilter_WritesCallerOutput_AndLeavesRawUntouched()
        {
            var filter = new OffsetFilter(1f);
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var raw = new[] { Landmark(0.25f) };
            var output = new MpudNormalizedLandmark[raw.Length];
            var context = Context(0, 10, 7, 11);

            Assert.IsTrue(coordinator.TryProcess(raw, output, in context, out var count));
            Assert.AreEqual(1, count);
            Assert.AreEqual(0.25f, raw[0].x, 1e-6f);
            Assert.AreEqual(1.25f, output[0].x, 1e-6f);
        }

        [Test]
        public void SameTimestamp_IsIdempotent_AndDoesNotInvokeCustomFilterAgain()
        {
            var filter = new OffsetFilter(1f);
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var firstInput = new[] { Landmark(1f) };
            var secondInput = new[] { Landmark(9f) };
            var output = new MpudNormalizedLandmark[1];
            var firstContext = Context(0, 10, 7, 11, 100, 1);
            var duplicateContext = Context(0, 10, 7, 11, 200, 2);

            Assert.IsTrue(coordinator.TryProcess(firstInput, output, in firstContext, out _));
            Assert.AreEqual(1, filter.CallCount);
            Assert.IsTrue(coordinator.TryProcess(secondInput, output, in duplicateContext, out _));
            Assert.AreEqual(1, filter.CallCount);
            Assert.AreEqual(2f, output[0].x, 1e-6f);
        }

        [Test]
        public void EpochBackwardTimeAndContinuityChange_ResetState()
        {
            var filter = new StatefulFilter();
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var input = new[] { Landmark(0f) };
            var output = new MpudNormalizedLandmark[1];

            var first = Context(0, 10, 7, 11);
            Assert.IsTrue(coordinator.TryProcess(input, output, in first, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);

            var next = Context(0, 11, 7, 11);
            Assert.IsTrue(coordinator.TryProcess(input, output, in next, out _));
            Assert.AreEqual(2f, output[0].x, 1e-6f);

            var backwards = Context(0, 9, 7, 11);
            Assert.IsTrue(coordinator.TryProcess(input, output, in backwards, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);

            var newEpoch = Context(0, 10, 8, 11);
            Assert.IsTrue(coordinator.TryProcess(input, output, in newEpoch, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);

            var newContinuity = Context(0, 11, 8, 12);
            Assert.IsTrue(coordinator.TryProcess(input, output, in newContinuity, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);
        }

        [Test]
        public void DifferentTargetAndCoordinate_DoNotShareState()
        {
            var filter = new StatefulFilter();
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var input = new[] { Landmark(0f) };
            var output = new MpudNormalizedLandmark[1];
            var targetZero = Context(0, 10, 7, 11);
            var targetOne = Context(1, 10, 7, 11);
            var world = new LandmarkFilterContext(
                1,
                LandmarkFilterTracker.Hand,
                0,
                LandmarkFilterCoordinate.ModelWorld,
                11,
                7,
                11);

            Assert.IsTrue(coordinator.TryProcess(input, output, in targetZero, out _));
            Assert.IsTrue(coordinator.TryProcess(input, output, in targetOne, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);
            Assert.IsTrue(coordinator.TryProcess(input, output, in world, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);
        }

        [Test]
        public void CustomException_InvalidatesOutput()
        {
            using var coordinator = new LandmarkFilterCoordinator(new ThrowingFilter());
            var output = new[] { Landmark(42f) };
            var context = Context(0, 10, 7, 11);

            Assert.IsFalse(coordinator.TryProcess(new[] { Landmark(1f) }, output, in context, out var count));
            Assert.AreEqual(0, count);
            Assert.AreEqual(LandmarkFilterResult.FilterError, coordinator.LastResult);
            Assert.AreEqual(0f, output[0].x, 1e-6f);
            Assert.IsFalse(coordinator.HasValidOutput);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CustomResetException_InvalidatesOutputEvenWithoutInput(bool empty)
        {
            var settings = OneEuroFilterSettings.Default;
            using var coordinator = LandmarkFilterCoordinator.CreateOneEuro(in settings, LandmarkFilterTracker.Hand);
            var input = empty ? Array.Empty<MpudNormalizedLandmark>() : new[] { Landmark(1f) };
            var output = new[] { Landmark(42f) };
            var context = Context(0, 10, 7, 11);
            Assert.IsTrue(coordinator.TryProcess(new[] { Landmark(1f) }, output, in context, out _));
            Assert.Throws<InvalidOperationException>(() =>
                coordinator.ReplaceFilter(new ThrowingFilter(failOnReset: true)));

            Assert.IsFalse(coordinator.TryProcess(input, output, in context, out var count));
            Assert.AreEqual(0, count);
            Assert.AreEqual(LandmarkFilterResult.FilterError, coordinator.LastResult);
            Assert.AreEqual(0f, output[0].x);
            Assert.IsFalse(coordinator.HasValidOutput);
        }

        [Test]
        public void InvalidOutputSpan_IsReportedAndCleared()
        {
            using var coordinator = new LandmarkFilterCoordinator(new OffsetFilter(1f));
            var output = new[] { Landmark(42f) };
            var input = new[] { Landmark(1f), Landmark(2f) };
            var context = Context(0, 10, 7, 11);

            Assert.IsFalse(coordinator.TryProcess(input, output, in context, out var count));
            Assert.AreEqual(0, count);
            Assert.AreEqual(LandmarkFilterResult.InvalidOutput, coordinator.LastResult);
            Assert.AreEqual(0f, output[0].x, 1e-6f);
        }

        [Test]
        public void OverlappingInputAndOutput_IsRejectedWithoutMutatingRaw()
        {
            using var coordinator = new LandmarkFilterCoordinator(new OffsetFilter(1f));
            var raw = new[] { Landmark(3f), Landmark(4f) };
            var original = raw[0];
            var context = Context(0, 10, 7, 11);

            Assert.IsFalse(coordinator.TryProcess(raw, raw, in context, out var count));
            Assert.AreEqual(0, count);
            Assert.AreEqual(LandmarkFilterResult.InvalidOutput, coordinator.LastResult);
            Assert.AreEqual(original.x, raw[0].x, 1e-6f);
            Assert.AreEqual(original.y, raw[0].y, 1e-6f);
            Assert.AreEqual(original.z, raw[0].z, 1e-6f);
        }

        [Test]
        public void Reset_ClearsCachedOutputAndAdvancesFilterAgain()
        {
            var filter = new StatefulFilter();
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var input = new[] { Landmark(0f) };
            var output = new MpudNormalizedLandmark[1];
            var context = Context(0, 10, 7, 11);

            Assert.IsTrue(coordinator.TryProcess(input, output, in context, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);
            coordinator.Reset();
            Assert.IsTrue(coordinator.TryProcess(input, output, in context, out _));
            Assert.AreEqual(1f, output[0].x, 1e-6f);
            Assert.IsFalse(coordinator.LastResult == LandmarkFilterResult.NoData);
        }

        [Test]
        public void BorrowedFilter_IsNotDisposed_AndOwnedFilterIsDisposed()
        {
            var borrowed = new TrackingFilter();
            using (var coordinator = new LandmarkFilterCoordinator(borrowed))
            {
            }
            Assert.IsFalse(borrowed.Disposed);

            var owned = new TrackingFilter();
            using (var coordinator = new LandmarkFilterCoordinator(owned, true))
            {
            }
            Assert.IsTrue(owned.Disposed);
        }

        [Test]
        public void DisposeFailureStillMakesCoordinatorTerminal()
        {
            var filter = new TrackingFilter(throwOnDispose: true);
            var coordinator = new LandmarkFilterCoordinator(filter, true);
            var input = new[] { Landmark(1f) };
            var output = new MpudNormalizedLandmark[1];
            var context = Context(0, 10, 7, 11);
            Assert.IsTrue(coordinator.TryProcess(input, output, in context, out _));

            Assert.Throws<InvalidOperationException>(() => coordinator.Dispose());

            Assert.IsFalse(coordinator.TryProcess(input, output, in context, out var count));
            Assert.AreEqual(0, count);
            Assert.AreEqual(LandmarkFilterResult.Disposed, coordinator.LastResult);
            Assert.IsFalse(coordinator.HasValidOutput);
        }

        [Test]
        public void OwnedFilterDisposeFailureMakesReplacementTerminal()
        {
            var coordinator = new LandmarkFilterCoordinator(new TrackingFilter(throwOnDispose: true), true);

            Assert.Throws<InvalidOperationException>(() => coordinator.ReplaceFilter(new TrackingFilter()));

            Assert.Throws<ObjectDisposedException>(() => coordinator.Reset());
            Assert.AreEqual(LandmarkFilterResult.Disposed, coordinator.LastResult);
        }

        [Test]
        public void WarmedOneEuroFilter_HasNoSteadyStateManagedAllocation()
        {
            using var filter = new OneEuroLandmarkFilter();
            using var coordinator = new LandmarkFilterCoordinator(filter);
            var input = new[] { Landmark(0f) };
            var output = new MpudNormalizedLandmark[1];
            var context = Context(0, 10, 7, 11);
            coordinator.TryProcess(input, output, in context, out _);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 1; i <= 30; i++)
            {
                var frame = Context(0, 10 + i, 7, 11);
                coordinator.TryProcess(input, output, in frame, out _);
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(0L, allocated, "워밍업 이후 기본 필터는 프레임별 managed 할당을 만들지 않아야 한다.");
        }

        [Test]
        public void EcsFilter_PreservesRawWithoutRendererAndResetsOnLossOrIdentityChange()
        {
            using var world = new World("Landmark filter contract");
            var manager = world.EntityManager;
            var system = world.GetOrCreateSystem<LandmarkFilterSystem>();
            var source = HandTrackingSingletonUtil.GetOrCreateSingleton(manager);
            manager.AddBuffer<LandmarkContinuityElement>(source).Add(new LandmarkContinuityElement { Token = 1 });
            WriteHandFrame(manager, source, 0f, 900_000);
            TrackingContinuity.Hands(manager, source, true, 0.75f);
            Assert.AreEqual(1UL, manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token);
            Assert.IsFalse(manager.HasComponent<TrackingContinuity>(source));
            var settings = OneEuroFilterSettings.Default;
            settings.Enabled = 1;
            settings.HandBeta = 0f;
            manager.CreateSingleton(settings);
            using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
            using var outputs = query.ToEntityArray(Allocator.Temp);
            var handOutput = Entity.Null;
            foreach (var entity in outputs)
                if (manager.GetComponentData<FilteredLandmarkStatus>(entity).Tracker == LandmarkTracker.Hand)
                    handOutput = entity;
            Assert.AreNotEqual(Entity.Null, handOutput);

            WriteHandFrame(manager, source, 0f, 1_000_000);
            system.Update(world.Unmanaged);
            WriteHandFrame(manager, source, 1f, 1_033_333);
            system.Update(world.Unmanaged);
            var filtered = manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X;
            Assert.That(filtered, Is.GreaterThan(0f).And.LessThan(1f));
            Assert.AreEqual(1f, manager.GetBuffer<LandmarkElement>(source)[0].X);
            Assert.That(manager.GetBuffer<FilteredWorldLandmarkElement>(handOutput)[0].X,
                Is.GreaterThan(1f).And.LessThan(2f));
            system.Update(world.Unmanaged);
            Assert.AreEqual(filtered, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);

            var continuity = manager.GetBuffer<LandmarkContinuityElement>(source);
            continuity[0] = new LandmarkContinuityElement { Token = 2 };
            system.Update(world.Unmanaged);
            Assert.AreEqual(1f, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);
            WriteHandFrame(manager, source, 0.25f, 1_044_444);
            var status = manager.GetComponentData<HandTrackingStatus>(source);
            status.CaptureEpoch = 2;
            manager.SetComponentData(source, status);
            system.Update(world.Unmanaged);
            Assert.AreEqual(0.25f, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);

            WriteHandFrame(manager, source, 0.5f, 1_055_555);
            var rawWorld = manager.GetBuffer<HandWorldLandmarkElement>(source);
            rawWorld[1] = new HandWorldLandmarkElement { X = float.NaN };
            system.Update(world.Unmanaged);
            AssertEmpty(manager, handOutput);
            foreach (var state in manager.GetBuffer<FilteredLandmarkStateElement>(handOutput))
                Assert.Zero(state.ContinuityToken);

            WriteHandFrame(manager, source, 1f, 1_060_000);
            system.Update(world.Unmanaged);
            Assert.AreEqual(1f, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);
            Assert.AreEqual(2f, manager.GetBuffer<FilteredWorldLandmarkElement>(handOutput)[0].X);

            status = manager.GetComponentData<HandTrackingStatus>(source);
            status.IsValid = false;
            manager.SetComponentData(source, status);
            system.Update(world.Unmanaged);
            AssertEmpty(manager, handOutput);
            system.Update(world.Unmanaged);
            AssertEmpty(manager, handOutput);
            var destination = new[] { Landmark(42f) };
            Assert.IsFalse(FilteredLandmarkReader.TryCopy(
                manager.GetComponentData<FilteredLandmarkStatus>(handOutput),
                manager.GetBuffer<FilteredLandmarkElement>(handOutput), destination, out _));
            Assert.AreEqual(0f, destination[0].x);

            WriteHandFrame(manager, source, 0.75f, 1_066_666);
            system.Update(world.Unmanaged);
            Assert.AreEqual(0.75f, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);
            continuity = manager.GetBuffer<LandmarkContinuityElement>(source);
            continuity[0] = default;
            WriteHandFrame(manager, source, 0.1f, 1_099_999);
            system.Update(world.Unmanaged);
            WriteHandFrame(manager, source, 0.9f, 1_133_332);
            system.Update(world.Unmanaged);
            Assert.AreEqual(0.9f, manager.GetBuffer<FilteredLandmarkElement>(handOutput)[0].X);
        }

        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        public void EcsFilter_PreservesPoseWorldVisibilityPerTargetAndJoint(int poseCount, bool enabled)
        {
            const int stride = MpudPoseResult.LandmarksPerPose;
            using var world = new World("Pose world visibility");
            var manager = world.EntityManager;
            var system = world.GetOrCreateSystem<LandmarkFilterSystem>();
            var source = PoseTrackingSingletonUtil.GetOrCreateSingleton(manager);
            var settings = OneEuroFilterSettings.Default;
            settings.Enabled = enabled ? 1 : 0;
            manager.CreateSingleton(settings);
            var continuity = manager.AddBuffer<LandmarkContinuityElement>(source);
            for (var target = 0; target < poseCount; target++)
                continuity.Add(new LandmarkContinuityElement { Token = (ulong)target + 1 });

            using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
            using var outputs = query.ToEntityArray(Allocator.Temp);
            var output = Entity.Null;
            foreach (var entity in outputs)
                if (manager.GetComponentData<FilteredLandmarkStatus>(entity).Tracker == LandmarkTracker.Pose)
                    output = entity;
            Assert.AreNotEqual(Entity.Null, output);

            var count = poseCount * stride;
            var image = new PoseLandmarkElement[count];
            var model = new PoseWorldLandmarkElement[count];
            var destination = new MpudNormalizedLandmark[count];
            var rawImage = manager.GetBuffer<PoseLandmarkElement>(source);
            var rawWorld = manager.GetBuffer<PoseWorldLandmarkElement>(source);
            for (var frame = 0; frame < 2; frame++)
            {
                var time = 1_000_000L + frame * 33_333L;
                manager.SetComponentData(source, new PoseTrackingStatus { IsValid = true, PoseCount = poseCount, TimestampUs = time });
                for (var i = 0; i < count; i++)
                {
                    var target = i / stride;
                    var visibility = (i + frame) % count / (count - 1f);
                    image[i] = new PoseLandmarkElement { PoseIndex = target, X = frame };
                    model[i] = new PoseWorldLandmarkElement { PoseIndex = target, X = frame, Visibility = visibility };
                }
                rawImage.CopyFrom(image);
                rawWorld.CopyFrom(model);
                system.Update(world.Unmanaged);

                var status = manager.GetComponentData<FilteredLandmarkStatus>(output);
                var normalized = manager.GetBuffer<FilteredLandmarkElement>(output);
                var filtered = manager.GetBuffer<FilteredWorldLandmarkElement>(output);
                Assert.AreEqual(time, status.TimestampUs);
                Assert.AreEqual(count, filtered.Length);
                Assert.IsTrue(FilteredLandmarkReader.TryCopyWorld(in status, filtered, destination, out var copied));
                Assert.AreEqual(count, copied);
                for (var i = 0; i < count; i++)
                {
                    Assert.AreEqual(image[i], rawImage[i]);
                    Assert.AreEqual(model[i], rawWorld[i]);
                    Assert.AreEqual(i / stride, filtered[i].Target);
                    Assert.AreEqual(i % stride, filtered[i].Index);
                    Assert.AreEqual(model[i].Visibility, filtered[i].Visibility);
                    Assert.AreEqual(model[i].Visibility, destination[i].visibility);
                    Assert.Zero(destination[i].presence);
                    Assert.Zero(normalized[i].Visibility);
                    Assert.Zero(normalized[i].Presence);
                }
                if (enabled && frame == 1)
                    Assert.That(destination[0].x, Is.GreaterThan(0f).And.LessThan(1f));
                else
                    Assert.AreEqual((float)frame, destination[0].x);
            }
        }

        [TestCase(LandmarkTracker.Hand, 480)]
        [TestCase(LandmarkTracker.Hand, 360)]
        [TestCase(LandmarkTracker.Face, 480)]
        [TestCase(LandmarkTracker.Face, 360)]
        [TestCase(LandmarkTracker.Pose, 480)]
        public void SmallRotatingTrack_MatchesOfflineReferenceUntilReplacement(LandmarkTracker tracker, int height)
        {
            using var world = new World("Small rotating track");
            var manager = world.EntityManager;
            var system = world.GetOrCreateSystem<LandmarkFilterSystem>();
            var hand = tracker == LandmarkTracker.Hand;
            var face = tracker == LandmarkTracker.Face;
            var source = hand ? HandTrackingSingletonUtil.GetOrCreateSingleton(manager)
                : face ? FaceTrackingSingletonUtil.GetOrCreateSingleton(manager)
                : PoseTrackingSingletonUtil.GetOrCreateSingleton(manager);
            using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
            using var outputs = query.ToEntityArray(Allocator.Temp);
            var output = Entity.Null;
            foreach (var entity in outputs)
                if (manager.GetComponentData<FilteredLandmarkStatus>(entity).Tracker == tracker)
                    output = entity;

            // 640px 영상에서 첫 쌍을 16px에서 1.6px까지 좁히고 점마다 ±2px 잡음을 더한다.
            var indices = hand ? new[] { 0, 9, 1, 5, 2, 13, 17, 10 }
                : face ? new[] { 33, 263, 234, 454, 10, 152, 168, 1 }
                : new[] { 11, 12, 23, 24, 7, 8, 0, 1 };
            var dx = new[] { -8, 8, -11, 11, -10, 10, 0, 0 };
            var dy = new[] { 0, 0, -9, -9, 9, 9, -12, 12 };
            var expectedX = hand ? new[] { 0.296875f, 0.29972044f, 0.30698881f, 0.31582815f, 0.32358908f, 0.51125f }
                : new[] { 0.296875f, 0.29958454f, 0.30684975f, 0.31574217f, 0.32354099f, 0.51125f };
            var expectedZ = new[] { 0f, 0.00313267f, 0.01202456f, 0.02336162f, 0.03470087f, 0.05f };
            var kind = hand ? LandmarkFilterTracker.Hand : face ? LandmarkFilterTracker.Face : LandmarkFilterTracker.Pose;
            var settings = OneEuroFilterSettings.Default;
            using var managed = new OneEuroLandmarkFilter(in settings, kind);
            var sample = new MpudNormalizedLandmark[1];
            var result = new MpudNormalizedLandmark[1];
            ulong firstToken = 0;
            for (var frame = 0; frame < expectedX.Length; frame++)
            {
                var time = 1_000_000L + frame * 33_333L;
                var z = frame * 0.01f;
                var ratio = height / 640f;
                var count = hand ? MpudHandResult.LandmarksPerHand : face ? MpudFaceResult.LandmarksPerFace : MpudPoseResult.LandmarksPerPose;
                var points = new MpudNormalizedLandmark[count];
                for (var j = 0; j < indices.Length; j++)
                {
                    points[indices[j]] = new MpudNormalizedLandmark
                    {
                        x = (200 + frame * 2 + (frame == 5 ? 120 : 0) + dx[j] * Math.Max(0.1f, 1f - frame * 0.25f) + (j + frame) % 5 - 2) / 640f,
                        y = (200 + dy[j] + (2 * j + frame) % 5 - 2) / (float)height,
                        z = z,
                    };
                }
                if (hand)
                {
                    var status = new HandTrackingStatus { IsValid = true, HandCount = 1, TimestampUs = time };
                    status.HandednessList.Add(1);
                    manager.SetComponentData(source, status);
                    var image = manager.GetBuffer<LandmarkElement>(source);
                    var model = manager.GetBuffer<HandWorldLandmarkElement>(source);
                    image.Clear();
                    model.Clear();
                    foreach (var point in points)
                    {
                        image.Add(new LandmarkElement { X = point.x, Y = point.y, Z = point.z });
                        model.Add(new HandWorldLandmarkElement { X = z, Y = z, Z = z });
                    }
                    TrackingContinuity.Hands(manager, source, true, ratio);
                }
                else if (face)
                {
                    manager.SetComponentData(source, new FaceTrackingStatus { IsValid = true, FaceCount = 1, TimestampUs = time });
                    var image = manager.GetBuffer<FaceLandmarkElement>(source);
                    image.Clear();
                    foreach (var point in points)
                        image.Add(new FaceLandmarkElement { X = point.x, Y = point.y, Z = point.z });
                    TrackingContinuity.Faces(manager, source, true, ratio);
                }
                else
                {
                    manager.SetComponentData(source, new PoseTrackingStatus { IsValid = true, PoseCount = 1, TimestampUs = time });
                    var image = manager.GetBuffer<PoseLandmarkElement>(source);
                    var model = manager.GetBuffer<PoseWorldLandmarkElement>(source);
                    image.Clear();
                    model.Clear();
                    foreach (var point in points)
                    {
                        image.Add(new PoseLandmarkElement { X = point.x, Y = point.y, Z = point.z });
                        model.Add(new PoseWorldLandmarkElement { X = z, Y = z, Z = z });
                    }
                    TrackingContinuity.Poses(manager, source, true, ratio);
                }
                var token = manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token;
                if (frame == 0) firstToken = token;
                Assert.AreNotEqual(0UL, token);
                Assert.AreEqual(frame < 5, token == firstToken);
                system.Update(world.Unmanaged);
                var actual = manager.GetBuffer<FilteredLandmarkElement>(output)[indices[0]];
                Assert.AreEqual(expectedX[frame], actual.X, 1e-6f);
                Assert.AreEqual(expectedZ[frame], actual.Z, 1e-6f);
                if (face) continue;
                if (frame == 5) managed.Reset();
                sample[0] = new MpudNormalizedLandmark { x = z, y = z, z = z };
                var context = new LandmarkFilterContext(1, kind, 0, LandmarkFilterCoordinate.ModelWorld, time, 1, token);
                managed.Filter(sample, result, in context);
                var filtered = manager.GetBuffer<FilteredWorldLandmarkElement>(output)[0];
                Assert.AreEqual(result[0].x, filtered.X, 1e-6f);
                Assert.AreEqual(result[0].y, filtered.Y, 1e-6f);
                Assert.AreEqual(result[0].z, filtered.Z, 1e-6f);
                if (frame == 4)
                {
                    Assert.AreEqual(hand ? 0.03438636f : 0.03143908f, filtered.X, 1e-6f);
                    Assert.AreEqual(hand ? 0.03205231f : 0.02841592f, filtered.Z, 1e-6f);
                }
                if (frame == 5) Assert.AreEqual(z, filtered.Z);
            }
        }

        [Test]
        public void HandPublication_ReusesTokenWithoutManagedAllocationsAndRespectsOptOut()
        {
            using var world = new World("Hand continuity");
            var manager = world.EntityManager;
            var source = HandTrackingSingletonUtil.GetOrCreateSingleton(manager);
            WriteHandFrame(manager, source, 0.4f, 1_000_000);
            var status = manager.GetComponentData<HandTrackingStatus>(source);
            status.HandednessList.Add(1);
            manager.SetComponentData(source, status);
            var points = manager.GetBuffer<LandmarkElement>(source);
            points[9] = new LandmarkElement { X = 0.4f, Y = 0.1f };
            TrackingContinuity.Hands(manager, source, false, 0.75f);
            Assert.IsFalse(manager.HasBuffer<LandmarkContinuityElement>(source));
            TrackingContinuity.Hands(manager, source, true, 0.75f);
            var token = manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token;
            Assert.AreNotEqual(0UL, token);
            status.TimestampUs += 33_333;
            manager.SetComponentData(source, status);
            TrackingContinuity.Hands(manager, source, true, 0.75f);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 30; i++)
            {
                status.TimestampUs += 33_333;
                manager.SetComponentData(source, status);
                TrackingContinuity.Hands(manager, source, true, 0.75f);
            }
            Assert.AreEqual(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.AreEqual(token, manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token);
            status.CaptureEpoch++;
            status.TimestampUs += 33_333;
            manager.SetComponentData(source, status);
            TrackingContinuity.Hands(manager, source, true, 0.75f);
            var nextToken = manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token;
            Assert.AreNotEqual(token, nextToken);
            token = nextToken;
            status.TimestampUs += 150_000;
            manager.SetComponentData(source, status);
            TrackingContinuity.Hands(manager, source, true, 0.75f);
            Assert.AreEqual(token, manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token);
            status.TimestampUs += 33_333;
            manager.SetComponentData(source, status);
            TrackingContinuity.Hands(manager, source, true, 0.5625f);
            nextToken = manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token;
            Assert.AreNotEqual(token, nextToken);
            token = nextToken;
            status.TimestampUs += 150_001;
            manager.SetComponentData(source, status);
            TrackingContinuity.Hands(manager, source, true, 0.5625f);
            Assert.AreNotEqual(token, manager.GetBuffer<LandmarkContinuityElement>(source)[0].Token);
            TrackingContinuity.Hands(manager, source, false, 0.75f);
            Assert.Zero(manager.GetBuffer<LandmarkContinuityElement>(source).Length);
        }

        [TestCase(LandmarkTracker.Hand)]
        [TestCase(LandmarkTracker.Face)]
        [TestCase(LandmarkTracker.Pose)]
        public void PublishedTracks_FilterLikeManagedAndRestartOnReorder(LandmarkTracker tracker)
        {
            using var world = new World("Published tracks");
            var manager = world.EntityManager;
            var system = world.GetOrCreateSystem<LandmarkFilterSystem>();
            var source = tracker switch
            {
                LandmarkTracker.Hand => HandTrackingSingletonUtil.GetOrCreateSingleton(manager),
                LandmarkTracker.Face => FaceTrackingSingletonUtil.GetOrCreateSingleton(manager),
                _ => PoseTrackingSingletonUtil.GetOrCreateSingleton(manager),
            };
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, source, 1));
            using var query = manager.CreateEntityQuery(typeof(FilteredLandmarkStatus));
            using var outputs = query.ToEntityArray(Allocator.Temp);
            var output = Entity.Null;
            foreach (var entity in outputs)
                if (manager.GetComponentData<FilteredLandmarkStatus>(entity).Tracker == tracker)
                    output = entity;

            long time = 0;
            float Frame(float first, float second, int side = 1)
            {
                time += 33_333;
                if (tracker == LandmarkTracker.Hand)
                {
                    var status = new HandTrackingStatus { IsValid = true, HandCount = 2, TimestampUs = time };
                    status.HandednessList.Add(0);
                    status.HandednessList.Add(side);
                    manager.SetComponentData(source, status);
                    var image = manager.GetBuffer<LandmarkElement>(source);
                    var model = manager.GetBuffer<HandWorldLandmarkElement>(source);
                    image.Clear();
                    model.Clear();
                    for (var i = 0; i < 2 * MpudHandResult.LandmarksPerHand; i++)
                    {
                        var target = i / MpudHandResult.LandmarksPerHand;
                        var x = target == 0 ? first : second;
                        image.Add(new LandmarkElement { HandIndex = target, X = x, Y = i % MpudHandResult.LandmarksPerHand == 9 ? 0.1f : 0 });
                        model.Add(new HandWorldLandmarkElement { HandIndex = target, X = x });
                    }
                    TrackingContinuity.Hands(manager, source, true, 0.75f);
                }
                else if (tracker == LandmarkTracker.Face)
                {
                    manager.SetComponentData(source, new FaceTrackingStatus { IsValid = true, FaceCount = 2, TimestampUs = time });
                    var image = manager.GetBuffer<FaceLandmarkElement>(source);
                    image.Clear();
                    for (var i = 0; i < 2 * MpudFaceResult.LandmarksPerFace; i++)
                    {
                        var target = i / MpudFaceResult.LandmarksPerFace;
                        image.Add(new FaceLandmarkElement
                        {
                            FaceIndex = target,
                            X = target == 0 ? first : second,
                            Y = i % MpudFaceResult.LandmarksPerFace == 263 ? 0.1f : 0
                        });
                    }
                    TrackingContinuity.Faces(manager, source, true, 0.75f);
                }
                else
                {
                    manager.SetComponentData(source, new PoseTrackingStatus { IsValid = true, PoseCount = 2, TimestampUs = time });
                    var image = manager.GetBuffer<PoseLandmarkElement>(source);
                    var model = manager.GetBuffer<PoseWorldLandmarkElement>(source);
                    image.Clear();
                    model.Clear();
                    for (var i = 0; i < 2 * MpudPoseResult.LandmarksPerPose; i++)
                    {
                        var target = i / MpudPoseResult.LandmarksPerPose;
                        var x = target == 0 ? first : second;
                        image.Add(new PoseLandmarkElement { PoseIndex = target, X = x, Y = i % MpudPoseResult.LandmarksPerPose == 12 ? 0.1f : 0 });
                        model.Add(new PoseWorldLandmarkElement { PoseIndex = target, X = x });
                    }
                    TrackingContinuity.Poses(manager, source, true, 0.75f);
                }
                system.Update(world.Unmanaged);
                return manager.GetBuffer<FilteredLandmarkElement>(output)[0].X;
            }

            var settings = OneEuroFilterSettings.Default;
            var kind = tracker == LandmarkTracker.Face ? LandmarkFilterTracker.Face : LandmarkFilterTracker.Pose;
            using var managed = tracker == LandmarkTracker.Hand ? new OneEuroLandmarkFilter() : new OneEuroLandmarkFilter(in settings, kind);
            var expected = new MpudNormalizedLandmark[1];
            foreach (var x in new[] { 0.2f, 0.21f, 0.23f })
            {
                var actual = Frame(x, 0.8f);
                var context = Context(0, time, 0, 1);
                managed.Filter(new[] { Landmark(x) }, expected, in context);
                Assert.AreEqual(expected[0].x, actual, 1e-6f);
                if (x > 0.2f) Assert.That(actual, Is.GreaterThan(0.2f).And.LessThan(x));
            }
            Assert.AreEqual(0.8f, Frame(0.8f, 0.23f));
            var values = manager.GetBuffer<FilteredLandmarkElement>(output);
            Assert.AreEqual(0.23f, values[values.Length / 2].X);
            TrackingWriterOwnershipUtil.Release(manager, source, 1);
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, source, 2));
            Assert.AreEqual(0.81f, Frame(0.81f, 0.24f));
            Assert.AreEqual(0.5f, Frame(0.5f, 0.24f));
            if (tracker != LandmarkTracker.Hand) return;

            HandTrackingSingletonUtil.WriteResetEmptyState(manager, source);
            Assert.AreEqual(0.51f, Frame(0.51f, 0.24f));
            HandTrackingSingletonUtil.WriteInvalidPolledState(manager, source, time, 0, 0, 0, 0);
            Assert.AreEqual(0.52f, Frame(0.52f, 0.24f));
            Assert.AreEqual(0.53f, Frame(0.53f, 0.24f, 0));
            Assert.AreEqual(0.54f, Frame(0.54f, 0.24f, 0));
            Frame(0.55f, 0.43f);
            Assert.AreEqual(0.51f, Frame(0.51f, 0.47f));
            Assert.AreEqual(0.47f, Frame(0.47f, 0.51f));
            Assert.AreEqual(0.43f, Frame(0.43f, 0.55f));
            Assert.AreEqual(0.43f, manager.GetBuffer<FilteredWorldLandmarkElement>(output)[0].X);
        }

        private static void WriteHandFrame(EntityManager manager, Entity entity, float x, long timestampUs)
        {
            manager.SetComponentData(entity, new HandTrackingStatus
            {
                IsValid = true,
                HandCount = 1,
                TimestampUs = timestampUs,
                CaptureEpoch = 1,
            });
            var image = manager.GetBuffer<LandmarkElement>(entity);
            var modelWorld = manager.GetBuffer<HandWorldLandmarkElement>(entity);
            image.ResizeUninitialized(MpudHandResult.LandmarksPerHand);
            modelWorld.ResizeUninitialized(MpudHandResult.LandmarksPerHand);
            for (var i = 0; i < image.Length; i++)
            {
                image[i] = new LandmarkElement { X = x, HandIndex = 0 };
                modelWorld[i] = new HandWorldLandmarkElement { X = x + 1f, HandIndex = 0 };
            }
        }

        private static LandmarkFilterContext Context(
            int target,
            long timestamp,
            long epoch,
            ulong continuity,
            long captureId = 0,
            long frameCount = 0)
        {
            return new LandmarkFilterContext(
                1,
                LandmarkFilterTracker.Hand,
                target,
                LandmarkFilterCoordinate.NormalizedImage,
                timestamp,
                epoch,
                continuity,
                captureId,
                frameCount);
        }

        private static MpudNormalizedLandmark Landmark(float value)
        {
            return new MpudNormalizedLandmark
            {
                x = value,
                y = value,
                z = value,
                visibility = 1f,
                presence = 1f,
            };
        }

        private sealed class OffsetFilter : ILandmarkFilter
        {
            private readonly float _offset;

            public OffsetFilter(float offset)
            {
                _offset = offset;
            }

            public int CallCount { get; private set; }

            public int Filter(
                ReadOnlySpan<MpudNormalizedLandmark> input,
                Span<MpudNormalizedLandmark> output,
                in LandmarkFilterContext context)
            {
                CallCount++;
                for (var i = 0; i < input.Length; i++)
                {
                    var value = input[i];
                    value.x += _offset;
                    output[i] = value;
                }

                return input.Length;
            }

            public void Reset()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class StatefulFilter : ILandmarkFilter
        {
            private int _state;

            public int Filter(
                ReadOnlySpan<MpudNormalizedLandmark> input,
                Span<MpudNormalizedLandmark> output,
                in LandmarkFilterContext context)
            {
                _state++;
                for (var i = 0; i < input.Length; i++)
                {
                    var value = input[i];
                    value.x = _state;
                    output[i] = value;
                }

                return input.Length;
            }

            public void Reset()
            {
                _state = 0;
            }

            public void Dispose()
            {
            }
        }

        private sealed class ThrowingFilter : ILandmarkFilter
        {
            private readonly bool _failOnReset;

            public ThrowingFilter(bool failOnReset = false)
            {
                _failOnReset = failOnReset;
            }

            public int Filter(
                ReadOnlySpan<MpudNormalizedLandmark> input,
                Span<MpudNormalizedLandmark> output,
                in LandmarkFilterContext context)
            {
                throw new InvalidOperationException("custom filter failed");
            }

            public void Reset()
            {
                if (_failOnReset)
                {
                    throw new InvalidOperationException("custom reset failed");
                }
            }

            public void Dispose()
            {
            }
        }

        private sealed class TrackingFilter : ILandmarkFilter
        {
            private readonly bool _throwOnDispose;

            public TrackingFilter(bool throwOnDispose = false)
            {
                _throwOnDispose = throwOnDispose;
            }

            public bool Disposed { get; private set; }

            public int Filter(
                ReadOnlySpan<MpudNormalizedLandmark> input,
                Span<MpudNormalizedLandmark> output,
                in LandmarkFilterContext context)
            {
                input.CopyTo(output);
                return input.Length;
            }

            public void Reset()
            {
            }

            public void Dispose()
            {
                Disposed = true;
                if (_throwOnDispose)
                {
                    throw new InvalidOperationException("custom dispose failed");
                }
            }
        }
    }
}
