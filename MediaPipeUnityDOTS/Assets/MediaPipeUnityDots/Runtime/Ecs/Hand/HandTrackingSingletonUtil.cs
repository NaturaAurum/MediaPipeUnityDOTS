using MediaPipeUnityDots.Runtime.Tracking;
using System;
using Unity.Entities;

namespace MediaPipeUnityDots.Runtime.Ecs
{
    public static class HandTrackingSingletonUtil
    {
        public static Entity GetOrCreateSingleton(EntityManager entityManager)
        {
            var singletonQuery = entityManager.CreateEntityQuery(typeof(HandTrackingStatus));
            try
            {
                var entityCount = singletonQuery.CalculateEntityCount();
                if (entityCount == 0)
                {
                    var entity = entityManager.CreateEntity();
                    entityManager.AddComponentData(entity, CreateEmptyStatus(0L, 0L));
                    entityManager.AddBuffer<LandmarkElement>(entity);
                    entityManager.AddBuffer<HandWorldLandmarkElement>(entity);
                    TrackingWriterOwnershipUtil.EnsureExists(entityManager, entity);
                    return entity;
                }

                if (entityCount == 1)
                {
                    var entity = singletonQuery.GetSingletonEntity();
                    if (!entityManager.HasBuffer<LandmarkElement>(entity))
                    {
                        entityManager.AddBuffer<LandmarkElement>(entity);
                    }

                    if (!entityManager.HasBuffer<HandWorldLandmarkElement>(entity))
                    {
                        entityManager.AddBuffer<HandWorldLandmarkElement>(entity);
                    }
                    TrackingWriterOwnershipUtil.EnsureExists(entityManager, entity);

                    return entity;
                }

                throw new InvalidOperationException("[MPUD ECS] Expected 0 or 1 HandTrackingStatus singleton entity.");
            }
            finally
            {
                singletonQuery.Dispose();
            }
        }

        public static void WriteInvalidPolledState(
            EntityManager entityManager,
            Entity entity,
            long timestampUs,
            long frameCount,
            long captureId,
            long captureTimestampUs,
            long captureEpoch,
            TrackingResultStatus resultStatus = TrackingResultStatus.NoDetection)
        {
            var status = CreateEmptyStatus(timestampUs, frameCount);
            status.CaptureId = captureId;
            status.CaptureTimestampUs = captureTimestampUs;
            status.CaptureEpoch = captureEpoch;
            status.ResultStatus = resultStatus;
            TrackingContinuity.Clear(entityManager, entity);
            entityManager.SetComponentData(entity, status);
            entityManager.GetBuffer<LandmarkElement>(entity).Clear();
            entityManager.GetBuffer<HandWorldLandmarkElement>(entity).Clear();
        }

        public static void WriteResetEmptyState(EntityManager entityManager, Entity entity)
        {
            var status = CreateEmptyStatus(0L, 0L);
            status.ResultStatus = TrackingResultStatus.Reset;
            TrackingContinuity.Clear(entityManager, entity);
            entityManager.SetComponentData(entity, status);
            entityManager.GetBuffer<LandmarkElement>(entity).Clear();
            entityManager.GetBuffer<HandWorldLandmarkElement>(entity).Clear();
        }

        private static HandTrackingStatus CreateEmptyStatus(long timestampUs, long frameCount)
        {
            return new HandTrackingStatus
            {
                IsValid = false,
                Handedness = -1,
                Score = 0f,
                LandmarkCount = 0,
                TimestampUs = timestampUs,
                FrameCount = frameCount,
                ResultStatus = TrackingResultStatus.Waiting,
            };
        }
    }
}
