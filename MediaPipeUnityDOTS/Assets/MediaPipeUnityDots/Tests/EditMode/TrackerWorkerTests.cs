using System;
using System.Collections.Generic;
using System.Threading;
using MediaPipeUnityDots.Runtime.Tracking;
using NUnit.Framework;
using UnityEngine;

namespace MediaPipeUnityDots.Tests.EditMode
{
    /// <summary>
    /// tracker 워커 수명주기 검증. fake 본체로 네이티브 없이 수행한다.
    /// </summary>
    public sealed class TrackerWorkerTests
    {
        private const int WaitTimeoutMs = 5000;

        public struct FakeResult
        {
            public int Value;
        }

        private sealed class FakeBody : ITrackerWorkerBody<FakeResult>
        {
            private readonly object _sync = new();
            private readonly List<string> _calls = new();
            private readonly HashSet<int> _threads = new();
            private int _concurrent;
            private int _maxConcurrent;
            private int _createThreadId;
            private int _invokeThreadId;
            private int _destroyThreadId;

            public ManualResetEventSlim InvokeEntered = new(false);
            public ManualResetEventSlim InvokeRelease = new(true);
            public ManualResetEventSlim InvokeExited = new(false);
            public ManualResetEventSlim ResetEntered = new(false);
            public ManualResetEventSlim ResetRelease = new(true);
            public ManualResetEventSlim ResetExited = new(false);
            public ManualResetEventSlim DestroyEntered = new(false);
            public ManualResetEventSlim DestroyExited = new(false);
            public Func<TrackerWorkItem, int> ValueOf = item => (int)item.Stamp.CaptureId;
            public bool Ok = true;
            public string Error;
            public Action OnCreate;
            public bool FailCreate;
            public bool FailReset;
            public bool FailDestroy;

            public IReadOnlyList<string> Calls
            {
                get { lock (_sync) { return _calls.ToArray(); } }
            }

            public int WorkerThreadCount
            {
                get { lock (_sync) { return _threads.Count; } }
            }

            public int CreateThreadId
            {
                get { lock (_sync) { return _createThreadId; } }
            }

            public int InvokeThreadId
            {
                get { lock (_sync) { return _invokeThreadId; } }
            }

            public int DestroyThreadId
            {
                get { lock (_sync) { return _destroyThreadId; } }
            }

            public bool RanOffMainThread(int mainId)
            {
                lock (_sync)
                {
                    foreach (var id in _threads)
                    {
                        if (id != mainId)
                        {
                            return true;
                        }
                    }

                    return false;
                }
            }

            public int MaxConcurrent
            {
                get { lock (_sync) { return _maxConcurrent; } }
            }

            private void RecordCall(string call)
            {
                lock (_sync)
                {
                    _calls.Add(call);
                    _threads.Add(Thread.CurrentThread.ManagedThreadId);
                }
            }

            public void Create()
            {
                RecordCall("create");
                lock (_sync)
                {
                    _createThreadId = Thread.CurrentThread.ManagedThreadId;
                }

                OnCreate?.Invoke();
                if (FailCreate)
                {
                    throw new InvalidOperationException("boom-create");
                }
            }

            public bool Invoke(in TrackerWorkItem item, out FakeResult completed, out string error)
            {
                RecordCall($"invoke:{item.Stamp.CaptureId}");
                lock (_sync)
                {
                    _invokeThreadId = Thread.CurrentThread.ManagedThreadId;
                    _concurrent++;
                    if (_concurrent > _maxConcurrent)
                    {
                        _maxConcurrent = _concurrent;
                    }
                }

                try
                {
                    InvokeEntered.Set();
                    InvokeRelease.Wait();
                    completed = new FakeResult { Value = ValueOf(item) };
                    error = Error;
                    return Ok;
                }
                finally
                {
                    lock (_sync)
                    {
                        _concurrent--;
                    }

                    InvokeExited.Set();
                }
            }

