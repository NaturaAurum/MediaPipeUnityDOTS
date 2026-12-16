using System.Collections;
using System.Reflection;
using System.Threading;
using MediaPipeUnityDots.Runtime.Models;
using MediaPipeUnityDots.Runtime.Tracking;
using NUnit.Framework;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MediaPipeUnityDots.Tests.EditMode
{
    /// <summary>
    /// P0 스파이크: Sentis 모델 import·스케줄·비동기 리드백 경로 검증 (CPU, 140px).
    /// 모델이 없으면 다운로드 메뉴 안내 후 Ignore한다.
    /// </summary>
    public sealed class DepthSpikeTests
    {
        private const int SpikeSize = 140;

        [UnityTest]
        public IEnumerator Reuse_PreservesCaptureAndMapUntilNextResult(
            [Values(BackendType.CPU, BackendType.GPUCompute)] BackendType backend)
        {
            if (backend == BackendType.GPUCompute &&
                (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback))
            {
                Assert.Ignore("GPUCompute 비동기 리드백을 지원하지 않습니다.");
            }

            var asset = AssetDatabase.LoadAssetAtPath<ModelAsset>(ModelPaths.DepthAssetPath);
            if (asset == null)
            {
                Assert.Ignore("Depth 모델을 먼저 받으세요.");
            }

            using var service = new DepthInferenceService(asset, backend);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(DepthInferenceService);
            var inputField = type.GetField("_inputTensor", flags);
            var input = new float[3 * SpikeSize * SpikeSize];
            DepthInferenceService.CompletedMap map = default;

            IEnumerator Drain(bool publish)
            {
                var deadline = System.DateTime.UtcNow.AddSeconds(90);
                while (service.IsBusy)
                {
                    Assert.Less(System.DateTime.UtcNow, deadline);
                    if (service.TryTakeCompleted(out map))
                    {
                        Assert.IsTrue(publish);
                        yield break;
                    }

                    yield return null;
                }

                Assert.IsFalse(publish);
            }

            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 1, 1000, 1));
            var tensor = (Tensor<float>)inputField.GetValue(service);
            yield return Drain(true);
            var first = map.Values;
            var sample = first[0];

            System.Array.Fill(input, 1f);
            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 2, 2000, 1));
            service.Invalidate();
            Assert.IsFalse(service.TrySubmit(input, SpikeSize, SpikeSize, 3, 3000, 2));
            yield return Drain(false);
            Assert.AreEqual(sample, first[0]);
            Assert.AreEqual(1, service.CompletedCount);

            System.Array.Clear(input, 0, input.Length);
            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 3, 3000, 2));
            System.Array.Fill(input, 1f);
            Assert.AreSame(tensor, inputField.GetValue(service));
            Assert.AreEqual(sample, first[0]);
            yield return Drain(true);
            Assert.AreSame(first, map.Values);
            Assert.AreEqual(sample, map.Values[0], 0.0001f);
            Assert.AreEqual(3, map.CaptureId);
            Assert.AreEqual(3000, map.CaptureTimestampUs);
            Assert.AreEqual(2, map.CaptureEpoch);

            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 4, 4000, 2));
            yield return Drain(true);
            Assert.AreNotEqual(sample, map.Values[0]);
            var latest = map.Values[0];

            System.Array.Clear(input, 0, input.Length);
            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 5, 5000, 2));
            var worker = (Worker)type.GetField("_worker", flags).GetValue(service);
            var output = worker.PeekOutput();
            var timeout = System.DateTime.UtcNow.AddSeconds(90);
            while (!output.IsReadbackRequestDone())
            {
                Assert.Less(System.DateTime.UtcNow, timeout);
                yield return null;
            }

            // CPU에는 만료되는 GPU 요청이 없으므로 완료 후 실패 처리 경로를 직접 실행한다.
            if (backend == BackendType.CPU)
            {
                type.GetMethod("FailReadback", flags).Invoke(service, new object[] { "테스트" });
            }
            else
            {
                var expiry = System.DateTime.UtcNow.AddMilliseconds(600);
                do
                {
                    yield return null;
                } while (System.DateTime.UtcNow < expiry);
                Assert.IsFalse(service.TryTakeCompleted(out _));
            }

            Assert.AreEqual(1, service.ReadbackFailures);
            Assert.IsFalse(service.IsBusy);
            Assert.IsNull(tensor.dataOnBackend);
            Assert.AreEqual(latest, map.Values[0]);

            const int size = 112;
            Assert.IsTrue(service.TrySubmit(new float[3 * size * size], size, size, 6, 6000, 3));
            yield return Drain(true);
            Assert.AreEqual(size, map.Width);
            Assert.AreEqual(size, map.Height);
            Assert.AreEqual(size * size, map.Values.Length);
            Assert.AreEqual(0, service.ReadbackFailures);
            var resized = (Tensor<float>)inputField.GetValue(service);
            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 7, 7000, 3));
            Assert.IsNull(resized.dataOnBackend);
            var pending = (Tensor<float>)inputField.GetValue(service);
            service.Dispose();
            Assert.IsNull(pending.dataOnBackend);
            Assert.IsFalse(service.IsBusy);
        }

        [Test]
        public void ImportScheduleReadback_ProducesFiniteVaryingMap()
        {
            var asset = AssetDatabase.LoadAssetAtPath<ModelAsset>(
                ModelPaths.DepthAssetPath);
            if (asset == null)
            {
                Assert.Ignore("Run MediaPipe/Download Depth Model (DA-V2 Small) first.");
            }

            using var service = new DepthInferenceService(asset, BackendType.CPU);
            Assert.IsTrue(service.IsReady, $"worker not ready: {service.LastError}");

            var input = new float[3 * SpikeSize * SpikeSize];
            for (var y = 0; y < SpikeSize; y++)
            {
                for (var x = 0; x < SpikeSize; x++)
                {
                    var v = (x + y) / (float)(2 * SpikeSize);
                    input[y * SpikeSize + x] = (v - 0.485f) / 0.229f;
                    input[SpikeSize * SpikeSize + y * SpikeSize + x] = (v - 0.456f) / 0.224f;
                    input[2 * SpikeSize * SpikeSize + y * SpikeSize + x] = (v - 0.406f) / 0.225f;
                }
            }

            Assert.IsTrue(service.TrySubmit(input, SpikeSize, SpikeSize, 7L, 7000L, 1L));
            Assert.IsFalse(service.TrySubmit(input, SpikeSize, SpikeSize, 8L, 8000L, 1L), "single flight only");

            var completed = false;
            var deadline = System.DateTime.UtcNow.AddMinutes(10);
            while (System.DateTime.UtcNow < deadline)
            {
                if (service.TryTakeCompleted(out var map))
                {
                    Assert.AreEqual(7L, map.CaptureId);
                    Assert.AreEqual(SpikeSize, map.Width);
                    Assert.AreEqual(SpikeSize, map.Height);
                    var min = float.MaxValue;
                    var max = float.MinValue;
                    foreach (var value in map.Values)
                    {
                        Assert.IsFalse(float.IsNaN(value) || float.IsInfinity(value));
                        min = Mathf.Min(min, value);
                        max = Mathf.Max(max, value);
                    }

                    Assert.Greater(max - min, 0f, "gradient input must produce varying depth");
                    completed = true;
                    break;
                }

                Thread.Sleep(50);
            }

            Assert.IsTrue(completed, "readback did not complete in 10 minutes");
            Assert.AreEqual(1L, service.CompletedCount);
        }
    }
}
