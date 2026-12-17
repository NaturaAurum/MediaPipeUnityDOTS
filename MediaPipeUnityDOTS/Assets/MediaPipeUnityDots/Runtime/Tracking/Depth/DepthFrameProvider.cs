using System;
using MediaPipeUnityDots.Runtime.Ecs;
using Unity.Entities;
using Unity.InferenceEngine;
using UnityEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 웹캠 캡처를 깊이 추론에 제출하고 동일 캡처의 랜드마크로 샘플링해 ECS에 게시한다.
    /// Hand/Pose 싱글턴은 읽기만 하며 생성·소유권 획득을 하지 않는다.
    /// </summary>
    public sealed class DepthFrameProvider : MonoBehaviour
    {
        private const int TargetMaxPixels = 518;
        private const int PatchMultiple = 14;
        private const int MinValidHandLandmarks = 11;
        private const int MinValidPoseLandmarks = 17;

        [SerializeField]
        private WebcamFrameProvider _webcamSource;
        [SerializeField]
        private ModelAsset _modelAsset;
        [SerializeField]
        private bool _useGpu = true;
        [SerializeField]
        private int _logIntervalFrames = 60;

        private DepthInferenceService _service;
        private float[] _inputBuffer;
        private int _inputWidth;
        private int _inputHeight;
        private World _ecsWorld;
        private Entity _singletonEntity;
        private World _queryWorld;
        private EntityQuery _handQuery;
        private EntityQuery _poseQuery;
        private EntityQuery _settingsQuery;
        private bool _queriesCreated;
        private CaptureSnapshotRing _ring;
        private readonly int[] _handedness = new int[CaptureSnapshotRing.MaxHands];
        private readonly float[] _handXY = new float[CaptureSnapshotRing.MaxHands * CaptureSnapshotRing.HandLandmarks * 2];
        private readonly float[] _poseXY = new float[CaptureSnapshotRing.PoseLandmarks * 2];
        private readonly float[] _sampleScratch = new float[CaptureSnapshotRing.PoseLandmarks];
        private long _lastSubmittedCaptureId;
        private TrackingWriterOwnership _submittedWriter;
        private long _lastWebcamEpoch = -1;
        private long _submitCount;
        private long _completedCount;
        private long _droppedCount;
        private long _expiredCount;
        private long _publishedCaptureTimestampUs = -1;
        private bool _hasLoggedOwnershipConflict;

        private void OnEnable()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            if (_webcamSource == null || _modelAsset == null)
            {
                MpudLog.Error("[MPUD] DepthFrameProvider needs WebcamFrameProvider and ModelAsset.");
                enabled = false;
                return;
            }

            try
            {
                InitializeResources();
            }
            catch (Exception exception)
            {
                MpudLog.Error($"[MPUD] Failed to initialize depth provider: {exception}");
                DisposeResources();
                enabled = false;
            }
        }

        private void LateUpdate()
        {
            if (_webcamSource == null || !TryGetEntityManager(out var entityManager))
            {
                return;
            }

            var settings = ReadSettings(entityManager);
            if (settings.Enabled == 0)
            {
                DiscardPendingCapture();
                ClearPublishedSampleIfOwned(entityManager);
                return;
            }

            if (_service == null && !TryInitializeService())
            {
                return;
            }

            var webcamEpoch = _webcamSource.CaptureEpoch;
            if (_lastWebcamEpoch != webcamEpoch)
            {
                _service.Invalidate();
                ClearPublishedSampleIfOwned(entityManager);
                _lastSubmittedCaptureId = 0;
                _lastWebcamEpoch = webcamEpoch;
            }

            _ring ??= new CaptureSnapshotRing();
            ObserveSnapshots(entityManager);
            ExpirePublishedSample(entityManager, settings);
            var captureId = _webcamSource.LatestCaptureId;
            if (captureId != 0 && captureId != _lastSubmittedCaptureId && !_service.IsBusy)
            {
                _submittedWriter = TrackingWriterOwnershipUtil.Read(entityManager, _singletonEntity);
                SubmitCapture(captureId);
            }

            if (_service.IsDiscardPending)
            {
                DiscardPendingCapture();
            }
            else if (_service.TryTakeCompleted(out var completed))
            {
                _completedCount++;
                PublishSample(entityManager, completed, settings);
                if (MpudLog.Enabled && _logIntervalFrames > 0 && _completedCount % _logIntervalFrames == 0)
                {
                    MpudLog.Log($"[MPUD] Depth #{_completedCount} | latency={completed.LatencyMs:F1}ms dropped={_droppedCount} expired={_expiredCount} rbFails={_service.ReadbackFailures}");
                }
            }
        }

        private void DiscardPendingCapture()
        {
            if (_service is not { IsBusy: true })
            {
                return;
            }

            _service.Invalidate();
            _service.TryTakeCompleted(out _);
            if (!_service.IsBusy)
            {
                _droppedCount++;
            }
        }

        private void OnDisable()
        {
            WriteResetStateIfPossible();
            DisposeResources();
        }

        private void OnDestroy() => DisposeResources();

        private bool TryInitializeService()
        {
            try
            {
                _service = new DepthInferenceService(_modelAsset, _useGpu ? BackendType.GPUCompute : BackendType.CPU);
                if (!_service.IsReady)
                {
                    throw new InvalidOperationException($"Depth worker not ready: {_service.LastError}");
                }

                MpudLog.Log("[MPUD] Depth provider started.");
                return true;
            }
            catch (Exception exception)
            {
                MpudLog.Error($"[MPUD] Failed to initialize depth provider: {exception}");
                DisposeResources();
                enabled = false;
                return false;
            }
        }

        private void InitializeResources()
        {
            _inputBuffer = null;
            _inputWidth = 0;
            _inputHeight = 0;
            _ecsWorld = null;
            _singletonEntity = Entity.Null;
            _lastSubmittedCaptureId = 0;
            _lastWebcamEpoch = -1;
            _submitCount = 0;
            _completedCount = 0;
            _droppedCount = 0;
            _expiredCount = 0;
            _publishedCaptureTimestampUs = -1;
            _hasLoggedOwnershipConflict = false;

            TryGetEntityManager(out _);
        }

        private void DisposeResources()
        {
            if (_service != null)
            {
                _service.Dispose();
                _service = null;
            }

            DisposeQueries();
            _inputBuffer = null;
            _ecsWorld = null;
            _singletonEntity = Entity.Null;
        }

        private void SubmitCapture(long captureId)
        {
            var pixels = _webcamSource.LatestPixels;
            var width = _webcamSource.LatestPixelWidth;
            var height = _webcamSource.LatestPixelHeight;
            if (pixels == null || width <= 0 || height <= 0)
            {
                return;
            }

            var map = DepthSampler.ComputeMap(width, height, TargetMaxPixels, PatchMultiple);
            if (_inputBuffer == null || map.PaddedWidth != _inputWidth || map.PaddedHeight != _inputHeight)
            {
                _inputWidth = map.PaddedWidth;
                _inputHeight = map.PaddedHeight;
                _inputBuffer = new float[3 * _inputWidth * _inputHeight];
            }

            DepthSampler.Preprocess(pixels, width, height, _webcamSource.LatestFlipVertically, _inputBuffer, _inputWidth, _inputHeight, out _);
            if (_service.TrySubmit(_inputBuffer, _inputWidth, _inputHeight, captureId, _webcamSource.LatestCaptureTimestampUs, _webcamSource.CaptureEpoch))
            {
                _lastSubmittedCaptureId = captureId;
                _submitCount++;
            }
        }

        private void ObserveSnapshots(EntityManager entityManager)
        {
            var epoch = _webcamSource.CaptureEpoch;
            var srcWidth = _webcamSource.LatestPixelWidth;
            var srcHeight = _webcamSource.LatestPixelHeight;
            if (_handQuery.CalculateEntityCount() == 1)
            {
                var entity = _handQuery.GetSingletonEntity();
                var status = entityManager.GetComponentData<HandTrackingStatus>(entity);
                if (status.CaptureId != 0 && status.CaptureEpoch == epoch)
                {
                    var buffer = entityManager.GetBuffer<LandmarkElement>(entity);
                    var handCount = Math.Min(status.HandCount, CaptureSnapshotRing.MaxHands);
                    for (var h = 0; h < handCount; h++)
                    {
                        _handedness[h] = h < status.HandednessList.Length ? status.HandednessList[h] : -1;
                        for (var i = 0; i < CaptureSnapshotRing.HandLandmarks; i++)
                        {
                            var index = h * CaptureSnapshotRing.HandLandmarks + i;
                            var x = -1f;
                            var y = -1f;
                            if (index < buffer.Length && buffer[index].HandIndex == h)
                            {
                                x = buffer[index].X;
                                y = buffer[index].Y;
                            }

                            _handXY[(h * CaptureSnapshotRing.HandLandmarks + i) * 2] = x;
                            _handXY[(h * CaptureSnapshotRing.HandLandmarks + i) * 2 + 1] = y;
                        }
                    }

                    _ring.UpsertHand(status.CaptureId, epoch, srcWidth, srcHeight, handCount, _handedness, _handXY,
                        TrackingWriterOwnershipUtil.Read(entityManager, entity));
                }
            }

            if (_poseQuery.CalculateEntityCount() == 1)
            {
                var entity = _poseQuery.GetSingletonEntity();
                var status = entityManager.GetComponentData<PoseTrackingStatus>(entity);
                if (status.CaptureId != 0 && status.CaptureEpoch == epoch)
                {
                    var buffer = entityManager.GetBuffer<PoseLandmarkElement>(entity);
                    var poseCount = status.PoseCount;
                    for (var i = 0; i < CaptureSnapshotRing.PoseLandmarks; i++)
                    {
                        var x = -1f;
                        var y = -1f;
                        if (poseCount == 1 && i < buffer.Length && buffer[i].PoseIndex == 0)
                        {
                            x = buffer[i].X;
                            y = buffer[i].Y;
                        }

                        _poseXY[i * 2] = x;
                        _poseXY[i * 2 + 1] = y;
                    }

                    _ring.UpsertPose(status.CaptureId, epoch, srcWidth, srcHeight, poseCount, _poseXY,
                        TrackingWriterOwnershipUtil.Read(entityManager, entity));
                }
            }
        }

        private void PublishSample(EntityManager entityManager, DepthInferenceService.CompletedMap completed, DepthSettings settings)
        {
            if (completed.CaptureEpoch != _webcamSource.CaptureEpoch)
            {
                _droppedCount++;
                return;
            }

            if (!DepthSampleGate.IsFresh(_webcamSource.CaptureClockUs, completed.CaptureTimestampUs, settings.MaxSampleAgeUs))
            {
                _expiredCount++;
                return;
            }

            if (!_ring.TryGet(completed.CaptureId, completed.CaptureEpoch, out var snapshot))
            {
                _droppedCount++;
                MpudLog.Warning($"[MPUD] Depth result for capture {completed.CaptureId} has no landmark snapshot, dropped.");
                return;
            }

            // 추론 중 소유 기간이 끝났다면 같은 인스턴스가 재획득해도 이전 결과를 게시하지 않는다.
            if (completed.CaptureId == _lastSubmittedCaptureId
                && !TrackingWriterOwnershipUtil.Read(entityManager, _singletonEntity)
                    .Matches(_submittedWriter.Owner, _submittedWriter.Generation))
            {
                _droppedCount++;
                return;
            }

            if (!EnsureOwnership(entityManager))
            {
                _droppedCount++;
                return;
            }

            var map = DepthSampler.ComputeMap(snapshot.SrcWidth, snapshot.SrcHeight, TargetMaxPixels, PatchMultiple);
            var handMask = 0;
            var handBuffer = entityManager.GetBuffer<HandDepthSampleElement>(_singletonEntity);
            if (handBuffer.Length != snapshot.HandCount)
            {
                handBuffer.ResizeUninitialized(snapshot.HandCount);
            }

            for (var h = 0; h < snapshot.HandCount; h++)
            {
                var representative = 0f;
                var valid = SampleTarget(completed, snapshot.HandXY, h * CaptureSnapshotRing.HandLandmarks, CaptureSnapshotRing.HandLandmarks, MinValidHandLandmarks, snapshot.SrcWidth, snapshot.SrcHeight, in map, out representative);
                handBuffer[h] = new HandDepthSampleElement
                {
                    Depth = representative,
                    HandIndex = h,
                    Handedness = snapshot.Handedness[h],
                };
                if (valid)
                {
                    handMask |= 1 << h;
                }
            }

            var poseValid = 0;
            var poseBuffer = entityManager.GetBuffer<PoseDepthSampleElement>(_singletonEntity);
            // 복수 포즈에서 슬롯 0의 인물은 고정되지 않는다. 인원수만 게시한다.
            var singlePose = snapshot.PoseCount == 1;
            var poseSamples = singlePose ? 1 : 0;
            if (poseBuffer.Length != poseSamples)
            {
                poseBuffer.ResizeUninitialized(poseSamples);
            }

            if (singlePose)
            {
                var valid = SampleTarget(completed, snapshot.PoseXY, 0, CaptureSnapshotRing.PoseLandmarks, MinValidPoseLandmarks, snapshot.SrcWidth, snapshot.SrcHeight, in map, out var representative);
                poseBuffer[0] = new PoseDepthSampleElement { Depth = representative, PoseIndex = 0 };
                poseValid = valid ? 1 : 0;
            }

            // 버퍼를 채우는 동안 경계를 넘으면 이전 상태로 새 버퍼를 읽지 못하게 한다.
            if (!DepthSampleGate.IsFresh(_webcamSource.CaptureClockUs, completed.CaptureTimestampUs, settings.MaxSampleAgeUs))
            {
                ClearPublishedSampleIfOwned(entityManager);
                _expiredCount++;
                return;
            }

            entityManager.SetComponentData(_singletonEntity, new DepthSampleStatus
            {
                IsValid = handMask != 0 || poseValid != 0,
                CaptureId = completed.CaptureId,
                CaptureTimestampUs = completed.CaptureTimestampUs,
                CaptureEpoch = completed.CaptureEpoch,
                HandWriter = snapshot.HandWriter.Owner,
                PoseWriter = snapshot.PoseWriter.Owner,
                DepthWriter = OwnerRaw(),
                HandGeneration = snapshot.HandWriter.Generation,
                PoseGeneration = snapshot.PoseWriter.Generation,
                DepthGeneration = entityManager.GetComponentData<TrackingWriterOwnership>(_singletonEntity).Generation,
                HandCount = snapshot.HandCount,
                PoseCount = snapshot.PoseCount,
                HandValidMask = handMask,
                PoseValid = poseValid,
            });
            _publishedCaptureTimestampUs = completed.CaptureTimestampUs;
        }

        private bool SampleTarget(DepthInferenceService.CompletedMap completed, float[] xy, int offset, int count, int minValid, int srcWidth, int srcHeight, in DepthInputMap map, out float representative)
        {
            representative = 0f;
            var valid = 0;
            for (var i = 0; i < count; i++)
            {
                if (DepthSampler.TryMapToDepth(xy[(offset + i) * 2], xy[(offset + i) * 2 + 1], srcWidth, srcHeight, in map, completed.Width, completed.Height, out var dx, out var dy)
                    && DepthSampler.TrySample(completed.Values, completed.Width, completed.Height, dx, dy, out var value))
                {
                    _sampleScratch[valid++] = value;
                }
            }

            return valid >= minValid && DepthSampler.TryMedian(_sampleScratch, valid, out representative);
        }

        private void ClearPublishedSampleIfOwned(EntityManager entityManager)
        {
            if (_publishedCaptureTimestampUs < 0 || _singletonEntity == Entity.Null
                || !entityManager.Exists(_singletonEntity))
            {
                _publishedCaptureTimestampUs = -1;
                return;
            }

            if (TrackingWriterOwnershipUtil.IsOwner(entityManager, _singletonEntity, OwnerRaw()))
            {
                DepthSamplingSingletonUtil.WriteResetEmptyState(entityManager, _singletonEntity);
            }

            _publishedCaptureTimestampUs = -1;
        }

        internal void ValidateBeforeRender(EntityManager entityManager)
        {
            if (_ecsWorld is not { IsCreated: true } || _ecsWorld.EntityManager != entityManager)
            {
                return;
            }

            if (_ecsWorld != World.DefaultGameObjectInjectionWorld
                || _webcamSource == null || _lastWebcamEpoch != _webcamSource.CaptureEpoch)
            {
                ClearPublishedSampleIfOwned(entityManager);
                return;
            }

            ExpirePublishedSample(entityManager, ReadSettings(entityManager));
        }

        private void ExpirePublishedSample(EntityManager entityManager, DepthSettings settings)
        {
            if (_publishedCaptureTimestampUs < 0 || _singletonEntity == Entity.Null
                || !entityManager.Exists(_singletonEntity))
            {
                return;
            }

            var nowUs = _webcamSource.CaptureClockUs;
            if (!DepthSampleGate.IsFresh(nowUs, _publishedCaptureTimestampUs, settings.MaxSampleAgeUs)
                && TrackingWriterOwnershipUtil.IsOwner(entityManager, _singletonEntity, OwnerRaw()))
            {
                DepthSamplingSingletonUtil.WriteResetEmptyState(entityManager, _singletonEntity);
                _publishedCaptureTimestampUs = -1;
                _expiredCount++;
            }
        }

        private DepthSettings ReadSettings(EntityManager entityManager)
        {
            if (_settingsQuery.CalculateEntityCount() == 1)
            {
                return entityManager.GetComponentData<DepthSettings>(_settingsQuery.GetSingletonEntity());
            }

            return DepthSettings.Default;
        }

        private bool EnsureOwnership(EntityManager entityManager)
        {
            var owner = OwnerRaw();
            if (TrackingWriterOwnershipUtil.IsOwner(entityManager, _singletonEntity, owner))
            {
                return true;
            }

            if (TrackingWriterOwnershipUtil.TryAcquire(entityManager, _singletonEntity, owner))
            {
                _hasLoggedOwnershipConflict = false;
                return true;
            }

            if (!_hasLoggedOwnershipConflict)
            {
                _hasLoggedOwnershipConflict = true;
                MpudLog.Warning("[MPUD] Depth 싱글턴이 다른 프로바이더 소유라 기록을 건너뛴다.");
            }

            return false;
        }

        private ulong OwnerRaw() => EntityId.ToULong(GetEntityId());

        private bool TryGetEntityManager(out EntityManager entityManager)
        {
            entityManager = default;

            var defaultWorld = World.DefaultGameObjectInjectionWorld;
            if (defaultWorld is not { IsCreated: true })
            {
                WriteResetStateIfPossible();
                _ecsWorld = null;
                _singletonEntity = Entity.Null;
                DisposeQueries();
                DiscardPendingCapture();
                _publishedCaptureTimestampUs = -1;
                return false;
            }

            if (_ecsWorld == null || _ecsWorld != defaultWorld || !_ecsWorld.IsCreated)
            {
                WriteResetStateIfPossible();
                _ring = null;
                _ecsWorld = defaultWorld;
                _singletonEntity = Entity.Null;
                DisposeQueries();
                _service?.Invalidate();
                _publishedCaptureTimestampUs = -1;
                _lastSubmittedCaptureId = 0;
            }

            entityManager = _ecsWorld.EntityManager;
            EnsureQueries(entityManager);
            if (_singletonEntity == Entity.Null || !entityManager.Exists(_singletonEntity))
            {
                _singletonEntity = DepthSamplingSingletonUtil.GetOrCreateSingleton(entityManager);
                _hasLoggedOwnershipConflict = false;
            }

            return true;
        }

        private void EnsureQueries(EntityManager entityManager)
        {
            if (_queriesCreated)
            {
                return;
            }

            _queryWorld = _ecsWorld;
            _handQuery = entityManager.CreateEntityQuery(typeof(HandTrackingStatus));
            _poseQuery = entityManager.CreateEntityQuery(typeof(PoseTrackingStatus));
            _settingsQuery = entityManager.CreateEntityQuery(typeof(DepthSettings));
            _queriesCreated = true;
        }

        private void DisposeQueries()
        {
            if (!_queriesCreated)
            {
                return;
            }

            _queriesCreated = false;
            // 파괴된 World가 쿼리도 해제하므로 그 핸들을 다시 Dispose하지 않는다.
            if (_queryWorld is { IsCreated: true })
            {
                _handQuery.Dispose();
                _poseQuery.Dispose();
                _settingsQuery.Dispose();
            }

            _queryWorld = null;
            _handQuery = default;
            _poseQuery = default;
            _settingsQuery = default;
        }

        private void WriteResetStateIfPossible()
        {
            if (_ecsWorld is { IsCreated: true } && _singletonEntity != Entity.Null
                && _ecsWorld.EntityManager.Exists(_singletonEntity))
            {
                var owner = OwnerRaw();
                if (!TrackingWriterOwnershipUtil.IsOwner(_ecsWorld.EntityManager, _singletonEntity, owner))
                {
                    return;
                }

                DepthSamplingSingletonUtil.WriteResetEmptyState(_ecsWorld.EntityManager, _singletonEntity);
                TrackingWriterOwnershipUtil.Release(_ecsWorld.EntityManager, _singletonEntity, owner);
            }
        }
    }

    // LateUpdate 이후 만료된 샘플은 렌더의 동일 입력 생략 판정 전에 작성자의 시계로 무효화한다.
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(LandmarkFilterSystem))]
    [UpdateBefore(typeof(LandmarkRenderSystem))]
    internal partial struct DepthSampleExpirySystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
            if (!SystemAPI.TryGetSingletonEntity<DepthSampleStatus>(out var entity)
                || !SystemAPI.GetComponent<DepthSampleStatus>(entity).IsValid
                || !SystemAPI.HasComponent<TrackingWriterOwnership>(entity))
            {
                return;
            }

            var owner = SystemAPI.GetComponent<TrackingWriterOwnership>(entity).Owner;
            if (owner != TrackingWriterOwnershipUtil.Unowned
                && Resources.EntityIdToObject(EntityId.FromULong(owner)) is DepthFrameProvider provider)
            {
                provider.ValidateBeforeRender(state.EntityManager);
            }
        }
    }
}