            public void ResetBody()
            {
                RecordCall("reset");
                ResetEntered.Set();
                ResetRelease.Wait();
                ResetExited.Set();

                if (FailReset)
                {
                    throw new InvalidOperationException("boom-reset");
                }
            }

            public void Destroy()
            {
                RecordCall("destroy");
                lock (_sync)
                {
                    _destroyThreadId = Thread.CurrentThread.ManagedThreadId;
                }

                DestroyEntered.Set();
                try
                {
                    if (FailDestroy)
                    {
                        throw new InvalidOperationException("boom-destroy");
                    }
                }
                finally
                {
                    DestroyExited.Set();
                }
            }
        }

        private static TrackerWorkItem Item(long id)
        {
            return new TrackerWorkItem
            {
                Stamp = new CaptureStamp(id, id * 1000L, 1L),
                Pixels = new Color32[4],
                Width = 2,
                Height = 2,
                FlipVertically = false,
                SubmitTimestampUs = id * 1000L,
            };
        }

        private static int IndexOf(IReadOnlyList<string> calls, string call)
        {
            for (var i = 0; i < calls.Count; i++)
            {
                if (calls[i] == call)
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool WaitFor(Func<bool> condition, int timeoutMs = WaitTimeoutMs)
        {
            return SpinWait.SpinUntil(condition, timeoutMs);
        }

        [Test]
        public void SubmitTake_RunsOnWorkerThread_DeliversOnce()
        {
            var mainId = Environment.CurrentManagedThreadId;
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("test", body);
            Assert.IsTrue(worker.TrySubmit(Item(7L)));
            TrackerWorker<FakeResult>.Completion taken = default;
            Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "completion was not delivered");
            Assert.IsTrue(taken.Ok);
            Assert.AreEqual(7, taken.Result.Value);
            Assert.AreEqual(7L, taken.Stamp.CaptureId);
            Assert.IsFalse(worker.TryTake(out _), "single delivery");
            Assert.IsTrue(body.RanOffMainThread(mainId));
            Assert.LessOrEqual(body.MaxConcurrent, 1);
        }

        [Test]
        public void SustainedOverload_SuppressesBufferingUntilTwoFastResults()
        {
            var pressure = new TrackerWorker<FakeResult>.BufferPressure();
            void Observe(long id, long workUs) => pressure.Observe(new CaptureStamp(id, id * 33333L, 1), workUs);

            Observe(1, 30000);
            Observe(2, 100000);
            Observe(3, 100000);
            Assert.IsTrue(pressure.Suppressed);
            Observe(6, 100000);
            Observe(9, 100000);
            Assert.IsTrue(pressure.Suppressed, "건너뛴 캡처를 긴 캡처 간격으로 오인하면 안 된다.");
            Observe(12, 30000);
            Assert.IsTrue(pressure.Suppressed);
            Observe(13, 30000);
            Assert.IsFalse(pressure.Suppressed);
        }

        [Test]
        public void TransientOverrun_KeepsNextCaptureAvailable()
        {
            var pressure = new TrackerWorker<FakeResult>.BufferPressure();
            pressure.Observe(new CaptureStamp(1, 33333, 1), 30000);
            pressure.Observe(new CaptureStamp(2, 66666, 1), 50000);
            Assert.IsFalse(pressure.Suppressed);
            pressure.Observe(new CaptureStamp(3, 99999, 1), 30000);
            pressure.Observe(new CaptureStamp(4, 133332, 1), 50000);
            Assert.IsFalse(pressure.Suppressed);
        }

        [Test]
        public void BufferPressure_BoundaryJitterDoesNotToggleAdmission()
        {
            var pressure = new TrackerWorker<FakeResult>.BufferPressure();
            for (var id = 1; id <= 20; id++)
            {
                var workUs = id == 10 || id % 2 == 1 ? 42000 : 41000;
                pressure.Observe(new CaptureStamp(id, id * 33333L, 1), workUs);
                Assert.AreEqual(id >= 10, pressure.Suppressed, $"capture {id}");
            }

            pressure.Observe(new CaptureStamp(1, 33333, 2), 50000);
            Assert.IsFalse(pressure.Suppressed);
        }

        [Test]
        public void BufferedOverload_RejectsWhileBusyUntilResetRestoresBuffering()
        {
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("buffered", body, bufferNext: true);

            void StartBlocked(int id)
            {
                body.InvokeEntered.Reset();
                body.InvokeRelease.Reset();
                Assert.IsTrue(worker.TrySubmit(Item(id)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs));
            }

            void Take(int id)
            {
                TrackerWorker<FakeResult>.Completion result = default;
                Assert.IsTrue(WaitFor(() => worker.TryTake(out result)));
                Assert.AreEqual(id, result.Result.Value);
            }

            try
            {
                StartBlocked(1);
                Assert.IsTrue(worker.TrySubmit(Item(2)));
                body.InvokeRelease.Set();
                Take(1);
                Take(2);

                // Item의 캡처 간격은 1ms다. Invoke가 시작된 뒤 최소 10ms씩 붙잡는다.
                for (var id = 3; id <= 4; id++)
                {
                    StartBlocked(id);
                    Thread.Sleep(10);
                    body.InvokeRelease.Set();
                    Take(id);
                }

                StartBlocked(5);
                Assert.IsFalse(worker.IsAccepting, "과부하 중에는 미리 접수할 수 없다.");
                Assert.IsFalse(worker.TrySubmit(Item(6)));
                body.InvokeRelease.Set();
                Take(5);

                StartBlocked(7);
                Assert.AreEqual(-1, IndexOf(body.Calls, "invoke:6"));
                Assert.IsFalse(worker.IsAccepting);
                worker.RequestReset();
                body.InvokeRelease.Set();
                Assert.IsTrue(WaitFor(() => worker.IsAccepting));

                StartBlocked(8);
                Assert.IsTrue(worker.IsAccepting, "Reset 후에는 추론 중에도 미리 접수할 수 있다.");
                Assert.IsTrue(worker.TrySubmit(Item(9)));
                body.InvokeRelease.Set();
                Take(8);
                Take(9);
            }
            finally
            {
                body.InvokeRelease.Set();
            }
        }

        [Test]
        public void BufferedReset_DropsActiveAndPendingBeforeReopening()
        {
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("buffered", body, bufferNext: true);
            body.InvokeRelease.Reset();
            body.ResetRelease.Reset();
            try
            {
                Assert.IsTrue(worker.TrySubmit(Item(1)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs));
                Assert.IsTrue(worker.TrySubmit(Item(2)));
                worker.RequestReset();
                body.InvokeRelease.Set();
                Assert.IsTrue(body.ResetEntered.Wait(WaitTimeoutMs));
                Assert.IsFalse(worker.TrySubmit(Item(3)));
                Assert.IsFalse(worker.TryTake(out _));
            }
            finally
            {
                body.InvokeRelease.Set();
                body.ResetRelease.Set();
            }

            Assert.IsTrue(WaitFor(() => worker.IsAccepting));
            Assert.IsTrue(worker.TrySubmit(Item(3)));
            TrackerWorker<FakeResult>.Completion result = default;
            Assert.IsTrue(WaitFor(() => worker.TryTake(out result)));
            Assert.AreEqual(3, result.Result.Value);
            Assert.AreEqual(1, result.Generation);
            Assert.AreEqual(-1, IndexOf(body.Calls, "invoke:2"));
            Assert.AreEqual(1, body.MaxConcurrent);
        }

        [Test]
        public void BufferedFault_ReportsErrorWithoutInvokingQueuedInput()
        {
            var body = new FakeBody { Ok = false, Error = "fault" };
            using var worker = new TrackerWorker<FakeResult>("buffered", body, bufferNext: true);
            body.InvokeRelease.Reset();
            try
            {
                Assert.IsTrue(worker.TrySubmit(Item(1)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs));
                Assert.IsTrue(worker.TrySubmit(Item(2)));
            }
            finally
            {
                body.InvokeRelease.Set();
            }

            TrackerWorker<FakeResult>.Completion result = default;
            Assert.IsTrue(WaitFor(() => worker.TryTake(out result)));
            Assert.AreEqual("fault", result.Error);
            Assert.IsFalse(worker.IsAccepting);
            worker.Dispose();
            Assert.AreEqual(-1, IndexOf(body.Calls, "invoke:2"));
        }

        [Test]
        public void SecondSubmitWhileBusy_Refused()
        {
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("test", body);
            body.InvokeRelease.Reset();
            try
            {
                Assert.IsTrue(worker.TrySubmit(Item(1L)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs), "invoke did not enter");
                Assert.IsFalse(worker.TrySubmit(Item(2L)));
            }
            finally
            {
                body.InvokeRelease.Set();
            }

            Assert.IsTrue(WaitFor(() => worker.TryTake(out _)), "first completion was not delivered");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ResetWhileInvokeRunning_DropsOldCompletion(bool ok)
        {
            var body = new FakeBody
            {
                Ok = ok,
                Error = ok ? null : "native boom",
            };
            using var worker = new TrackerWorker<FakeResult>("test", body);
            body.InvokeRelease.Reset();
            body.ResetRelease.Reset();
            try
            {
                Assert.IsTrue(worker.TrySubmit(Item(1L)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs), "invoke did not enter");

                worker.RequestReset();
                Assert.IsFalse(worker.IsAccepting, "reset must close acceptance");
                Assert.IsFalse(worker.TrySubmit(Item(2L)), "submission must stay blocked during reset");

                body.InvokeRelease.Set();
                Assert.IsTrue(body.ResetEntered.Wait(WaitTimeoutMs), "reset did not enter");
                Assert.IsFalse(worker.TryTake(out _), "pre-reset completion must be dropped");
                Assert.IsFalse(worker.TrySubmit(Item(2L)), "submission must stay blocked while reset runs");

                body.ResetRelease.Set();
                Assert.IsTrue(body.ResetExited.Wait(WaitTimeoutMs), "reset did not finish");
                Assert.IsTrue(WaitFor(() => worker.IsAccepting), "worker did not reopen after reset");

                body.InvokeEntered.Reset();
                Assert.IsTrue(worker.TrySubmit(Item(2L)));
                TrackerWorker<FakeResult>.Completion taken = default;
                Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "post-reset completion was not delivered");
                Assert.AreEqual(2L, taken.Stamp.CaptureId);
                Assert.AreEqual(ok, taken.Ok);
                if (ok)
                {
                    Assert.AreEqual(2, taken.Result.Value);
                }
                else
                {
                    Assert.AreEqual("native boom", taken.Error);
                }
            }
            finally
            {
                body.InvokeRelease.Set();
                body.ResetRelease.Set();
            }

            var calls = body.Calls;
            var invoke1 = IndexOf(calls, "invoke:1");
            var reset = IndexOf(calls, "reset");
            var invoke2 = IndexOf(calls, "invoke:2");
            Assert.GreaterOrEqual(invoke1, 0, "invoke:1 was not recorded");
            Assert.GreaterOrEqual(reset, 0, "reset was not recorded");
            Assert.GreaterOrEqual(invoke2, 0, "invoke:2 was not recorded");
            Assert.Less(invoke1, reset);
            Assert.Less(reset, invoke2);
        }

        [Test]
        public void SubmissionDuringReset_IsRefusedUntilResetCompletes()
        {
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("test", body);
            body.ResetRelease.Reset();
            try
            {
                worker.RequestReset();
                Assert.IsTrue(body.ResetEntered.Wait(WaitTimeoutMs), "reset did not enter");
                Assert.IsFalse(worker.IsAccepting);
                Assert.IsFalse(worker.TrySubmit(Item(1L)));

                body.ResetRelease.Set();
                Assert.IsTrue(body.ResetExited.Wait(WaitTimeoutMs), "reset did not finish");
                Assert.IsTrue(WaitFor(() => worker.IsAccepting), "worker did not reopen after reset");
                Assert.IsTrue(worker.TrySubmit(Item(1L)));
                Assert.IsTrue(WaitFor(() => worker.TryTake(out _)), "completion was not delivered");
            }
            finally
            {
                body.InvokeRelease.Set();
                body.ResetRelease.Set();
            }
        }

        [Test]
        public void ResetFailure_FaultsAcceptanceAndPublishesError()
        {
            var body = new FakeBody { FailReset = true };
            using var worker = new TrackerWorker<FakeResult>("test", body);
            body.ResetRelease.Reset();
            try
            {
                worker.RequestReset();
                Assert.IsTrue(body.ResetEntered.Wait(WaitTimeoutMs), "reset did not enter");
                Assert.IsFalse(worker.IsAccepting);
                Assert.IsFalse(worker.TrySubmit(Item(1L)));

                body.ResetRelease.Set();
                TrackerWorker<FakeResult>.Completion taken = default;
                Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "reset failure was not delivered");
                Assert.IsFalse(taken.Ok);
                StringAssert.Contains("boom-reset", taken.Error);
                Assert.IsTrue(worker.IsFaulted);
                StringAssert.Contains("boom-reset", worker.FaultError);
                Assert.IsFalse(worker.TryTake(out _), "reset failure is a one-time receipt");
                Assert.IsFalse(worker.IsAccepting, "reset failure must permanently fault acceptance");
                Assert.IsFalse(worker.TrySubmit(Item(2L)));
            }
            finally
            {
                body.InvokeRelease.Set();
                body.ResetRelease.Set();
            }
        }

