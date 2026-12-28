using System;
using MediaPipeUnityDots.Runtime.Interop;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace MediaPipeUnityDots.Runtime.Ecs
{
    // 새 검출 결과를 게시하는 메인 스레드에서만 갱신한다. 토큰은 한 구간에만 유효하다.
    internal struct TrackingContinuity : IComponentData
    {
        private const long MaxGapUs = 150_000;
        private static ulong _nextToken;
        private long _timestampUs;
        private long _epoch;
        private float _heightOverWidth;
        private ulong _generation;
        private FixedList128Bytes<Anchor> _previous;

        private struct Anchor
        {
            public float2 Center;
            public float2 Direction;
            public float Size;
            public float Separation;
            public int Side;

            // 영상 폭을 단위로 통일한다. 네 쌍의 중심·방향과 전체 RMS 직경을 사용한다.
            public static Anchor Create(ReadOnlySpan<float2> points, int side = 0)
            {
                var center = float2.zero;
                var direction = float2.zero;
                for (var i = 0; i < points.Length; i += 2)
                {
                    center += points[i] + points[i + 1];
                    direction += points[i] - points[i + 1];
                }
                center /= points.Length;
                var sum = 0f;
                foreach (var point in points)
                    sum += math.distancesq(point, center);
                var size = 2f * math.sqrt(sum / points.Length);
                return new Anchor
                {
                    Center = center,
                    Direction = direction * (2f / points.Length),
                    Size = size,
                    Separation = math.max(size, math.distance(points[0], points[1])),
                    Side = side,
                };
            }

            public bool Matches(Anchor other)
            {
                // 640px에서 중심 이동 하한은 약 12px, 형상 변화 하한은 약 8px이다.
                const float MinSize = 0.01f;
                const float ShapeNoise = 0.013f;
                var size = math.min(Size, other.Size);
                return Side == other.Side && size >= MinSize
                    && math.distance(Center, other.Center) < math.clamp(size * 0.6f, 0.018f, 0.08f)
                    && math.abs(Size - other.Size) < math.max(ShapeNoise, size * 0.35f)
                    && math.distance(Direction, other.Direction) < math.max(ShapeNoise, size * 0.3f);
            }
        }

        internal static void Hands(EntityManager manager, Entity entity, bool enabled, float heightOverWidth)
        {
            if (!enabled || heightOverWidth <= 0f)
            {
                Clear(manager, entity);
                return;
            }
            var status = manager.GetComponentData<HandTrackingStatus>(entity);
            var points = manager.GetBuffer<LandmarkElement>(entity, true);
            if (points.Length < status.HandCount * MpudHandResult.LandmarksPerHand)
            {
                Clear(manager, entity);
                return;
            }
            FixedList128Bytes<Anchor> anchors = default;
            ReadOnlySpan<int> indices = stackalloc int[] { 0, 9, 1, 5, 2, 13, 17, 10 };
            Span<float2> samples = stackalloc float2[indices.Length];
            for (var i = 0; i < status.HandCount; i++)
            {
                var offset = i * MpudHandResult.LandmarksPerHand;
                for (var j = 0; j < indices.Length; j++)
                {
                    var point = points[offset + indices[j]];
                    samples[j] = new float2(point.X, point.Y * heightOverWidth);
                }
                anchors.Add(Anchor.Create(samples,
                    i < status.HandednessList.Length ? status.HandednessList[i] : -1));
            }
            Publish(manager, entity, status.TimestampUs, status.CaptureEpoch, heightOverWidth, in anchors, true);
        }

        internal static void Faces(EntityManager manager, Entity entity, bool enabled, float heightOverWidth)
        {
            if (!enabled || heightOverWidth <= 0f)
            {
                Clear(manager, entity);
                return;
            }
            var status = manager.GetComponentData<FaceTrackingStatus>(entity);
            var points = manager.GetBuffer<FaceLandmarkElement>(entity, true);
            if (points.Length < status.FaceCount * MpudFaceResult.LandmarksPerFace)
            {
                Clear(manager, entity);
                return;
            }
            FixedList128Bytes<Anchor> anchors = default;
            ReadOnlySpan<int> indices = stackalloc int[] { 33, 263, 234, 454, 10, 152, 168, 1 };
            Span<float2> samples = stackalloc float2[indices.Length];
            for (var i = 0; i < status.FaceCount; i++)
            {
                var offset = i * MpudFaceResult.LandmarksPerFace;
                for (var j = 0; j < indices.Length; j++)
                {
                    var point = points[offset + indices[j]];
                    samples[j] = new float2(point.X, point.Y * heightOverWidth);
                }
                anchors.Add(Anchor.Create(samples));
            }
            Publish(manager, entity, status.TimestampUs, status.CaptureEpoch, heightOverWidth, in anchors, false);
        }

        internal static void Poses(EntityManager manager, Entity entity, bool enabled, float heightOverWidth)
        {
            if (!enabled || heightOverWidth <= 0f)
            {
                Clear(manager, entity);
                return;
            }
            var status = manager.GetComponentData<PoseTrackingStatus>(entity);
            var points = manager.GetBuffer<PoseLandmarkElement>(entity, true);
            if (points.Length < status.PoseCount * MpudPoseResult.LandmarksPerPose)
            {
                Clear(manager, entity);
                return;
            }
            FixedList128Bytes<Anchor> anchors = default;
            ReadOnlySpan<int> indices = stackalloc int[] { 11, 12, 23, 24, 7, 8, 0, 1 };
            Span<float2> samples = stackalloc float2[indices.Length];
            for (var i = 0; i < status.PoseCount; i++)
            {
                var offset = i * MpudPoseResult.LandmarksPerPose;
                for (var j = 0; j < indices.Length; j++)
                {
                    var point = points[offset + indices[j]];
                    samples[j] = new float2(point.X, point.Y * heightOverWidth);
                }
                anchors.Add(Anchor.Create(samples));
            }
            Publish(manager, entity, status.TimestampUs, status.CaptureEpoch, heightOverWidth, in anchors, false);
        }

        internal static void Clear(EntityManager manager, Entity entity)
        {
            if (manager.HasComponent<TrackingContinuity>(entity))
            {
                manager.SetComponentData(entity, default(TrackingContinuity));
                manager.GetBuffer<LandmarkContinuityElement>(entity).Clear();
            }
        }

        private static void Publish(EntityManager manager, Entity entity, long timestamp, long epoch,
            float heightOverWidth, in FixedList128Bytes<Anchor> anchors, bool hands)
        {
            if (!manager.HasComponent<TrackingContinuity>(entity))
            {
                if (manager.HasBuffer<LandmarkContinuityElement>(entity))
                    return; // 소비자가 소유한 토큰은 덮어쓰지 않는다.
                manager.AddComponentData(entity, default(TrackingContinuity));
                manager.AddBuffer<LandmarkContinuityElement>(entity);
            }

            var state = manager.GetComponentData<TrackingContinuity>(entity);
            var generation = TrackingWriterOwnershipUtil.Read(manager, entity).Generation;
            var tokens = manager.GetBuffer<LandmarkContinuityElement>(entity);
            var reuse = state._generation == generation && state._epoch == epoch
                && state._heightOverWidth == heightOverWidth
                && timestamp > state._timestampUs && timestamp - state._timestampUs <= MaxGapUs
                && state._previous.Length == anchors.Length && tokens.Length == anchors.Length;
            for (var i = 0; i < anchors.Length; i++)
            {
                var current = anchors[i];
                var ambiguous = hands && current.Side != 0 && current.Side != 1;
                for (var j = 0; j < anchors.Length; j++)
                {
                    if (i == j) continue;
                    var other = anchors[j];
                    ambiguous |= (hands && current.Side == other.Side)
                        || math.distance(current.Center, other.Center) <= math.max(current.Separation, other.Separation);
                    if (reuse && math.distance(current.Center, state._previous[j].Center)
                        <= math.max(current.Separation, state._previous[j].Separation))
                        reuse = false;
                }
                if (ambiguous)
                {
                    Clear(manager, entity);
                    return;
                }
                // 필터 이력은 슬롯별이므로 순서가 바뀌면 옮기지 않고 새 구간을 연다.
                reuse = reuse && current.Matches(state._previous[i]);
            }
            if (!reuse)
            {
                tokens.Clear();
                for (var i = 0; i < anchors.Length; i++)
                    tokens.Add(new LandmarkContinuityElement { Token = ++_nextToken });
            }
            manager.SetComponentData(entity, new TrackingContinuity
            {
                _timestampUs = timestamp,
                _epoch = epoch,
                _heightOverWidth = heightOverWidth,
                _generation = generation,
                _previous = anchors,
            });
        }
    }
}
