using Unity.Mathematics;

namespace MediaPipeUnityDots.Runtime.Ecs
{
    public static class ModelWorldMapping
    {
        /// <summary>바로 선 비반전 영상의 Hand/Pose 미터 좌표를 원점 그대로 Unity 로컬 축으로 바꾼다.</summary>
        public static float3 ToUnity(float x, float y, float z) => new float3(x, -y, z);
    }
}