        [Test]
        public void FailedCompletion_SurfacesErrorOnce()
        {
            var body = new FakeBody { Ok = false, Error = "native boom" };
            using var worker = new TrackerWorker<FakeResult>("test", body);
            Assert.IsTrue(worker.TrySubmit(Item(3L)));
            TrackerWorker<FakeResult>.Completion taken = default;
            Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "error completion was not delivered");
            Assert.IsFalse(taken.Ok);
            Assert.AreEqual("native boom", taken.Error);
            Assert.IsTrue(worker.IsFaulted);
            Assert.AreEqual("native boom", worker.FaultError);
            Assert.IsFalse(worker.TryTake(out _), "single delivery");
        }

        [Test]
        public void CompletionBlocksSubmitUntilTaken()
        {
            var body = new FakeBody();
            using var worker = new TrackerWorker<FakeResult>("test", body);
            Assert.IsTrue(worker.TrySubmit(Item(1L)));
            Assert.IsTrue(body.InvokeExited.Wait(WaitTimeoutMs), "invoke did not return");
            Assert.IsFalse(worker.IsAccepting, "untaken completion must close acceptance");
            Assert.IsFalse(worker.TrySubmit(Item(2L)), "must not overwrite untaken completion");

            TrackerWorker<FakeResult>.Completion taken = default;
            Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "completion was not delivered");
            Assert.AreEqual(1L, taken.Stamp.CaptureId);
            Assert.IsFalse(worker.TryTake(out _), "single delivery");
            Assert.IsTrue(WaitFor(() => worker.IsAccepting), "worker did not reopen after take");

