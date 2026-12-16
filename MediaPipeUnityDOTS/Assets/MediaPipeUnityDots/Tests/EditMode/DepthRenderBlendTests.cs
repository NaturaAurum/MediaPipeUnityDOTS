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
