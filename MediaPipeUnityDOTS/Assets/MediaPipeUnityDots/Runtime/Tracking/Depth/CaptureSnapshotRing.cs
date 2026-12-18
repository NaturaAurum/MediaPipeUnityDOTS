using System;
using MediaPipeUnityDots.Runtime.Ecs;

namespace MediaPipeUnityDots.Runtime.Tracking
{
    /// <summary>
    /// 동일 캡처의 Hand/Pose 랜드마크 스냅샷 보관. 깊이 완료 시 캡처 ID+세대로 조회한다.
    /// 배열 슬롯은 영속 ID가 아니므로 슬롯별 handedness도 함께 보관한다.
    /// 깊이 지연을 흡수하도록 약 1초분(32 캡처)을 유지한다.
    /// </summary>
    public sealed class CaptureSnapshotRing
    {
        public const int Capacity = 32;
        public const int MaxHands = 2;
        public const int HandLandmarks = 21;
        public const int PoseLandmarks = 33;

        public struct Snapshot
        {
            public long CaptureId;
            public long CaptureEpoch;
            public int SrcWidth;
            public int SrcHeight;
            internal bool HandObserved;
            internal bool PoseObserved;
            internal TrackingWriterOwnership HandWriter;
            internal TrackingWriterOwnership PoseWriter;
            public int HandCount;
            public int[] Handedness;
            public float[] HandXY;
            public int PoseCount;
            public float[] PoseXY;
        }

        private readonly Snapshot[] _slots = new Snapshot[Capacity];
        private int _next;
        private bool _empty = true;

        public CaptureSnapshotRing()
        {
            for (var i = 0; i < Capacity; i++)
            {
                _slots[i] = new Snapshot
                {
                    Handedness = new int[MaxHands],
                    HandXY = new float[MaxHands * HandLandmarks * 2],
                    PoseXY = new float[PoseLandmarks * 2],
                };
            }
        }

        internal void Clear()
        {
            if (_empty)
            {
                return;
            }

            _empty = true;
            for (var i = 0; i < Capacity; i++)
            {
                _slots[i].CaptureId = 0;
            }

            _next = 0;
        }

        public void Add(long captureId, long captureEpoch, int srcWidth, int srcHeight, int handCount, int[] handedness, float[] handXY, int poseCount, float[] poseXY)
        {
            var slotIndex = -1;
            for (var i = 0; i < Capacity; i++)
            {
                if (_slots[i].CaptureId == captureId && _slots[i].CaptureEpoch == captureEpoch && captureId != 0)
                {
                    slotIndex = i;
                    break;
                }
            }

            if (slotIndex < 0)
            {
                slotIndex = _next;
                _next = (_next + 1) % Capacity;
            }

            var slot = _slots[slotIndex];
            slot.CaptureId = captureId;
            slot.CaptureEpoch = captureEpoch;
            slot.SrcWidth = srcWidth;
            slot.SrcHeight = srcHeight;
            _empty = false;
            slot.HandObserved = true;
            slot.PoseObserved = true;
            slot.HandWriter = default;
            slot.PoseWriter = default;
            slot.HandCount = Math.Max(0, Math.Min(handCount, MaxHands));
            Array.Clear(slot.Handedness, 0, slot.Handedness.Length);
            Array.Clear(slot.HandXY, 0, slot.HandXY.Length);
            if (handedness != null && handXY != null)
            {
                Array.Copy(handedness, slot.Handedness, Math.Min(handedness.Length, slot.Handedness.Length));
                Array.Copy(handXY, slot.HandXY, Math.Min(handXY.Length, slot.HandXY.Length));
            }

            slot.PoseCount = Math.Max(0, poseCount);
            Array.Clear(slot.PoseXY, 0, slot.PoseXY.Length);
            if (poseXY != null)
            {
                Array.Copy(poseXY, slot.PoseXY, Math.Min(poseXY.Length, slot.PoseXY.Length));
            }

            _slots[slotIndex] = slot;
        }