            Assert.IsTrue(worker.TrySubmit(Item(2L)));
            Assert.IsTrue(WaitFor(() => worker.TryTake(out taken)), "second completion was not delivered");
            Assert.AreEqual(2L, taken.Stamp.CaptureId);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Dispose_WaitsForRunningInvoke_AndDestroysOnWorkerThread(bool bufferNext)
        {
            var body = new FakeBody();
            var worker = new TrackerWorker<FakeResult>("test", body, bufferNext);
            body.InvokeRelease.Reset();
            Exception disposeError = null;
            Thread disposer = null;
            var disposerStarted = false;
            try
            {
                Assert.IsTrue(worker.TrySubmit(Item(1L)));
                Assert.IsTrue(body.InvokeEntered.Wait(WaitTimeoutMs), "invoke did not enter");

                disposer = new Thread(() =>
                {
                    try
                    {
                        worker.Dispose();
                    }
                    catch (Exception exception)
                    {
                        disposeError = exception;
                    }
                }) { IsBackground = true };
                disposer.Start();
                disposerStarted = true;

                Assert.IsTrue(WaitFor(() => !disposer.IsAlive || (disposer.ThreadState & ThreadState.WaitSleepJoin) != 0),
                    "Dispose가 대기에 들어가지 않았다.");
                Assert.IsTrue(disposer.IsAlive, "dispose returned while invoke was blocked");
                Assert.IsFalse(worker.IsAccepting);
                Assert.IsFalse(body.DestroyEntered.IsSet, "destroy must wait for invoke");
            }
            finally
            {
                body.InvokeRelease.Set();
                if (disposerStarted)
                {
                    Assert.IsTrue(disposer.Join(WaitTimeoutMs), "dispose thread did not join");
                }
                else
                {
                    worker.Dispose();
                }
            }

            Assert.IsNull(disposeError);
            Assert.IsTrue(body.DestroyExited.IsSet, "destroy was not called");
            Assert.AreEqual(body.CreateThreadId, body.DestroyThreadId);
            Assert.AreEqual(body.InvokeThreadId, body.DestroyThreadId);
            CollectionAssert.AreEqual(new[] { "create", "invoke:1", "destroy" }, body.Calls);
        }

