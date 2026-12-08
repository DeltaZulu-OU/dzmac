using System;
using System.Threading.Tasks;
using Dzmac.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dzmac.Tests
{
    [TestClass]
    public class AdapterOperationGateTests
    {
        [TestMethod]
        public async Task PendingOperation_PreservesCapturedTargetAndDefersRefresh()
        {
            var gate = new AdapterOperationGate();
            var release = new TaskCompletionSource<bool>();
            var first = new object();
            var second = new object();
            var selected = first;
            object? affected = null;
            var target = selected;
            var refreshes = 0;
            var execution = gate.RunAsync(async () =>
            {
                await release.Task;
                affected = target;
            }, pending =>
            {
                Assert.IsFalse(gate.IsActive);
                Assert.IsTrue(pending);
                Assert.AreSame(second, selected);
                Assert.AreSame(first, affected);
                refreshes++;
                return Task.CompletedTask;
            });

            Assert.IsTrue(gate.IsActive);
            selected = second;
            Assert.IsTrue(gate.DeferRefresh());
            Assert.IsTrue(gate.DeferRefresh());
            await gate.RunAsync(() => { Assert.Fail("Overlapping operation executed."); return Task.CompletedTask; },
                _ => { Assert.Fail("Overlapping completion executed."); return Task.CompletedTask; });
            Assert.AreEqual(0, refreshes);
            release.SetResult(true);
            await execution;
            Assert.AreEqual(1, refreshes);
            Assert.IsFalse(gate.IsActive);
            Assert.IsFalse(gate.DeferRefresh());
        }

        [TestMethod]
        public async Task FailedOperation_ReleasesGateAndProcessesPendingRefresh()
        {
            var gate = new AdapterOperationGate();
            var completions = 0;
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => gate.RunAsync(() =>
            {
                Assert.IsTrue(gate.DeferRefresh());
                throw new InvalidOperationException("operation failed");
            }, pending =>
            {
                Assert.IsTrue(pending);
                Assert.IsFalse(gate.IsActive);
                completions++;
                return Task.CompletedTask;
            }));
            Assert.AreEqual(1, completions);
            await gate.RunAsync(() => Task.CompletedTask, pending =>
            {
                Assert.IsFalse(pending);
                completions++;
                return Task.CompletedTask;
            });
            Assert.AreEqual(2, completions);
        }
    }
}
