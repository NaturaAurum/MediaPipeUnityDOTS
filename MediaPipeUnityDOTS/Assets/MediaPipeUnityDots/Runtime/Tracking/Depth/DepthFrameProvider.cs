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
        private TrackingWriterOwnership _submittedHand;
        private TrackingWriterOwnership _submittedPose;
        private long _lastPublishedId;
        private struct Pending
        {
            public DepthInferenceService.CompletedMap Map;
            public TrackingWriterOwnership Depth;
            public TrackingWriterOwnership Hand;
            public TrackingWriterOwnership Pose;
            public bool HandFailed;
            public bool PoseFailed;
        }

        private readonly Pending[] _pending = new Pending[CaptureSnapshotRing.Capacity];
        private int _pendingCount;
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
                ResetMatches();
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
                ResetMatches();
                _service.Invalidate();
                ClearPublishedSampleIfOwned(entityManager);
                _lastSubmittedCaptureId = 0;
                _lastWebcamEpoch = webcamEpoch;
            }

            _ring ??= new CaptureSnapshotRing();
            ObserveSnapshots(entityManager);
            ExpirePublishedSample(entityManager, settings);
            RetryPending(entityManager, settings);
            var captureId = _webcamSource.LatestCaptureId;
            if (captureId != 0 && captureId != _lastSubmittedCaptureId && !_service.IsBusy && EnsureOwnership(entityManager))
            {
                _submittedWriter = TrackingWriterOwnershipUtil.Read(entityManager, _singletonEntity);
                _submittedHand = ReadWriter(entityManager, _handQuery);
                _submittedPose = ReadWriter(entityManager, _poseQuery);
                SubmitCapture(captureId);
            }

            if (_service.IsDiscardPending)
            {
                DiscardPendingCapture();
            }
            else if (_service.TryTakeCompleted(out var completed))
            {
                _completedCount++;
                _service.ReuseOutput(PublishSample(entityManager, completed, settings));
                if (MpudLog.Enabled && _logIntervalFrames > 0 && _completedCount % _logIntervalFrames == 0)
                {
                    MpudLog.Log($"[MPUD] Depth #{_completedCount} | latency={completed.LatencyMs:F1}ms dropped={_droppedCount} expired={_expiredCount} rbFails={_service.ReadbackFailures}");
                }
            }
        }

        private static TrackingWriterOwnership ReadWriter(EntityManager manager, EntityQuery query)
            => query.CalculateEntityCount() == 1
                ? TrackingWriterOwnershipUtil.Read(manager, query.GetSingletonEntity())
                : default;

        private void ResetMatches()
        {
            _pendingCount = 0;
            _lastPublishedId = 0;
            _ring?.Clear();
        }

        private void RemovePending(int index)
        {
            var free = _pending[index];
            _pendingCount--;
            Array.Copy(_pending, index + 1, _pending, index, _pendingCount - index);
            _pending[_pendingCount] = free;
        }

        private void RetryPending(EntityManager entityManager, DepthSettings settings)
        {
            for (var i = 0; i < _pendingCount;)
            {
                if (TryFinish(entityManager, ref _pending[i], settings))
                {
                    RemovePending(i);
                }
                else
                {
                    i++;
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
            _ring = null;
            ResetMatches();
            Array.Clear(_pending, 0, _pending.Length);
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

        // 다음 회수에서 덮어도 되는 배열만 추론 서비스에 돌려준다.
        private float[] PublishSample(EntityManager entityManager, DepthInferenceService.CompletedMap completed, DepthSettings settings)
        {
            var pending = new Pending
            {
                Map = completed,
                Depth = _submittedWriter,
                Hand = _submittedHand,
                Pose = _submittedPose,
            };
            if (TryFinish(entityManager, ref pending, settings))
            {
                return completed.Values;
            }

            for (var i = 0; i < _pendingCount; i++)
            {
                if (_pending[i].Map.CaptureId == completed.CaptureId)
                {
                    return completed.Values;
                }
            }

            if (_pendingCount == _pending.Length)
            {
                RemovePending(0);
                _droppedCount++;
            }

            var buffer = _pending[_pendingCount].Map.Values;
            _pending[_pendingCount++] = pending;
            return buffer;
        }

        // 최초 검출 때 처음 소유권을 얻는 스트림은 허용하되 재획득은 구별한다.
        private static bool SameWriter(TrackingWriterOwnership submitted, TrackingWriterOwnership observed)
            => observed.Matches(submitted.Owner, submitted.Generation)
                || (submitted.Owner == 0 && observed.Owner != 0 && observed.Generation == submitted.Generation + 1);

        private static bool CanArrive(EntityManager manager, EntityQuery query, TrackingWriterOwnership submitted)
            => query.CalculateEntityCount() == 1
                && SameWriter(submitted, TrackingWriterOwnershipUtil.Read(manager, query.GetSingletonEntity()));

        private bool TryFinish(EntityManager entityManager, ref Pending pending, DepthSettings settings)
        {
            var completed = pending.Map;
            if (completed.CaptureEpoch != _webcamSource.CaptureEpoch || completed.CaptureId <= _lastPublishedId
                || !TrackingWriterOwnershipUtil.Read(entityManager, _singletonEntity)
                    .Matches(pending.Depth.Owner, pending.Depth.Generation))
            {
                _droppedCount++;
                return true;
            }

            if (!DepthSampleGate.IsFresh(_webcamSource.CaptureClockUs, completed.CaptureTimestampUs, settings.MaxSampleAgeUs))
            {
                _expiredCount++;
                return true;
            }

            if (!_ring.TryGet(completed.CaptureId, completed.CaptureEpoch, out var snapshot))
            {
                return false;
            }

            if (!SameWriter(pending.Hand, snapshot.HandWriter))
            {
                snapshot.HandCount = 0;
            }

            if (!SameWriter(pending.Pose, snapshot.PoseWriter))
            {
                snapshot.PoseCount = 0;
            }

            // 같은 캡처에서 이미 실패한 스트림은 반대쪽을 기다리는 동안 다시 샘플링하지 않는다.
            // 렌더러와 동일하게 깊이 유효점 수와 무관하게 두 슬롯의 분류부터 확인한다.
            var duplicateHands = snapshot.HandCount == 2 && snapshot.Handedness[0] == snapshot.Handedness[1];
            var sampleHands = snapshot.HandCount > 0 && !duplicateHands && !pending.HandFailed;
            var samplePose = snapshot.PoseCount == 1 && !pending.PoseFailed;
            var handMask = 0;
            Span<float> depths = stackalloc float[CaptureSnapshotRing.MaxHands];
            depths.Clear();
            var poseDepth = 0f;
            var poseValid = 0;
            if (sampleHands || samplePose)
            {
                var map = DepthSampler.ComputeMap(snapshot.SrcWidth, snapshot.SrcHeight, TargetMaxPixels, PatchMultiple);
                if (sampleHands)
                {
                    for (var h = 0; h < snapshot.HandCount; h++)
                    {
                        if (SampleTarget(completed, snapshot.HandXY, h * CaptureSnapshotRing.HandLandmarks, CaptureSnapshotRing.HandLandmarks,
                            MinValidHandLandmarks, snapshot.SrcWidth, snapshot.SrcHeight, in map, out depths[h]))
                        {
                            handMask |= 1 << h;
                        }
                    }

                    pending.HandFailed = handMask == 0;
                }

                if (samplePose)
                {
                    poseValid = SampleTarget(completed, snapshot.PoseXY, 0, CaptureSnapshotRing.PoseLandmarks,
                        MinValidPoseLandmarks, snapshot.SrcWidth, snapshot.SrcHeight, in map, out poseDepth) ? 1 : 0;
                    pending.PoseFailed = poseValid == 0;
                }
            }

            if (handMask == 0 && poseValid == 0)
            {
                if ((!snapshot.HandObserved && CanArrive(entityManager, _handQuery, pending.Hand))
                    || (!snapshot.PoseObserved && CanArrive(entityManager, _poseQuery, pending.Pose)))
                {
                    return false;
                }

                _droppedCount++;
                return true;
            }

            if (!EnsureOwnership(entityManager))
            {
                _droppedCount++;
                return true;
            }

            // 게시가 확정되기 전에는 소비자가 읽는 이전 버퍼를 건드리지 않는다.
            if (!DepthSampleGate.IsFresh(_webcamSource.CaptureClockUs, completed.CaptureTimestampUs, settings.MaxSampleAgeUs))
            {
                _expiredCount++;
                return true;
            }

            var handBuffer = entityManager.GetBuffer<HandDepthSampleElement>(_singletonEntity);
            if (handBuffer.Length != snapshot.HandCount)
            {
                handBuffer.ResizeUninitialized(snapshot.HandCount);
            }

            for (var h = 0; h < snapshot.HandCount; h++)
            {
                handBuffer[h] = new HandDepthSampleElement
                {
                    Depth = depths[h],
                    HandIndex = h,
                    Handedness = snapshot.Handedness[h],
                };
            }

            var poseBuffer = entityManager.GetBuffer<PoseDepthSampleElement>(_singletonEntity);
            // 복수 포즈에서 슬롯 0의 인물은 고정되지 않는다. 인원수만 게시한다.
            var poseSamples = snapshot.PoseCount == 1 ? 1 : 0;
            if (poseBuffer.Length != poseSamples)
            {
                poseBuffer.ResizeUninitialized(poseSamples);
            }

            if (poseSamples != 0)
            {
                poseBuffer[0] = new PoseDepthSampleElement { Depth = poseDepth, PoseIndex = 0 };
            }

            if (!DepthSampleGate.IsFresh(_webcamSource.CaptureClockUs, completed.CaptureTimestampUs, settings.MaxSampleAgeUs))
            {
                ClearPublishedSampleIfOwned(entityManager);
                _expiredCount++;
                return true;
            }

            entityManager.SetComponentData(_singletonEntity, new DepthSampleStatus
            {
                IsValid = true,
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
            _lastPublishedId = completed.CaptureId;
            return true;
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
                ResetMatches();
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
                ResetMatches();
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
                if (_singletonEntity != Entity.Null)
                {
                    ResetMatches();
                    _service?.Invalidate();
                }

                _singletonEntity = DepthSamplingSingletonUtil.GetOrCreateSingleton(entityManager);
                _submittedWriter = TrackingWriterOwnershipUtil.Read(entityManager, _singletonEntity);
                _submittedHand = default;
                _submittedPose = default;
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