        [Test]
        public void CreateFailure_ThrowsFromCtor()
        {
            var body = new FakeBody { FailCreate = true };
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                using var _ = new TrackerWorker<FakeResult>("test", body);
            });
            Assert.AreEqual("boom-create", error.InnerException.Message);
            CollectionAssert.AreEqual(new[] { "create" }, body.Calls);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreateTimeout_ReturnsBeforeCreateIsReleased(bool failCreate)
        {
            var body = new FakeBody { FailCreate = failCreate };
            var error = RunControlledCreate(body, timeoutMs: 50, holdUntilReturn: true);
            Assert.IsInstanceOf<TimeoutException>(error);
        }

        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        public void CreateAtTimeoutBoundary_ExitsWithOneOwner(int timeoutMs, bool failCreate)
        {
            var body = new FakeBody { FailCreate = failCreate };
            var error = RunControlledCreate(body, timeoutMs, holdUntilReturn: false);
            if (error is TimeoutException)
            {
                return;
            }

            if (failCreate)
            {
                Assert.IsInstanceOf<InvalidOperationException>(error);
                Assert.AreEqual("boom-create", error.InnerException.Message);
            }
            else
            {
                Assert.IsNull(error);
            }
        }

        private static Exception RunControlledCreate(FakeBody body, int timeoutMs, bool holdUntilReturn)
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Thread workerThread = null;
            body.OnCreate = () =>
            {
                workerThread = Thread.CurrentThread;
                entered.Set();
                release.Wait();
            };

            Exception error = null;
            var caller = new Thread(() =>
            {
                try
                {
                    using var worker = new TrackerWorker<FakeResult>("test", body, timeoutMs);
                }
                catch (Exception exception)
                {
                    error = exception;
                }
            }) { IsBackground = true };

            caller.Start();
            try
            {
                Assert.IsTrue(entered.Wait(WaitTimeoutMs), "Create에 진입하지 않았다.");
                if (!holdUntilReturn)
                {
                    release.Set();
                }

                Assert.IsTrue(caller.Join(WaitTimeoutMs), "생성자가 워커 종료를 기다리고 있다.");
            }
            finally
            {
                release.Set();
                var callerExited = caller.Join(WaitTimeoutMs);
                var workerExited = entered.Wait(WaitTimeoutMs) && workerThread.Join(WaitTimeoutMs);
                Assert.IsTrue(callerExited && workerExited, "호출자 또는 워커가 종료되지 않았다.");
            }

            if (body.FailCreate)
            {
                CollectionAssert.AreEqual(new[] { "create" }, body.Calls);
            }
            else
            {
                CollectionAssert.AreEqual(new[] { "create", "destroy" }, body.Calls);
                Assert.AreEqual(body.CreateThreadId, body.DestroyThreadId);
            }

            return error;
        }
    }
}
