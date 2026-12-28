using System;
using System.IO;
using MediaPipeUnityDots.Runtime.Ecs;
using MediaPipeUnityDots.Runtime.Interop;
using MediaPipeUnityDots.Runtime.Tracking;
using MediaPipeUnityDots.Runtime.Models;
using Unity.Entities;
using UnityEngine;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 공유 웹캠 픽셀을 포즈 트래커에 제출하고 결과를 ECS에 푸시하는 런타임 프로바이더.
    /// SimulationSystemGroup이 실행되기 전에 완료 결과를 게시한다.
    /// </summary>
    public sealed class PoseFrameProvider : MonoBehaviour, IPointSource
    {
        private const int LandmarkCapacity = 33;

        [SerializeField]
        private WebcamFrameProvider _webcamSource;
        [SerializeField]
        private bool _publishContinuity;
        [SerializeField]
        private int _numPoses = 1;
        [SerializeField]
        private float _minDetectionConfidence = 0.5f;
        [SerializeField]
        private float _minTrackingConfidence = 0.5f;
        [SerializeField]
        private int _logIntervalFrames = 60;
        [SerializeField]
        private string _modelPath;

        /// <summary>
        /// 추적할 포즈 수. PoseTrackingService와 포인트 스포너가 공유한다.
        /// </summary>
        public int NumPoses => Mathf.Clamp(_numPoses, 1, MpudPoseResult.MaxPoses);
        int IPointSource.MaxTargets => NumPoses;

        private PoseTrackingService _service;
        private MpudNormalizedLandmark[] _landmarkCopyBuffer;
        private World _ecsWorld;
        private Entity _singletonEntity;
        private long _submitCount;
        private bool _retrySubmit;
        private long _lastCopiedTimestamp;
        private bool _hasLoggedOwnershipConflict;

        private void OnEnable()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            if (_webcamSource == null)
            {
                MpudLog.Error("[MPUD] PoseFrameProvider needs WebcamFrameProvider.");
                enabled = false;
                return;
            }

            try
            {
                InitializeResources();
            }
            catch (Exception exception)
            {
                MpudLog.Error($"[MPUD] Failed to initialize pose provider: {exception}");
                DisposeResources();
                enabled = false;
            }
        }

        private void Update()
        {
            _retrySubmit = false;
            if (_service == null)
            {
                return;
            }

            if (_ecsWorld != World.DefaultGameObjectInjectionWorld || _ecsWorld is { IsCreated: false })
            {
                if (_ecsWorld != null)
                {
                    WriteResetStateIfPossible();
                    _service.ResetTracker();
                    _lastCopiedTimestamp = 0;
                }

                TryGetEntityManager(out _);
            }

            if (_ecsWorld == null)
            {
                return;
            }

            var resultStatus = _service.Poll();
            if (resultStatus != TrackingResultStatus.Waiting)
            {
                if (resultStatus == TrackingResultStatus.Success
                    || resultStatus == TrackingResultStatus.NoDetection)
                {
                    if (MpudLog.Enabled && _logIntervalFrames > 0 && _submitCount % _logIntervalFrames == 0)
                    {
                        MpudLog.Log(
                            $"[MPUD] Pose frame #{_service.LatestFrameCount} | Status={resultStatus} | Poses={_service.LatestPoseCount} | Landmarks={_service.LatestLandmarkCount} | ts={_service.LatestTimestampUs}");
                    }
                }

                if (TryGetEntityManager(out var entityManager)
                    && (resultStatus == TrackingResultStatus.Error
                        || resultStatus == TrackingResultStatus.Stale
                        || _service.LatestTimestampUs > _lastCopiedTimestamp)
                    && EnsurePoseOwnership(entityManager))
                {
                    PushLatestSnapshotToEcs(entityManager);
                    _lastCopiedTimestamp = _service.LatestTimestampUs;
                }
            }

            _retrySubmit = resultStatus == TrackingResultStatus.Waiting;
            if (_service.TrySubmitLatest(_webcamSource))
            {
                _retrySubmit = false;
                _submitCount++;
            }
        }

        // Update와 LateUpdate 사이에 추론이 끝나면 같은 캡처를 다시 제출할 수 있다.
        private void LateUpdate()
        {
            if (_retrySubmit && _service != null && _ecsWorld is { IsCreated: true }
                && _ecsWorld == World.DefaultGameObjectInjectionWorld && _service.TrySubmitLatest(_webcamSource, lateRetry: true))
            {
                _submitCount++;
            }
        }

        private void OnDisable()
        {
            WriteResetStateIfPossible();
            DisposeResources();
        }

        private void OnDestroy() => DisposeResources();

        private void InitializeResources()
        {
            if (_service != null)
            {
                return;
            }

            var modelPath = string.IsNullOrWhiteSpace(_modelPath)
                ? ModelPaths.GetPath(TrackingModel.Pose)
                : _modelPath;
            if (!File.Exists(modelPath))
            {
                throw new FileNotFoundException("pose model was not found.", modelPath);
            }
            _service = new PoseTrackingService(modelPath, NumPoses, _minDetectionConfidence, _minTrackingConfidence);
            _landmarkCopyBuffer = new MpudNormalizedLandmark[LandmarkCapacity];
            _ecsWorld = null;
            _singletonEntity = Entity.Null;
            _submitCount = 0;
            _lastCopiedTimestamp = 0;

            TryGetEntityManager(out _);

            MpudLog.Log("[MPUD] Pose provider started.");
        }

        private void DisposeResources()
        {
            if (_service != null)
            {
                _service.Dispose();
                _service = null;
            }

            _landmarkCopyBuffer = null;
            _ecsWorld = null;
            _singletonEntity = Entity.Null;
        }

        public void ResetTracker()
        {
            if (_service == null)
            {
                return;
            }

            _service.ResetTracker();
            _retrySubmit = false;
            _webcamSource.BumpCaptureEpoch();
            _lastCopiedTimestamp = 0;
            if (TryGetEntityManager(out var entityManager) && EnsurePoseOwnership(entityManager))
            {
                PushLatestSnapshotToEcs(entityManager);
            }
        }

        private void PushLatestSnapshotToEcs(EntityManager entityManager)
        {
            if (_service.LatestIsValid)
            {
                WriteValidPolledState(entityManager);
                return;
            }

            PoseTrackingSingletonUtil.WriteInvalidPolledState(
                entityManager,
                _singletonEntity,
                _service.LatestTimestampUs,
                _service.LatestFrameCount,
                _service.LatestCaptureId,
                _service.LatestCaptureTimestampUs,
                _service.LatestCaptureEpoch,
                _service.LatestStatus);
        }

        private void WriteValidPolledState(EntityManager entityManager)
        {
            var poseCount = _service.LatestPoseCount;

            entityManager.SetComponentData(
                _singletonEntity,
                new PoseTrackingStatus
                {
                    IsValid = true,
                    PoseCount = poseCount,
                    LandmarkCount = _service.LatestLandmarkCount,
                    TimestampUs = _service.LatestTimestampUs,
                    FrameCount = _service.LatestFrameCount,
                    CaptureId = _service.LatestCaptureId,
                    CaptureTimestampUs = _service.LatestCaptureTimestampUs,
                    CaptureEpoch = _service.LatestCaptureEpoch,
                    ResultStatus = TrackingResultStatus.Success,
                });

            var landmarks = entityManager.GetBuffer<PoseLandmarkElement>(_singletonEntity);
            if (landmarks.Length != poseCount * LandmarkCapacity)
            {
                landmarks.ResizeUninitialized(poseCount * LandmarkCapacity);
            }

            for (var p = 0; p < poseCount; p++)
            {
                var copiedCount = _service.CopyLatestPoseLandmarksTo(p, _landmarkCopyBuffer);
                for (var i = 0; i < LandmarkCapacity; i++)
                {
                    var bufferIndex = p * LandmarkCapacity + i;
                    if (i < copiedCount)
                    {
                        var source = _landmarkCopyBuffer[i];
                        landmarks[bufferIndex] = new PoseLandmarkElement
                        {
                            X = source.x,
                            Y = source.y,
                            Z = source.z,
                            PoseIndex = p,
                        };
                    }
                    else
                    {
                        landmarks[bufferIndex] = new PoseLandmarkElement { PoseIndex = -1 };
                    }
                }
            }

            var world = entityManager.GetBuffer<PoseWorldLandmarkElement>(_singletonEntity);
            if (world.Length != poseCount * LandmarkCapacity)
            {
                world.ResizeUninitialized(poseCount * LandmarkCapacity);
            }

            for (var p = 0; p < poseCount; p++)
            {
                var worldCount = _service.CopyLatestPoseWorldLandmarksTo(p, _landmarkCopyBuffer);
                for (var i = 0; i < LandmarkCapacity; i++)
                {
                    var bufferIndex = p * LandmarkCapacity + i;
                    if (i < worldCount)
                    {
                        var source = _landmarkCopyBuffer[i];
                        world[bufferIndex] = new PoseWorldLandmarkElement
                        {
                            X = source.x,
                            Y = source.y,
                            Z = source.z,
                            Visibility = source.visibility,
                            PoseIndex = p,
                        };
                    }
                    else
                    {
                        world[bufferIndex] = new PoseWorldLandmarkElement { PoseIndex = -1 };
                    }
                }
            }
            TrackingContinuity.Poses(entityManager, _singletonEntity, _publishContinuity, _webcamSource.PixelHeightOverWidth);
        }

        private bool TryGetEntityManager(out EntityManager entityManager)
        {
            entityManager = default;

            var defaultWorld = World.DefaultGameObjectInjectionWorld;
            if (defaultWorld is not { IsCreated: true })
            {
                _ecsWorld = null;
                _singletonEntity = Entity.Null;
                return false;
            }

            if (_ecsWorld == null || _ecsWorld != defaultWorld || !_ecsWorld.IsCreated)
            {
                _ecsWorld = defaultWorld;
                _singletonEntity = Entity.Null;
            }

            if (_singletonEntity == Entity.Null || !defaultWorld.EntityManager.Exists(_singletonEntity))
            {
                _singletonEntity = PoseTrackingSingletonUtil.GetOrCreateSingleton(defaultWorld.EntityManager);
                _hasLoggedOwnershipConflict = false;
            }

            entityManager = defaultWorld.EntityManager;
            return true;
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

                PoseTrackingSingletonUtil.WriteResetEmptyState(_ecsWorld.EntityManager, _singletonEntity);
                TrackingWriterOwnershipUtil.Release(_ecsWorld.EntityManager, _singletonEntity, owner);
            }
        }

        // 싱글턴 단일 작성자 보장. 다른 프로바이더 소유면 이번 프레임 기록을 건너뛴다.
        private bool EnsurePoseOwnership(EntityManager entityManager)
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
                MpudLog.Warning("[MPUD] Pose 싱글턴이 다른 프로바이더 소유라 기록을 건너뛴다.");
            }

            return false;
        }

        private ulong OwnerRaw() => EntityId.ToULong(GetEntityId());
    }
}
