using System;
using System.Threading;
using System.Threading.Tasks;
using Dzmac.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dzmac.Tests
{
    [TestClass]
    [DoNotParallelize]
    public class AdapterAdminCommandExecutorTests
    {
        [TestMethod]
        public async Task ExecuteAsync_ReturnsSuccess_WhenCommandSucceeds()
        {
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 5, retryCount: 2));
            var command = new AdapterAdminCommand("test", "adapter", _ => (true, "OK"));

            var result = await executor.ExecuteAsync(command, CancellationToken.None);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AdapterAdminResultCode.Success, result.Code);
        }

        [TestMethod]
        public async Task ExecuteAsync_RetriesAndEventuallySucceeds_WhenTransientFailureOccurs()
        {
            var attempts = 0;
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 5, retryCount: 3));
            var command = new AdapterAdminCommand("test", "adapter", _ =>
            {
                attempts++;
                return attempts < 2 ? (false, "try again") : (true, "done");
            });

            var result = await executor.ExecuteAsync(command, CancellationToken.None);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(2, attempts);
        }

        [TestMethod]
        public async Task ExecuteAsync_ReturnsTimeout_WhenCommandExceedsTimeout()
        {
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 1, retryCount: 1));
            var observedCancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new AdapterAdminCommand("test", "adapter", token =>
            {
                // Cancellation acknowledgement can occur after the executor returns.
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(15))
                {
                    if (token.IsCancellationRequested)
                    {
                        observedCancellation.TrySetResult(true);
                        token.ThrowIfCancellationRequested();
                    }

                    Thread.Sleep(20);
                }

                observedCancellation.TrySetResult(false);
                return (true, "late");
            });

            var result = await executor.ExecuteAsync(command, CancellationToken.None);

            Assert.AreEqual(AdapterAdminResultCode.Timeout, result.Code);
            var completed = await Task.WhenAny(observedCancellation.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.AreSame(observedCancellation.Task, completed, "Worker did not acknowledge cancellation.");
            Assert.IsTrue(await observedCancellation.Task, "Worker completed without observing cancellation.");
        }

        [TestMethod]
        public async Task ExecuteAsync_ReturnsPromptly_WhenCommandIgnoresCancellation()
        {
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 1, retryCount: 1));
            var releaseWorker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new AdapterAdminCommand("test", "adapter", _ =>
            {
                try
                {
                    releaseWorker.Task.GetAwaiter().GetResult();
                    return (true, "late");
                }
                finally
                {
                    workerCompleted.TrySetResult(true);
                }
            });

            var execution = executor.ExecuteAsync(command, CancellationToken.None);
            try
            {
                var completed = await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(15)));
                Assert.AreSame(execution, completed, "Executor did not return while the command was blocked.");
                Assert.AreEqual(AdapterAdminResultCode.Timeout, (await execution).Code);
                Assert.IsFalse(workerCompleted.Task.IsCompleted, "Executor waited for the blocked worker.");
            }
            finally
            {
                releaseWorker.TrySetResult(true);
            }
        }

        [TestMethod]
        public async Task ExecuteAsync_ReturnsInvalidArgument_WhenCommandIsNull()
        {
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 5, retryCount: 2));

            var result = await executor.ExecuteAsync(null, CancellationToken.None);

            Assert.AreEqual(AdapterAdminResultCode.InvalidArgument, result.Code);
        }

        [TestMethod]
        public async Task ExecuteAsync_ReturnsException_WhenOperationThrowsForAllRetries()
        {
            var attempts = 0;
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 5, retryCount: 2));
            var command = new AdapterAdminCommand("test", "adapter", _ =>
            {
                attempts++;
                throw new InvalidOperationException("boom");
            });

            var result = await executor.ExecuteAsync(command, CancellationToken.None);

            Assert.AreEqual(2, attempts);
            Assert.AreEqual(AdapterAdminResultCode.Exception, result.Code);
            Assert.AreEqual("boom", result.Message);
        }

        [TestMethod]
        public async Task ExecuteAsync_ReturnsTimeout_WhenCancellationRequestedBeforeExecution()
        {
            var cts = new CancellationTokenSource();
            cts.Cancel();
            var executor = new AdapterAdminCommandExecutor(new AdapterAdminPolicy(timeoutSeconds: 5, retryCount: 2));
            var command = new AdapterAdminCommand("test", "adapter", _ => (true, "OK"));

            var result = await executor.ExecuteAsync(command, cts.Token);

            Assert.AreEqual(AdapterAdminResultCode.Timeout, result.Code);
            Assert.AreEqual("Operation cancelled.", result.Message);
        }
    }
}