        public void UpsertHand(long captureId, long captureEpoch, int srcWidth, int srcHeight, int handCount, int[] handedness, float[] handXY)
            => UpsertHand(captureId, captureEpoch, srcWidth, srcHeight, handCount, handedness, handXY, default);

        internal void UpsertHand(long captureId, long captureEpoch, int srcWidth, int srcHeight, int handCount, int[] handedness, float[] handXY, TrackingWriterOwnership writer)
        {
            if (captureId == 0)
            {
                return;
            }

            var slotIndex = FindOrAllocate(captureId, captureEpoch, srcWidth, srcHeight);
            var slot = _slots[slotIndex];
            slot.HandObserved = true;
            slot.HandWriter = writer;
            slot.HandCount = Math.Max(0, Math.Min(handCount, MaxHands));
            Array.Clear(slot.Handedness, 0, slot.Handedness.Length);
            Array.Clear(slot.HandXY, 0, slot.HandXY.Length);
            if (handedness != null && handXY != null)
            {
                Array.Copy(handedness, slot.Handedness, Math.Min(handedness.Length, slot.Handedness.Length));
                Array.Copy(handXY, slot.HandXY, Math.Min(handXY.Length, slot.HandXY.Length));
            }

            _slots[slotIndex] = slot;
        }

        public void UpsertPose(long captureId, long captureEpoch, int srcWidth, int srcHeight, int poseCount, float[] poseXY)
            => UpsertPose(captureId, captureEpoch, srcWidth, srcHeight, poseCount, poseXY, default);

        internal void UpsertPose(long captureId, long captureEpoch, int srcWidth, int srcHeight, int poseCount, float[] poseXY, TrackingWriterOwnership writer)
        {
            if (captureId == 0)
            {
                return;
            }

            var slotIndex = FindOrAllocate(captureId, captureEpoch, srcWidth, srcHeight);
            var slot = _slots[slotIndex];
            slot.PoseObserved = true;
            slot.PoseWriter = writer;
            slot.PoseCount = Math.Max(0, poseCount);
            Array.Clear(slot.PoseXY, 0, slot.PoseXY.Length);
            if (poseXY != null)
            {
                Array.Copy(poseXY, slot.PoseXY, Math.Min(poseXY.Length, slot.PoseXY.Length));
            }

            _slots[slotIndex] = slot;
        }

        private int FindOrAllocate(long captureId, long captureEpoch, int srcWidth, int srcHeight)
        {
            for (var i = 0; i < Capacity; i++)
            {
                if (_slots[i].CaptureId == captureId && _slots[i].CaptureEpoch == captureEpoch)
                {
                    return i;
                }
            }

            var slotIndex = _next;
            _next = (_next + 1) % Capacity;
            _empty = false;
            _slots[slotIndex] = new Snapshot
            {
                CaptureId = captureId,
                CaptureEpoch = captureEpoch,
                SrcWidth = srcWidth,
                SrcHeight = srcHeight,
                Handedness = _slots[slotIndex].Handedness,
                HandXY = _slots[slotIndex].HandXY,
                PoseXY = _slots[slotIndex].PoseXY,
            };
            Array.Clear(_slots[slotIndex].Handedness, 0, _slots[slotIndex].Handedness.Length);
            Array.Clear(_slots[slotIndex].HandXY, 0, _slots[slotIndex].HandXY.Length);
            Array.Clear(_slots[slotIndex].PoseXY, 0, _slots[slotIndex].PoseXY.Length);
            return slotIndex;
        }

        public bool TryGet(long captureId, long captureEpoch, out Snapshot snapshot)
        {
            for (var i = 0; i < Capacity; i++)
            {
                if (_slots[i].CaptureId == captureId && _slots[i].CaptureEpoch == captureEpoch && captureId != 0)
                {
                    snapshot = _slots[i];
                    return true;
                }
            }

            snapshot = default;
            return false;
        }
    }
}
