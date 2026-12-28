using MediaPipeUnityDots.Runtime.Tracking.Filtering;
using Unity.Entities;

namespace MediaPipeUnityDots.Runtime.Ecs
{
    /// <summary>
    /// 1 Euro Filter의 런타임 튜닝 설정 싱글턴 컴포넌트.
    /// UI Toolkit 패널에서 값을 변경하면 이 컴포넌트에 반영되어 렌더 시스템들이 즉시 적용한다.
    /// </summary>
    public struct OneEuroFilterSettings : IComponentData
    {
        internal const float DefaultHandMinCutoff = 0.3f;
        internal const float DefaultBeta = 60f;
        internal const float DefaultZMinCutoff = 0.1f;
        internal const float DefaultZBeta = 40f;

        // 정지 형상의 영상 폭 대비 월드 크기로 미터 단위 속도를 환산한다.
        internal static float WorldBetaScale(LandmarkFilterTracker tracker) => tracker switch
        {
            LandmarkFilterTracker.Hand => 0.61f,
            LandmarkFilterTracker.Pose => 0.37f,
            _ => 1f,
        };

        public int Enabled;

        // 0 = 2D 오버레이(영상 XY 정합), 1 = 3D 형태 보존(평면 XY + 월드 Z 깊이). Face는 2D 폴백.
        public int RenderMode;
        // Hand
        public float HandMinCutoff;
        public float HandBeta;

        // Face
        public float FaceMinCutoff;
        public float FaceBeta;

        // Pose
        public float PoseMinCutoff;
        public float PoseBeta;

        // Common Z & Derivative
        public float ZMinCutoff;
        public float ZBeta;
        public float DerivativeCutoffHz;

        public static OneEuroFilterSettings Default => new()
        {
            Enabled = 1,
            RenderMode = 0,
            HandMinCutoff = DefaultHandMinCutoff,
            HandBeta = DefaultBeta,
            FaceMinCutoff = 0.1f,
            FaceBeta = DefaultBeta,
            PoseMinCutoff = 0.1f,
            PoseBeta = DefaultBeta,
            ZMinCutoff = DefaultZMinCutoff,
            ZBeta = DefaultZBeta,
            DerivativeCutoffHz = 1.0f,
        };
    }
}
