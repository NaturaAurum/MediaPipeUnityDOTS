using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Interop;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace MediaPipeUnityDots.Tests.EditMode
{
    /// <summary>
    /// 필터 시스템이 제공한 filtered 좌표의 표시 매핑 검증.
    /// 보정은 깊이만 이동시키며 XY를 오염시키지 않는다.
    /// </summary>
    public sealed class DepthRenderBlendTests
    {
        private static LandmarkOverlayMapping Mapping()
        {
            return new LandmarkOverlayMapping
            {
                IsValid = 1,
                Flipped = 0,
                UvScaleX = 1f,
                UvScaleY = 1f,
                UvOffsetX = 0f,
                UvOffsetY = 0f,
                Origin = new float3(0f, 0f, 5f),
                AxisX = new float3(2f, 0f, 0f),
                AxisY = new float3(0f, 2f, 0f),
                Forward = new float3(0f, 0f, -1f),
                CameraPosition = new float3(0f, 0f, 10f),
                NearClipPlane = 0f,
                IsPerspective = 0,
            };
        }

        private static Entity CreatePoint(EntityManager manager)
        {
            return manager.CreateEntity(typeof(LandmarkPoint), typeof(LocalTransform), typeof(LandmarkDepthCorrection));
        }

        private static uint TransformVersion(EntityManager manager, Entity point)
        {
            var handle = manager.GetComponentTypeHandle<LocalTransform>(true);
            return manager.GetChunk(point).GetChangeVersion(ref handle);
        }

        [Test]
        public void SameTimestamp_RepublicationSkipsWrites_ButMappingTrackingAndReplacementRender()
        {
            using var world = new World("Landmark render");
            var system = world.GetOrCreateSystem<LandmarkRenderSystem>();
            var manager = world.EntityManager;
            var point = CreatePoint(manager);
            var source = manager.CreateEntity(typeof(LandmarkOverlayMapping), typeof(FilteredLandmarkStatus),
                typeof(FilteredLandmarkElement), typeof(FilteredWorldLandmarkElement));
            var mapping = Mapping();
            var status = new FilteredLandmarkStatus { IsValid = 1, Count = MpudHandResult.LandmarksPerHand, TimestampUs = 10 };
            var image = new FilteredLandmarkElement { X = 0.5f, Y = 0.5f };
            void Publish()
            {
                manager.SetComponentData(source, mapping);
                manager.SetComponentData(source, status);
                var buffer = manager.GetBuffer<FilteredLandmarkElement>(source);
                buffer.Clear();
                buffer.Add(image);
                system.Update(world.Unmanaged);
            }

            Publish();
            Assert.Greater(manager.GetComponentData<LocalTransform>(point).Scale, 0f);
            var version = TransformVersion(manager, point);
            Publish();
            Assert.AreEqual(version, TransformVersion(manager, point));
            mapping.Origin.x = 2f;
            Publish();
            Assert.AreEqual(2f, manager.GetComponentData<LocalTransform>(point).Position.x);
            image.X = 1f;
            Publish();
            Assert.AreEqual(3f, manager.GetComponentData<LocalTransform>(point).Position.x);
            status.IsValid = 0;
            Publish();
            Assert.Zero(manager.GetComponentData<LocalTransform>(point).Scale);
            version = TransformVersion(manager, point);
            Publish();
            Assert.AreEqual(version, TransformVersion(manager, point));
            status.IsValid = 1;
            Publish();
            Assert.Greater(manager.GetComponentData<LocalTransform>(point).Scale, 0f);
            manager.DestroyEntity(point);
            point = CreatePoint(manager);
            Publish();
            Assert.AreEqual(3f, manager.GetComponentData<LocalTransform>(point).Position.x);
        }

        internal static Entity CreateHandSource(EntityManager manager)
        {
            var source = manager.CreateEntity(typeof(LandmarkOverlayMapping), typeof(FilteredLandmarkStatus),
                typeof(FilteredLandmarkElement), typeof(FilteredWorldLandmarkElement), typeof(HandTrackingStatus),
                typeof(OneEuroFilterSettings), typeof(DepthSettings));
            manager.SetComponentData(source, Mapping());
            manager.SetComponentData(source, new FilteredLandmarkStatus
            {
                IsValid = 1,
                Count = MpudHandResult.LandmarksPerHand,
                TimestampUs = 10,
            });
            var images = manager.GetBuffer<FilteredLandmarkElement>(source);
            images.Add(default);
            images.Add(new FilteredLandmarkElement { X = 0.5f, Index = 1 });
            var positions = manager.GetBuffer<FilteredWorldLandmarkElement>(source);
            positions.Add(new FilteredWorldLandmarkElement { Z = -0.25f });
            positions.Add(new FilteredWorldLandmarkElement { X = 1f, Index = 1 });
            return source;
        }

        [Test]
        public void SameTimestamp_ModeSampleWeightExpiryResetAndEpochUpdateDepth()
        {
            using var world = new World("Landmark depth");
            var system = world.GetOrCreateSystem<LandmarkRenderSystem>();
            var manager = world.EntityManager;
            var point = CreatePoint(manager);
            var source = CreateHandSource(manager);
            manager.AddComponent<DepthSampleStatus>(source);
            manager.AddBuffer<HandDepthSampleElement>(source);
            manager.AddBuffer<PoseDepthSampleElement>(source);
            var raw = new HandTrackingStatus { IsValid = true, CaptureTimestampUs = 10 };
            raw.HandednessList.Add(0);
            var settings = DepthSettings.Default;
            settings.Enabled = 1;
            settings.Weight = 1f;
            var depth = new DepthSampleStatus { IsValid = true, HandValidMask = 1, CaptureTimestampUs = 10 };
            var sample = new HandDepthSampleElement();
            float Render()
            {
                manager.SetComponentData(source, raw);
                manager.SetComponentData(source, settings);
                manager.SetComponentData(source, depth);
                var samples = manager.GetBuffer<HandDepthSampleElement>(source);
                samples.Clear();
                samples.Add(sample);
                system.Update(world.Unmanaged);
                return manager.GetComponentData<LocalTransform>(point).Position.z;
            }

            var flat = Render();
            manager.SetComponentData(source, new OneEuroFilterSettings { RenderMode = 1 });
            var baseline = Render();
            Assert.AreEqual(flat + 0.25f, baseline, 1e-5f);
            sample.Depth = 1f;
            depth.CaptureTimestampUs++;
            Assert.AreEqual(baseline + 0.05f, Render(), 1e-5f);
            settings.Weight = 0.5f;
            Assert.AreEqual(baseline + 0.025f, Render(), 1e-5f);
            var version = TransformVersion(manager, point);
            Render();
            Assert.AreEqual(version, TransformVersion(manager, point));
            depth.IsValid = false;
            Assert.AreEqual(baseline, Render(), 1e-5f);
            Assert.Zero(manager.GetComponentData<LandmarkDepthCorrection>(point).Initialized);
            depth.IsValid = true;
            Render();
            sample.Depth = 0f;
            depth.CaptureTimestampUs++;
            Assert.Less(Render(), baseline);
            raw.CaptureEpoch = depth.CaptureEpoch = 1;
            Assert.AreEqual(baseline, Render(), 1e-5f);
            Assert.AreEqual(1, manager.GetComponentData<LandmarkDepthCorrection>(point).DepthEpoch);
            manager.SetComponentData(point, default(LandmarkDepthCorrection));
            Render();
            Assert.AreEqual(1, manager.GetComponentData<LandmarkDepthCorrection>(point).Initialized);
            settings.MaxAlignmentDeltaUs = 0;
            Render();
            Assert.Zero(manager.GetComponentData<LandmarkDepthCorrection>(point).Initialized);
        }

        [Test]
        public void DepthContinuity_OnlySameSampleAlignmentLossKeepsBaseline(
            [Values(LandmarkTracker.Hand, LandmarkTracker.Pose)] LandmarkTracker tracker,
            [Values(-1, 1)] int direction)
        {
            using var world = new World("Depth continuity");
            var system = world.GetOrCreateSystem<LandmarkRenderSystem>();
            var manager = world.EntityManager;
            var point = CreatePoint(manager);
            manager.SetComponentData(point, new LandmarkPoint { Tracker = tracker });
            var source = CreateHandSource(manager);
            var hand = tracker == LandmarkTracker.Hand;
            manager.SetComponentData(source, new FilteredLandmarkStatus
            {
                Tracker = tracker,
                IsValid = 1,
                Count = hand ? MpudHandResult.LandmarksPerHand : MpudPoseResult.LandmarksPerPose
            });
            manager.AddComponent<PoseTrackingStatus>(source);
            manager.AddComponentData(source, new TrackingWriterOwnership { Owner = 1 });
            var sample = manager.CreateEntity(typeof(DepthSampleStatus), typeof(HandDepthSampleElement),
                typeof(PoseDepthSampleElement), typeof(TrackingWriterOwnership));
            manager.SetComponentData(sample, new TrackingWriterOwnership { Owner = 2 });
            var settings = DepthSettings.Default;
            settings.Enabled = 1;
            settings.Weight = 1f;
            var mode = new OneEuroFilterSettings { RenderMode = 1 };
            var depth = new DepthSampleStatus
            {
                CaptureTimestampUs = 500000,
                CaptureId = 1,
                CaptureEpoch = 1,
                HandWriter = 1,
                PoseWriter = 1,
                DepthWriter = 2,
                IsValid = true,
                HandValidMask = 1,
                PoseCount = 1,
                PoseValid = 1
            };
            var identity = 0;
            var tracked = true;
            LandmarkDepthCorrection State() => manager.GetComponentData<LandmarkDepthCorrection>(point);
            float Render(float value, long delta = 0)
            {
                var stamp = depth.CaptureTimestampUs + delta;
                var raw = new HandTrackingStatus { IsValid = tracked, CaptureTimestampUs = stamp, CaptureEpoch = depth.CaptureEpoch };
                raw.HandednessList.Add(identity);
                manager.SetComponentData(source, raw);
                manager.SetComponentData(source, new PoseTrackingStatus
                {
                    IsValid = tracked,
                    PoseCount = tracked ? 1 : 0,
                    CaptureTimestampUs = stamp,
                    CaptureEpoch = depth.CaptureEpoch
                });
                manager.SetComponentData(source, settings);
                manager.SetComponentData(source, mode);
                manager.SetComponentData(sample, depth);
                var hands = manager.GetBuffer<HandDepthSampleElement>(sample);
                hands.Clear();
                hands.Add(new HandDepthSampleElement { Depth = value });
                var poses = manager.GetBuffer<PoseDepthSampleElement>(sample);
                poses.Clear();
                poses.Add(new PoseDepthSampleElement { Depth = value });
                system.Update(world.Unmanaged);
                return manager.GetComponentData<LocalTransform>(point).Position.z;
            }

            void Advance()
            {
                depth.CaptureTimestampUs += 10000;
                depth.CaptureId++;
                depth.HandWriter = depth.PoseWriter = manager.GetComponentData<TrackingWriterOwnership>(source).Owner;
                depth.DepthWriter = manager.GetComponentData<TrackingWriterOwnership>(sample).Owner;
            }

            const float plain = 5.3f;
            const float corrected = plain + 0.05f;
            Assert.AreEqual(plain, Render(1f), 1e-5f);
            Advance();
            Assert.AreEqual(corrected, Render(2f, direction * 100000), 1e-5f);
            Assert.AreEqual(plain, Render(2f, direction * 100001), 1e-5f);
            Assert.AreEqual(1, State().Initialized);
            Assert.AreEqual(1f, State().Baseline);
            Assert.Zero(State().Filtered);
            Assert.AreEqual(plain, Render(2f), 1e-5f);
            var version = TransformVersion(manager, point);
            Assert.AreEqual(plain, Render(2f), 1e-5f);
            Assert.AreEqual(version, TransformVersion(manager, point));
            Advance();
            Assert.AreEqual(corrected, Render(2f), 1e-5f);

            foreach (var writer in new[] { source, sample })
            {
                version = TransformVersion(manager, point);
                manager.SetComponentData(writer, new TrackingWriterOwnership { Owner = 3 });
                Assert.AreEqual(plain, Render(2f), 1e-5f);
                Assert.AreNotEqual(version, TransformVersion(manager, point));
                Assert.Zero(State().Initialized);
                Assert.AreEqual(plain, Render(2f, 1), 1e-5f);
                Assert.Zero(State().Initialized);
                Advance();
                Assert.AreEqual(plain, Render(1f), 1e-5f);
                Advance();
                Assert.AreEqual(corrected, Render(2f), 1e-5f);
            }

            void BreakContinuity(System.Action interrupt, System.Action restore, long delta = 0)
            {
                interrupt();
                Render(2f, delta);
                Assert.Zero(State().Initialized);
                Assert.Zero(State().Filtered);
                restore();
                Advance();
                Assert.AreEqual(plain, Render(1f), 1e-5f);
                Advance();
                Assert.AreEqual(corrected, Render(2f), 1e-5f);
            }

            BreakContinuity(() => depth.IsValid = false, () => depth.IsValid = true);
            BreakContinuity(() => tracked = false, () => tracked = true);
            BreakContinuity(() => settings.Enabled = 0, () => settings.Enabled = 1);
            BreakContinuity(() => settings.Weight = 0, () => settings.Weight = 1);
            BreakContinuity(() => mode.RenderMode = 0, () => mode.RenderMode = 1);
            if (hand)
            {
                BreakContinuity(() => identity = 1, () => identity = 0, 100001);
            }

            Advance();
            Assert.AreEqual(plain, Render(2f, direction * 100001), 1e-5f);
            Assert.Zero(State().Initialized);
            Advance();
            Assert.AreEqual(plain, Render(2f), 1e-5f);
            depth.CaptureEpoch++;
            Advance();
            Assert.AreEqual(plain, Render(1f), 1e-5f);
            depth.CaptureTimestampUs--;
            Assert.AreEqual(plain, Render(2f), 1e-5f);
            Assert.AreEqual(2f, State().Baseline);
        }

        [TestCase(0, 1)]
        [TestCase(1, 0)]
        public void AlignedHandReplacement_RejectsOldAndDelayedDepthPerSlot(int previous, int next)
        {
            CheckHandSequence(previous, next, HandChange.Replacement);
        }

        [Test]
        public void Redetection_RejectsPreDetectionCaptures([Values(0, 1)] int side, [Values] bool rapidReturn)
        {
            CheckHandSequence(side, side, rapidReturn ? HandChange.RapidReturn : HandChange.Lost);
        }

        [Test]
        public void AmbiguousHands_ClearBothSlots([Values] bool duplicateAtCapture)
        {
            CheckHandSequence(0, 1, duplicateAtCapture ? HandChange.DuplicateSample : HandChange.DuplicateTracking);
        }

        [Test]
        public void SecondHandRedetection_PreservesFirstHandAndPose([Values(0, 1)] int side)
        {
            CheckHandSequence(side, 1 - side, HandChange.SecondLost);
        }

        private enum HandChange { Replacement, Lost, RapidReturn, SecondLost, DuplicateSample, DuplicateTracking }

        private static void CheckHandSequence(int previous, int next, HandChange change)
        {
            using var world = new World("Hand replacement");
            var system = world.GetOrCreateSystem<LandmarkRenderSystem>();
            var manager = world.EntityManager;
            var first = CreatePoint(manager);
            var second = CreatePoint(manager);
            manager.SetComponentData(second, new LandmarkPoint { Target = 1 });
            var pose = CreatePoint(manager);
            manager.SetComponentData(pose, new LandmarkPoint { Tracker = LandmarkTracker.Pose });
            var source = CreateHandSource(manager);
            const int stride = MpudHandResult.LandmarksPerHand;
            manager.SetComponentData(source, new FilteredLandmarkStatus { IsValid = 1, Count = 2 * stride });
            var images = manager.GetBuffer<FilteredLandmarkElement>(source);
            var positions = manager.GetBuffer<FilteredWorldLandmarkElement>(source);
            images.Resize(stride, Unity.Collections.NativeArrayOptions.ClearMemory);
            positions.Resize(stride, Unity.Collections.NativeArrayOptions.ClearMemory);
            images.Add(new FilteredLandmarkElement { Target = 1 });
            images.Add(new FilteredLandmarkElement { Target = 1, Index = 1, X = 0.5f });
            positions.Add(new FilteredWorldLandmarkElement { Target = 1, Z = -0.25f });
            positions.Add(new FilteredWorldLandmarkElement { Target = 1, Index = 1, X = 1f });

            var poseSource = CreatePoseSource(manager, source);
            manager.SetComponentData(poseSource, new PoseTrackingStatus { IsValid = true, PoseCount = 1, CaptureTimestampUs = 500000 });
            manager.SetComponentData(source, new OneEuroFilterSettings { RenderMode = 1 });
            var settings = DepthSettings.Default;
            settings.Enabled = 1;
            settings.Weight = 1f;
            manager.SetComponentData(source, settings);
            var sample = manager.CreateEntity(typeof(DepthSampleStatus), typeof(HandDepthSampleElement), typeof(PoseDepthSampleElement));
            var raw = new HandTrackingStatus { IsValid = true, CaptureTimestampUs = 470000, CaptureId = 2 };
            var twoHands = change == HandChange.SecondLost || change == HandChange.DuplicateSample
                || change == HandChange.DuplicateTracking;
            raw.HandednessList.Add(previous);
            if (twoHands)
            {
                raw.HandednessList.Add(next);
            }
            manager.SetComponentData(source, raw);

            void Publish(int id, int captured, float value, int mask = 3)
            {
                manager.SetComponentData(sample, new DepthSampleStatus
                {
                    IsValid = true,
                    CaptureId = id,
                    CaptureTimestampUs = 450000 + id * 10000,
                    HandValidMask = mask,
                    PoseCount = 1,
                    PoseValid = 1
                });
                var hands = manager.GetBuffer<HandDepthSampleElement>(sample);
                hands.Clear();
                hands.Add(new HandDepthSampleElement { Handedness = captured, Depth = value });
                if (twoHands)
                {
                    hands.Add(new HandDepthSampleElement { HandIndex = 1, Handedness = next, Depth = value });
                }
                var poses = manager.GetBuffer<PoseDepthSampleElement>(sample);
                poses.Clear();
                poses.Add(new PoseDepthSampleElement { Depth = value });
            }

            void Check(Entity point, int initialized, float baseline, float offset)
            {
                var state = manager.GetComponentData<LandmarkDepthCorrection>(point);
                Assert.AreEqual(initialized, state.Initialized);
                Assert.AreEqual(baseline, state.Baseline);
                Assert.AreEqual(-offset, state.Filtered, 1e-5f);
                Assert.AreEqual(5.3f + offset, manager.GetComponentData<LocalTransform>(point).Position.z, 1e-5f);
            }

            void Track(int id)
            {
                raw.CaptureId = id;
                raw.CaptureTimestampUs = 450000 + id * 10000;
                manager.SetComponentData(source, raw);
                system.Update(world.Unmanaged);
            }

            var secondLost = change == HandChange.SecondLost;
            var affected = secondLost ? second : first;
            void CheckRejected(float otherOffset)
            {
                Check(affected, 0, 0f, 0f);
                if (secondLost)
                {
                    Check(first, 1, 1f, otherOffset);
                }
                Check(pose, 1, 1f, otherOffset);
            }

            Publish(1, previous, 1f);
            system.Update(world.Unmanaged);
            Publish(2, previous, 2f);
            system.Update(world.Unmanaged);
            Check(first, 1, 1f, 0.05f);
            if (twoHands)
            {
                Check(second, 1, 1f, 0.05f);
            }

            if (change == HandChange.DuplicateSample || change == HandChange.DuplicateTracking)
            {
                if (change == HandChange.DuplicateSample)
                {
                    Publish(3, next, 3f);
                }
                else
                {
                    raw.HandednessList[0] = next;
                    Publish(3, previous, 3f);
                }
                Track(3);
                Check(first, 0, 0f, 0f);
                Check(second, 0, 0f, 0f);
                Check(pose, 1, 1f, 0.075f);
                Track(4);
                Check(first, 0, 0f, 0f);
                Check(second, 0, 0f, 0f);
                return;
            }

            if (change == HandChange.Lost)
            {
                raw.IsValid = false;
                Track(3);
                Assert.Zero(manager.GetComponentData<LandmarkDepthCorrection>(first).Initialized);
                Assert.AreEqual(5.05f, manager.GetComponentData<LocalTransform>(first).Position.z, 1e-5f);
                raw.IsValid = true;
            }
            else if (change == HandChange.RapidReturn)
            {
                raw.HandednessList[0] = 1 - previous;
                Track(3);
                CheckRejected(0.05f);
            }
            else if (secondLost)
            {
                raw.HandednessList.Length = 1;
                Track(3);
                CheckRejected(0.05f);
                raw.HandednessList.Add(next);
            }

            var detected = secondLost ? previous : next;
            raw.HandednessList[0] = detected;
            Track(4);
            CheckRejected(0.05f);
            var version = TransformVersion(manager, affected);
            system.Update(world.Unmanaged);
            CheckRejected(0.05f);
            Assert.AreEqual(version, TransformVersion(manager, affected));
            var mapping = Mapping();
            mapping.Origin.x = 1f;
            manager.SetComponentData(source, mapping);
            system.Update(world.Unmanaged);
            CheckRejected(0.05f);
            Assert.AreNotEqual(version, TransformVersion(manager, affected));

            Publish(3, previous, 3f);
            system.Update(world.Unmanaged);
            CheckRejected(0.075f);
            Publish(4, detected, 4f);
            system.Update(world.Unmanaged);
            Check(affected, 1, 4f, 0f);
            Publish(5, detected, 5f);
            system.Update(world.Unmanaged);
            Check(affected, 1, 4f, 0.05f);
            Publish(5, detected, 5f, secondLost ? 1 : 2);
            system.Update(world.Unmanaged);
            CheckRejected(0.09375f);
        }

        private static Entity CreatePoseSource(EntityManager manager, Entity source)
        {
            var pose = manager.CreateEntity(typeof(FilteredLandmarkStatus), typeof(FilteredLandmarkElement),
                typeof(FilteredWorldLandmarkElement), typeof(PoseTrackingStatus));
            manager.SetComponentData(pose, new FilteredLandmarkStatus
            {
                Tracker = LandmarkTracker.Pose,
                IsValid = 1,
                Count = MpudPoseResult.LandmarksPerPose
            });
            manager.GetBuffer<FilteredLandmarkElement>(pose).CopyFrom(manager.GetBuffer<FilteredLandmarkElement>(source));
            manager.GetBuffer<FilteredWorldLandmarkElement>(pose).CopyFrom(manager.GetBuffer<FilteredWorldLandmarkElement>(source));
            return pose;
        }

        [Test]
        public void PoseRedetection_RejectsRepeatedAndDelayedSamples_WhileHandContinues()
        {
            CheckStreamTransition(null, Transition.Redetected);
        }

        [Test]
        public void WriterChange_UsesOnlyMatchingSamples(
            [Values(typeof(HandTrackingStatus), typeof(PoseTrackingStatus), typeof(DepthSampleStatus))] System.Type stream,
            [Values] bool simultaneous)
        {
            CheckStreamTransition(stream, simultaneous ? Transition.Simultaneous : Transition.Replaced);
        }

        [Test]
        public void WriterChange_WithDelayedSample_RequiresMatchingWriterEvenAtSameStamp(
            [Values(typeof(HandTrackingStatus), typeof(PoseTrackingStatus), typeof(DepthSampleStatus))] System.Type stream)
        {
            CheckStreamTransition(stream, Transition.Delayed);
        }

        [Test]
        public void MultiplePoses_RejectReorderedAndDelayedCaptures_WhileHandContinues()
        {
            CheckStreamTransition(null, Transition.MultiplePoses);
        }

        [Test]
        public void ReacquiredWriter_RejectsPreviousGenerationBetweenRenders(
            [Values(typeof(HandTrackingStatus), typeof(PoseTrackingStatus), typeof(DepthSampleStatus))] System.Type stream,
            [Values] bool interveningOwner)
        {
            CheckStreamTransition(stream, interveningOwner ? Transition.RoundTrip : Transition.Reacquired);
        }

        private enum Transition { Redetected, MultiplePoses, Replaced, Simultaneous, Delayed, Reacquired, RoundTrip }

        private static void CheckStreamTransition(System.Type stream, Transition transition)
        {
            var simultaneous = transition is Transition.Simultaneous or Transition.Delayed;
            var multiplePoses = transition == Transition.MultiplePoses;
            using var world = new World("Depth stream transition");
            var system = world.GetOrCreateSystem<LandmarkRenderSystem>();
            var manager = world.EntityManager;
            var hand = CreatePoint(manager);
            var pose = CreatePoint(manager);
            manager.SetComponentData(pose, new LandmarkPoint { Tracker = LandmarkTracker.Pose });
            var hands = CreateHandSource(manager);
            var poses = CreatePoseSource(manager, hands);
            var sample = manager.CreateEntity(typeof(DepthSampleStatus), typeof(HandDepthSampleElement), typeof(PoseDepthSampleElement));
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, hands, 1));
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, poses, 2));
            Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, sample, 3));
            var originalHand = manager.GetComponentData<TrackingWriterOwnership>(hands);
            var originalPose = manager.GetComponentData<TrackingWriterOwnership>(poses);
            var originalDepth = manager.GetComponentData<TrackingWriterOwnership>(sample);
            var settings = DepthSettings.Default;
            settings.Enabled = 1;
            settings.Weight = 1f;
            manager.SetComponentData(hands, settings);
            manager.SetComponentData(hands, new OneEuroFilterSettings { RenderMode = 1 });
            var rawHand = new HandTrackingStatus { IsValid = true, CaptureTimestampUs = 490000 };
            rawHand.HandednessList.Add(0);
            manager.SetComponentData(hands, rawHand);
            var rawPose = new PoseTrackingStatus { IsValid = true, PoseCount = 1, CaptureTimestampUs = 470000 };
            manager.SetComponentData(poses, rawPose);
            var handChange = stream == typeof(HandTrackingStatus);
            var depthChange = stream == typeof(DepthSampleStatus);

            void Publish(int id, bool current)
            {
                var h = current ? manager.GetComponentData<TrackingWriterOwnership>(hands) : originalHand;
                var p = current ? manager.GetComponentData<TrackingWriterOwnership>(poses) : originalPose;
                var d = current ? manager.GetComponentData<TrackingWriterOwnership>(sample) : originalDepth;
                manager.SetComponentData(sample, new DepthSampleStatus
                {
                    IsValid = true,
                    CaptureId = id,
                    CaptureTimestampUs = 450000 + id * 10000,
                    HandValidMask = 1,
                    PoseValid = 1,
                    PoseCount = 1,
                    HandWriter = h.Owner,
                    PoseWriter = p.Owner,
                    DepthWriter = d.Owner,
                    HandGeneration = h.Generation,
                    PoseGeneration = p.Generation,
                    DepthGeneration = d.Generation
                });
                var handSamples = manager.GetBuffer<HandDepthSampleElement>(sample);
                handSamples.Clear();
                handSamples.Add(new HandDepthSampleElement { Depth = id });
                var poseSamples = manager.GetBuffer<PoseDepthSampleElement>(sample);
                poseSamples.Clear();
                poseSamples.Add(new PoseDepthSampleElement { Depth = id });
            }

            void Check(Entity point, float baseline, float offset, float plain = 5.3f)
            {
                var state = manager.GetComponentData<LandmarkDepthCorrection>(point);
                Assert.AreEqual(baseline == 0f ? 0 : 1, state.Initialized);
                Assert.AreEqual(baseline, state.Baseline);
                Assert.AreEqual(-offset, state.Filtered, 1e-5f);
                Assert.AreEqual(plain + offset, manager.GetComponentData<LocalTransform>(point).Position.z, 1e-5f);
            }

            void Render(float baseline, float offset, float uninterrupted)
            {
                system.Update(world.Unmanaged);
                Check(hand, handChange || depthChange ? baseline : 1f, handChange || depthChange ? offset : uninterrupted);
                Check(pose, handChange ? 1f : baseline, handChange ? uninterrupted : offset);
            }

            Publish(1, true);
            Render(1f, 0f, 0f);
            Publish(2, true);
            Render(1f, 0.05f, 0.05f);
            if (multiplePoses)
            {
                var filtered = manager.GetComponentData<FilteredLandmarkStatus>(poses);
                rawPose.PoseCount = 2;
                manager.SetComponentData(poses, rawPose);
                Render(0f, 0f, 0.05f);
                filtered.Count = 2 * MpudPoseResult.LandmarksPerPose;
                manager.SetComponentData(poses, filtered);
                var images = manager.GetBuffer<FilteredLandmarkElement>(poses);
                var positions = manager.GetBuffer<FilteredWorldLandmarkElement>(poses);
                var stride = MpudPoseResult.LandmarksPerPose;
                images.Resize(stride, Unity.Collections.NativeArrayOptions.ClearMemory);
                positions.Resize(stride, Unity.Collections.NativeArrayOptions.ClearMemory);
                images.Add(new FilteredLandmarkElement { Target = 1, X = 0.5f });
                images.Add(new FilteredLandmarkElement { Target = 1, Index = 1 });
                positions.Add(new FilteredWorldLandmarkElement { Target = 1, Z = -0.25f });
                positions.Add(new FilteredWorldLandmarkElement { Target = 1, Index = 1, X = 1f });
                Render(0f, 0f, 0.05f);
                Assert.AreEqual(-1f, manager.GetComponentData<LocalTransform>(pose).Position.x, 1e-5f);
                images[0] = new FilteredLandmarkElement { X = 0.5f };
                images[1] = new FilteredLandmarkElement { Index = 1 };
                images[stride] = new FilteredLandmarkElement { Target = 1 };
                images[stride + 1] = new FilteredLandmarkElement { Target = 1, Index = 1, X = 0.5f };
                Render(0f, 0f, 0.05f);
                Assert.AreEqual(0f, manager.GetComponentData<LocalTransform>(pose).Position.x, 1e-5f);
                filtered.Count = stride;
                manager.SetComponentData(poses, filtered);
                rawPose.PoseCount = 1;
                rawPose.CaptureTimestampUs = 490000;
                manager.SetComponentData(poses, rawPose);
            }
            else if (stream == null)
            {
                rawPose.IsValid = false;
                manager.SetComponentData(poses, rawPose);
                system.Update(world.Unmanaged);
                Check(pose, 0f, 0f, 5.05f);
                Check(hand, 1f, 0.05f);
                rawPose.IsValid = true;
                rawPose.CaptureTimestampUs = 490000;
                manager.SetComponentData(poses, rawPose);
            }
            else
            {
                var writer = depthChange ? sample : handChange ? hands : poses;
                var owner = manager.GetComponentData<TrackingWriterOwnership>(writer).Owner;
                var cached = TransformVersion(manager, pose);
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, writer, owner));
                Render(1f, 0.05f, 0.05f);
                Assert.AreEqual(cached, TransformVersion(manager, pose));
                TrackingWriterOwnershipUtil.Release(manager, writer, owner);
                if (transition == Transition.RoundTrip)
                {
                    Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, writer, 4));
                    TrackingWriterOwnershipUtil.Release(manager, writer, 4);
                }
                var reacquire = transition is Transition.Reacquired or Transition.RoundTrip;
                Assert.IsTrue(TrackingWriterOwnershipUtil.TryAcquire(manager, writer, reacquire ? owner : 4UL));
            }

            if (!simultaneous)
            {
                Render(0f, 0f, 0.05f);
                var version = TransformVersion(manager, pose);
                Render(0f, 0f, 0.05f);
                Assert.AreEqual(version, TransformVersion(manager, pose));
                var mapping = Mapping();
                mapping.Origin.x = 1f;
                manager.SetComponentData(hands, mapping);
                Render(0f, 0f, 0.05f);
                Assert.AreNotEqual(version, TransformVersion(manager, pose));
                Publish(3, false);
                Render(0f, 0f, 0.075f);
            }

            if (transition == Transition.Delayed)
            {
                Publish(4, false);
                Render(0f, 0f, 0.075f);
            }

            Publish(4, true);
            Render(4f, 0f, simultaneous ? 0.075f : 0.0875f);
            Publish(5, true);
            Render(4f, 0.05f, simultaneous ? 0.0875f : 0.09375f);
            if (multiplePoses)
            {
                var ambiguous = manager.GetComponentData<DepthSampleStatus>(sample);
                ambiguous.PoseCount = 2;
                manager.SetComponentData(sample, ambiguous);
                Render(0f, 0f, 0.09375f);
            }
        }

        private static float3 Resolve(float correction, int useCorrection)
        {
            var mapping = Mapping();
            LandmarkRender.ResolveFilteredPoint(
                0.5f, 0.5f, -0.5f, 2f, -0.2f, 1,
                correction, useCorrection,
                in mapping, out var targetPos);
            return targetPos;
        }

        [Test]
        public void Correction_ShiftsDepthOnlyTowardCamera()
        {
            var baseline = Resolve(0f, 0);
            var corrected = Resolve(-0.1f, 1);
            Assert.AreEqual(baseline.x, corrected.x, 1e-6f, "X must not move");
            Assert.AreEqual(baseline.y, corrected.y, 1e-6f, "Y must not move");
            Assert.AreEqual(0.1f, corrected.z - baseline.z, 1e-6f, "negative offset moves toward camera");
        }

        [Test]
        public void CorrectionFlagOff_IgnoresCorrectionValue()
        {
            var baseline = Resolve(0f, 0);
            var ignored = Resolve(-0.5f, 0);
            Assert.AreEqual(baseline.z, ignored.z, 1e-6f);
        }

        [Test]
        public void HidePoint_StillHidesWithZeroScale()
        {
            var transform = LocalTransform.FromPositionRotationScale(new float3(1f), quaternion.identity, 1f);
            LandmarkRender.HidePoint(ref transform);
            Assert.AreEqual(0f, transform.Scale, 1e-6f);
        }
    }
}
