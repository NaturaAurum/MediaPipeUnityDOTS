using MediaPipeUnityDots.Runtime.Ecs;
using NUnit.Framework;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace MediaPipeUnityDots.Tests.EditMode
{
    public sealed class ModelWorldMappingTests
    {
        [Test]
        public void FacingCamera_LeftArmReachesTowardCamera()
        {
            var hips = ModelWorldMapping.ToUnity(0, 0, 0);
            var leftShoulder = ModelWorldMapping.ToUnity(0.2f, -0.5f, 0);
            var rightShoulder = ModelWorldMapping.ToUnity(-0.2f, -0.5f, 0);
            var wrist = ModelWorldMapping.ToUnity(0.2f, -0.5f, -0.6f);
            var heel = ModelWorldMapping.ToUnity(0.1f, 0.9f, 0.1f);

            Assert.That(hips, Is.EqualTo(float3.zero));
            Assert.That(leftShoulder.x, Is.GreaterThan(rightShoulder.x));
            Assert.That(leftShoulder.y, Is.GreaterThan(hips.y));
            Assert.That(heel.y, Is.LessThan(hips.y));
            Assert.That(wrist.z, Is.LessThan(hips.z));
            Assert.That(heel.z, Is.GreaterThan(hips.z));
            Assert.That(math.distance(leftShoulder, rightShoulder), Is.EqualTo(0.4f).Within(1e-6f));
        }

        [Test]
        public void RightPalmFacingCamera_ThumbIsOnImageLeftAndBentTowardCamera()
        {
            var wrist = ModelWorldMapping.ToUnity(0, 0.08f, 0);
            var index = ModelWorldMapping.ToUnity(-0.03f, -0.04f, 0);
            var pinky = ModelWorldMapping.ToUnity(0.03f, -0.04f, 0);
            var thumb = ModelWorldMapping.ToUnity(-0.07f, 0, -0.03f);

            Assert.That(thumb.x, Is.LessThan(index.x));
            var palmNormal = math.cross(index - wrist, pinky - wrist);
            Assert.That(math.dot(palmNormal, thumb - wrist), Is.Positive);
            Assert.That(math.distance(index, thumb), Is.EqualTo(math.sqrt(0.0041f)).Within(1e-6f));
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct ConvertJob : IJob
        {
            public NativeArray<float3> Result;

            public void Execute()
            {
                var managed = false;
                MarkManaged(ref managed);
                Result[0] = managed ? float3.zero : ModelWorldMapping.ToUnity(0.2f, -0.5f, -0.6f);
            }

            [BurstDiscard]
            private static void MarkManaged(ref bool managed) => managed = true;
        }

        [Test]
        public void BurstJob_ReturnsRaisedLeftWristWithoutManagedFallback()
        {
            using var result = new NativeArray<float3>(1, Allocator.TempJob);
            new ConvertJob { Result = result }.Schedule().Complete();
            Assert.That(result[0], Is.EqualTo(new float3(0.2f, 0.5f, -0.6f)));
        }
    }
}
