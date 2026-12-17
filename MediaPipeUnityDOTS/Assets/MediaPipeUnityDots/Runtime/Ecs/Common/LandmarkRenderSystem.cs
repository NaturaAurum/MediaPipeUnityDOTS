using Unity.Burst;
using MediaPipeUnityDots.Runtime.Interop;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace MediaPipeUnityDots.Runtime.Ecs
{
    /// <summary>
    /// 트래커 공통 렌더 시스템. 필터링은 LandmarkFilterSystem이 먼저 수행하며,
    /// 이 시스템은 filtered 버퍼를 표시 좌표로만 매핑한다.
    /// </summary>
    [BurstCompile]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(LandmarkFilterSystem))]
    public partial struct LandmarkRenderSystem : ISystem
    {
        private const float HandPointScale = 0.05f;
        private const float FacePointScale = 0.02f;
        private const float PosePointScale = 0.04f;
        private const int HandLandmarks = MpudHandResult.LandmarksPerHand;
        private const int FaceLandmarks = MpudFaceResult.LandmarksPerFace;
        private const int PoseLandmarks = MpudPoseResult.LandmarksPerPose;

        private EntityQuery _changedPoints;
        private RenderSnapshot _snapshot;
        private long _handEpoch;
        private FixedList128Bytes<TargetContinuity> _hands;
        private long _poseEpoch;
        private TargetContinuity _pose;

        private struct TargetContinuity
        {
            public int Identity;
            public long DetectedFromUs;
            private bool _observed;

            public void Observe(int identity, long timestampUs, bool present)
            {
                // 최초 관측은 기존 샘플도 허용한다. 소실 후에는 재검출 시각부터만 허용한다.
                if (_observed && identity >= 0 && Identity != identity)
                {
                    DetectedFromUs = timestampUs;
                }

                Identity = identity;
                _observed |= present;
            }
        }

        private void ObservePose(in PoseTrackingStatus raw, in FilteredLandmarkStatus filtered)
        {
            if (raw.IsValid && raw.CaptureEpoch != _poseEpoch)
            {
                _poseEpoch = raw.CaptureEpoch;
                _pose = default;
            }

            var present = raw.IsValid && raw.PoseCount > 0;
            var single = present && raw.PoseCount == 1 && filtered.IsValid != 0 && filtered.Count == PoseLandmarks;
            _pose.Observe(single ? 0 : -1, raw.CaptureTimestampUs, present);
        }

        private void ObserveHands(in HandTrackingStatus raw, in FilteredLandmarkStatus filtered)
        {
            if (raw.IsValid && raw.CaptureEpoch != _handEpoch)
            {
                _handEpoch = raw.CaptureEpoch;
                _hands.Clear();
            }

            var count = raw.IsValid && filtered.IsValid != 0
                ? math.min(raw.HandednessList.Length, filtered.Count / HandLandmarks) : 0;
            for (var slot = 0; slot < math.max(count, _hands.Length); slot++)
            {
                var identity = slot < count ? raw.HandednessList[slot] : -1;
                for (var other = 0; other < raw.HandednessList.Length && identity >= 0; other++)
                {
                    if (other != slot && raw.HandednessList[other] == identity)
                    {
                        identity = -1;
                    }
                }

                if (slot == _hands.Length)
                {
                    _hands.Add(default);
                }

                _hands.ElementAt(slot).Observe(identity, raw.CaptureTimestampUs, slot < count);
            }
        }

        // 게시자가 같은 버퍼를 다시 써도 내용이 같으면 포인트 쿼리를 열지 않는다.
        // 패딩 없는 값과 버퍼 길이를 순서대로 비교하고 변경된 구간만 보관한다.
        private unsafe struct RenderSnapshot
        {
            public NativeList<byte> Bytes;
            private int _offset;

            public void Begin() => _offset = 0;

            public bool Changed<T>(T value) where T : unmanaged
                => Changed(&value, sizeof(T));

            public bool BufferChanged<T>(DynamicBuffer<T> buffer) where T : unmanaged, IBufferElementData
            {
                var length = buffer.IsCreated ? buffer.Length : 0;
                var changed = Changed(length);
                return length == 0 ? changed : changed | Changed(buffer.GetUnsafeReadOnlyPtr(), length * sizeof(T));
            }

            private bool Changed(void* source, int size)
            {
                var start = _offset;
                _offset += size;
                if (_offset > Bytes.Length)
                {
                    Bytes.ResizeUninitialized(_offset);
                }
                else if (UnsafeUtility.MemCmp(Bytes.GetUnsafeReadOnlyPtr() + start, source, size) == 0)
                {
                    return false;
                }

                UnsafeUtility.MemCpy(Bytes.GetUnsafePtr() + start, source, size);
                return true;
            }

            public bool TrackerChanged(in FilteredLandmarkStatus status, DynamicBuffer<FilteredLandmarkElement> image)
            {
                return Changed(status.StreamId) | Changed(status.CaptureEpoch)
                    | Changed(status.IsValid) | Changed(status.Count) | BufferChanged(image);
            }
        }

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<LandmarkPoint>();
            state.RequireForUpdate<LandmarkOverlayMapping>();
            _changedPoints = SystemAPI.QueryBuilder()
                .WithAll<LandmarkPoint, LocalTransform, LandmarkDepthCorrection>().Build();
            // 포인트 생성 후에는 이 시스템만 LocalTransform을 쓴다.
            // 변경 필터에서 제외하므로 외부에서 LocalTransform만 바꿔도 캐시는 무효화되지 않는다.
            _changedPoints.SetChangedVersionFilter(ComponentType.ReadOnly<LandmarkPoint>());
            _changedPoints.AddChangedVersionFilter(ComponentType.ReadOnly<LandmarkDepthCorrection>());
            _changedPoints.AddOrderVersionFilter();
            _snapshot.Bytes = new NativeList<byte>(Allocator.Persistent);
        }

        public void OnDestroy(ref SystemState state)
        {
            _snapshot.Bytes.Dispose();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var mapping = SystemAPI.GetSingleton<LandmarkOverlayMapping>();
            var filterSettings = SystemAPI.HasSingleton<OneEuroFilterSettings>()
                ? SystemAPI.GetSingleton<OneEuroFilterSettings>()
                : OneEuroFilterSettings.Default;
            // RenderMode는 깊이 표시 방식만 바꾸며 filtered 값과 필터 상태에는 관여하지 않는다.
            var renderMode = filterSettings.RenderMode;

            DynamicBuffer<FilteredLandmarkElement> handLandmarks = default;
            DynamicBuffer<FilteredWorldLandmarkElement> handWorld = default;
            DynamicBuffer<FilteredLandmarkElement> faceLandmarks = default;
            DynamicBuffer<FilteredLandmarkElement> poseLandmarks = default;
            DynamicBuffer<FilteredWorldLandmarkElement> poseWorld = default;
            FilteredLandmarkStatus handFilteredStatus = default;
            FilteredLandmarkStatus faceFilteredStatus = default;
            FilteredLandmarkStatus poseFilteredStatus = default;
            var hasHand = false;
            var hasFace = false;
            var hasPose = false;

            foreach (var (currentStatus, entity) in SystemAPI.Query<RefRO<FilteredLandmarkStatus>>().WithEntityAccess())
            {
                var status = currentStatus.ValueRO;
                switch (status.Tracker)
                {
                    case LandmarkTracker.Hand:
                        handFilteredStatus = status;
                        handLandmarks = state.EntityManager.GetBuffer<FilteredLandmarkElement>(entity, true);
                        handWorld = state.EntityManager.GetBuffer<FilteredWorldLandmarkElement>(entity, true);
                        hasHand = true;
                        break;
                    case LandmarkTracker.Face:
                        faceFilteredStatus = status;
                        faceLandmarks = state.EntityManager.GetBuffer<FilteredLandmarkElement>(entity, true);
                        hasFace = true;
                        break;
                    case LandmarkTracker.Pose:
                        poseFilteredStatus = status;
                        poseLandmarks = state.EntityManager.GetBuffer<FilteredLandmarkElement>(entity, true);
                        poseWorld = state.EntityManager.GetBuffer<FilteredWorldLandmarkElement>(entity, true);
                        hasPose = true;
                        break;
                }
            }

            var hasRawHand = SystemAPI.HasSingleton<HandTrackingStatus>();
            var hasRawPose = SystemAPI.HasSingleton<PoseTrackingStatus>();
            var handStatus = hasRawHand ? SystemAPI.GetSingleton<HandTrackingStatus>() : default;
            var poseStatus = hasRawPose ? SystemAPI.GetSingleton<PoseTrackingStatus>() : default;
            ObserveHands(in handStatus, in handFilteredStatus);
            ObservePose(in poseStatus, in poseFilteredStatus);

            DynamicBuffer<HandDepthSampleElement> handDepthSamples = default;
            DynamicBuffer<PoseDepthSampleElement> poseDepthSamples = default;
            var hasDepth = SystemAPI.HasSingleton<DepthSampleStatus>()
                && SystemAPI.TryGetSingletonBuffer<HandDepthSampleElement>(out handDepthSamples, true)
                && SystemAPI.TryGetSingletonBuffer<PoseDepthSampleElement>(out poseDepthSamples, true);
            var depthStatus = hasDepth ? SystemAPI.GetSingleton<DepthSampleStatus>() : default;
            var depthSettings = SystemAPI.HasSingleton<DepthSettings>()
                ? SystemAPI.GetSingleton<DepthSettings>()
                : DepthSettings.Default;

            var handWriter = TrackingWriterOwnershipUtil.Read(state.EntityManager, hasRawHand ? SystemAPI.GetSingletonEntity<HandTrackingStatus>() : Entity.Null);
            var poseWriter = TrackingWriterOwnershipUtil.Read(state.EntityManager, hasRawPose ? SystemAPI.GetSingletonEntity<PoseTrackingStatus>() : Entity.Null);
            var depthWriter = TrackingWriterOwnershipUtil.Read(state.EntityManager, hasDepth ? SystemAPI.GetSingletonEntity<DepthSampleStatus>() : Entity.Null);
            var observed = _snapshot.Bytes.Length != 0;
            _snapshot.Begin();
            var depthChanged = _snapshot.Changed(depthWriter);
            var handChanged = _snapshot.Changed(handWriter) | depthChanged;
            var poseChanged = _snapshot.Changed(poseWriter) | depthChanged;
            var stampChanged = _snapshot.Changed(depthStatus.CaptureTimestampUs) | _snapshot.Changed(depthStatus.CaptureEpoch);
            var idChanged = _snapshot.Changed(depthStatus.CaptureId);
            var handMatches = handWriter.Matches(depthStatus.HandWriter, depthStatus.HandGeneration);
            var poseMatches = poseWriter.Matches(depthStatus.PoseWriter, depthStatus.PoseGeneration);
            var depthMatches = depthWriter.Matches(depthStatus.DepthWriter, depthStatus.DepthGeneration);
            var canCorrect = renderMode != 0 && hasDepth && depthStatus.IsValid
                && depthSettings.Enabled != 0 && depthSettings.Weight != 0f;
            var changed = _snapshot.Changed(mapping) | _snapshot.Changed(renderMode)
                | _snapshot.TrackerChanged(handFilteredStatus, handLandmarks)
                | _snapshot.TrackerChanged(faceFilteredStatus, faceLandmarks)
                | _snapshot.TrackerChanged(poseFilteredStatus, poseLandmarks);
            if (renderMode != 0)
            {
                changed |= _snapshot.Changed(handStatus.IsValid) | _snapshot.Changed(poseStatus.IsValid)
                    | _snapshot.BufferChanged(handWorld) | _snapshot.BufferChanged(poseWorld);
                changed |= _snapshot.Changed(canCorrect);
                if (canCorrect)
                {
                    changed |= handChanged | poseChanged | stampChanged | idChanged
                        | _snapshot.Changed(handMatches) | _snapshot.Changed(poseMatches) | _snapshot.Changed(depthMatches)
                        | _snapshot.Changed(depthSettings) | _snapshot.Changed(depthStatus.HandValidMask)
                        | _snapshot.Changed(poseStatus.PoseCount) | _snapshot.Changed(depthStatus.PoseCount)
                        | _snapshot.Changed(depthStatus.PoseValid) | _snapshot.Changed(handStatus.HandednessList)
                        | _snapshot.Changed(handStatus.CaptureTimestampUs) | _snapshot.Changed(handStatus.CaptureEpoch)
                        | _snapshot.Changed(poseStatus.CaptureTimestampUs) | _snapshot.Changed(poseStatus.CaptureEpoch)
                        | _snapshot.BufferChanged(handDepthSamples) | _snapshot.BufferChanged(poseDepthSamples);
                }
            }

            if (!changed && _changedPoints.IsEmpty)
            {
                return;
            }

            // CaptureSnapshotRing은 최대 두 손을 게시한다. 한쪽 깊이가 무효여도 분류는 모호하다.
            var duplicateSample = hasDepth && handDepthSamples.Length == 2
                && handDepthSamples[0].Handedness == handDepthSamples[1].Handedness;
            var canCorrectPose = poseMatches && _pose.Identity == 0 && depthStatus.PoseCount == 1
                && depthStatus.PoseValid != 0 && depthStatus.CaptureTimestampUs >= _pose.DetectedFromUs;
            var handDepths = new FixedList128Bytes<float3>();
            if (renderMode != 0 && hasHand && handFilteredStatus.IsValid != 0
                && mapping.IsValid != 0 && hasRawHand && handStatus.IsValid)
            {
                var handCount = math.min(handFilteredStatus.Count / HandLandmarks, handDepths.Capacity);
                for (var hand = 0; hand < handCount; hand++)
                {
                    var bounds = new LandmarkDepthBounds();
                    var start = hand * HandLandmarks;
                    var end = math.min(start + HandLandmarks, math.min(handLandmarks.Length, handWorld.Length));
                    for (var i = start; i < end; i++)
                    {
                        var image = handLandmarks[i];
                        var world = handWorld[i];
                        var worldPosition = new float3(world.X, world.Y, world.Z);
                        var imagePosition = new float2(image.X, image.Y);
                        if (image.Target == hand && world.Target == hand
                            && math.all(math.isfinite(imagePosition)) && math.all(math.isfinite(worldPosition)))
                        {
                            bounds.Add(imagePosition, worldPosition);
                        }
                    }

                    handDepths.Add(bounds.Resolve(in mapping));
                }
            }

            var poseDepths = new FixedList128Bytes<float3>();
            if (renderMode != 0 && hasPose && poseFilteredStatus.IsValid != 0
                && mapping.IsValid != 0 && hasRawPose && poseStatus.IsValid)
            {
                var poseCount = math.min(poseFilteredStatus.Count / PoseLandmarks, poseDepths.Capacity);
                for (var pose = 0; pose < poseCount; pose++)
                {
                    var bounds = new LandmarkDepthBounds();
                    var start = pose * PoseLandmarks;
                    var end = math.min(start + PoseLandmarks, math.min(poseLandmarks.Length, poseWorld.Length));
                    for (var i = start; i < end; i++)
                    {
                        var image = poseLandmarks[i];
                        var world = poseWorld[i];
                        var worldPosition = new float3(world.X, world.Y, world.Z);
                        var imagePosition = new float2(image.X, image.Y);
                        if (image.Target == pose && world.Target == pose
                            && math.all(math.isfinite(imagePosition)) && math.all(math.isfinite(worldPosition)))
                        {
                            bounds.Add(imagePosition, worldPosition);
                        }
                    }

                    poseDepths.Add(bounds.Resolve(in mapping));
                }
            }

            foreach (var (transform, point, correctionState)
                in SystemAPI.Query<RefRW<LocalTransform>, RefRO<LandmarkPoint>, RefRW<LandmarkDepthCorrection>>())
            {
                var tracker = point.ValueRO.Tracker;
                var target = point.ValueRO.Target;
                var index = point.ValueRO.Index;
                var valid = mapping.IsValid != 0 && index >= 0;
                var imageX = 0f;
                var imageY = 0f;
                var worldZ = 0f;
                var useDepth = 0;
                var depthScale = 0f;
                var depthFarZ = 0f;
                var pointScale = HandPointScale;

                var correction = 0f;
                var useCorrection = 0;

                if (valid)
                {
                    switch (tracker)
                    {
                        case LandmarkTracker.Hand when hasHand && handFilteredStatus.IsValid != 0:
                            pointScale = HandPointScale;
                            valid = target >= 0 && target < handFilteredStatus.Count / HandLandmarks
                                && index < HandLandmarks
                                && target * HandLandmarks + index < handLandmarks.Length
                                && handLandmarks[target * HandLandmarks + index].Target == target
                                && handLandmarks[target * HandLandmarks + index].Index == index;
                            if (valid)
                            {
                                var element = handLandmarks[target * HandLandmarks + index];
                                imageX = element.X;
                                imageY = element.Y;
                                var worldIndex = target * HandLandmarks + index;
                                if (target < handDepths.Length && worldIndex < handWorld.Length
                                    && handWorld[worldIndex].Target == target
                                    && handWorld[worldIndex].Index == index
                                    && math.isfinite(handWorld[worldIndex].Z)
                                    && math.all(math.isfinite(handDepths[target])))
                                {
                                    useDepth = 1;
                                    worldZ = handWorld[worldIndex].Z;
                                    depthScale = handDepths[target].x;
                                    depthFarZ = handDepths[target].y;
                                }
                            }

                            break;
                        case LandmarkTracker.Face when hasFace && faceFilteredStatus.IsValid != 0:
                            pointScale = FacePointScale;
                            valid = target >= 0 && target < faceFilteredStatus.Count / FaceLandmarks
                                && index < FaceLandmarks
                                && target * FaceLandmarks + index < faceLandmarks.Length
                                && faceLandmarks[target * FaceLandmarks + index].Target == target
                                && faceLandmarks[target * FaceLandmarks + index].Index == index;
                            if (valid)
                            {
                                var element = faceLandmarks[target * FaceLandmarks + index];
                                imageX = element.X;
                                imageY = element.Y;
                            }

                            break;
                        case LandmarkTracker.Pose when hasPose && poseFilteredStatus.IsValid != 0:
                            pointScale = PosePointScale;
                            valid = target >= 0 && target < poseFilteredStatus.Count / PoseLandmarks
                                && index < PoseLandmarks
                                && target * PoseLandmarks + index < poseLandmarks.Length
                                && poseLandmarks[target * PoseLandmarks + index].Target == target
                                && poseLandmarks[target * PoseLandmarks + index].Index == index;
                            if (valid)
                            {
                                var element = poseLandmarks[target * PoseLandmarks + index];
                                imageX = element.X;
                                imageY = element.Y;
                                var worldIndex = target * PoseLandmarks + index;
                                if (target < poseDepths.Length && worldIndex < poseWorld.Length
                                    && poseWorld[worldIndex].Target == target
                                    && poseWorld[worldIndex].Index == index
                                    && math.isfinite(poseWorld[worldIndex].Z)
                                    && math.all(math.isfinite(poseDepths[target])))
                                {
                                    useDepth = 1;
                                    worldZ = poseWorld[worldIndex].Z;
                                    depthScale = poseDepths[target].x;
                                    depthFarZ = poseDepths[target].y;
                                }
                            }

                            break;
                        default:
                            valid = false;
                            break;
                    }
                }

                var isHand = tracker == LandmarkTracker.Hand;
                var rawStamp = isHand ? handStatus.CaptureTimestampUs : poseStatus.CaptureTimestampUs;
                var rawEpoch = isHand ? handStatus.CaptureEpoch : poseStatus.CaptureEpoch;
                var identity = isHand && target >= 0 && target < _hands.Length ? _hands[target].Identity : -1;
                ref var current = ref correctionState.ValueRW;
                if (observed && ((isHand ? handChanged : poseChanged) || (idChanged && !stampChanged)))
                {
                    current = default;
                }

                if (valid && useDepth != 0 && canCorrect && depthMatches && depthStatus.CaptureEpoch == rawEpoch
                    && (isHand
                        ? handMatches && target < handDepthSamples.Length && handDepthSamples[target].HandIndex == target
                            && !duplicateSample && identity >= 0 && handDepthSamples[target].Handedness == identity
                            && depthStatus.CaptureTimestampUs >= _hands[target].DetectedFromUs
                            && (depthStatus.HandValidMask & (1 << target)) != 0
                        : canCorrectPose && target == 0 && poseDepthSamples.Length == 1 && poseDepthSamples[0].PoseIndex == 0))
                {
                    var representative = isHand ? handDepthSamples[target].Depth : poseDepthSamples[target].Depth;
                    if (math.isfinite(representative) && DepthSampleGate.IsAligned(rawStamp, depthStatus.CaptureTimestampUs, depthSettings.MaxAlignmentDeltaUs))
                    {
                        LandmarkRender.UpdateDepthCorrection(ref current, true, representative, depthStatus.CaptureTimestampUs,
                            depthStatus.CaptureEpoch, isHand ? identity : 0, depthSettings, out correction, out useCorrection);
                    }
                    else if (math.isfinite(representative) && current.Initialized != 0 && depthWriter.Owner != 0
                        && (isHand ? handWriter.Owner != 0 && current.Identity == identity : poseWriter.Owner != 0)
                        && current.DepthEpoch == rawEpoch && current.LastDepthTimestampUs == depthStatus.CaptureTimestampUs)
                    {
                        // 같은 샘플의 정렬만 어긋났다. 복귀해도 새 샘플 전까지 오프셋은 0이다.
                        current.Filtered = 0f;
                    }
                    else
                    {
                        current = default;
                    }
                }
                else
                {
                    current = default;
                }

                if (valid)
                {
                    LandmarkRender.ResolveFilteredPoint(
                        imageX,
                        imageY,
                        worldZ,
                        depthScale,
                        depthFarZ,
                        useDepth,
                        correction,
                        useCorrection,
                        in mapping,
                        out var targetPos);
                    transform.ValueRW = LocalTransform.FromPositionRotationScale(
                        targetPos, quaternion.identity, pointScale);
                }
                else
                {
                    LandmarkRender.HidePoint(ref transform.ValueRW);
                }
            }
        }
    }
}
