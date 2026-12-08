using System;
using System.Collections.Generic;
using Dzmac.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dzmac.Tests
{
    [TestClass]
    public class BindingRecoveryTests
    {
        private sealed class Model : IDisposable
        {
            public int Disposals { get; private set; }
            public void Dispose() => Disposals++;
        }

        [TestMethod]
        public void Replacement_SuccessDisposesOnlyUnretainedModels()
        {
            var old = new Model();
            var retained = new Model();
            var fresh = new Model();
            var previous = new List<Model> { old, retained };
            var replacement = new List<Model> { fresh, retained };
            var current = previous;
            var valid = true;
            MainForm.ReplaceBoundModels(ref valid, previous, replacement, new List<Model> { retained },
                new List<Model>(), source =>
                {
                    Assert.AreEqual(0, old.Disposals);
                    Assert.AreSame(previous, current);
                    Assert.AreSame(replacement, source);
                }, source => current = source);
            Assert.IsTrue(valid);
            Assert.AreSame(replacement, current);
            Assert.AreEqual(1, old.Disposals);
            Assert.AreEqual(0, retained.Disposals);
            Assert.AreEqual(0, fresh.Disposals);
        }

        [TestMethod]
        public void Replacement_FailureRestoresPreviousAndDisposesFreshModels()
        {
            var old = new Model();
            var fresh = new Model();
            var previous = new List<Model> { old };
            var replacement = new List<Model> { fresh };
            var bound = previous;
            var valid = true;
            var unreleased = new List<Model>();
            Assert.ThrowsException<InvalidOperationException>(() =>
                MainForm.ReplaceBoundModels(ref valid, previous, replacement, new List<Model>(), unreleased,
                    source =>
                    {
                        bound = source;
                        if (ReferenceEquals(source, replacement)) throw new InvalidOperationException("partial bind");
                    }, _ => Assert.Fail("Unexpected commit")));
            Assert.IsTrue(valid);
            Assert.AreSame(previous, bound);
            Assert.AreEqual(0, old.Disposals);
            Assert.AreEqual(1, fresh.Disposals);
            Assert.AreEqual(0, unreleased.Count);
        }

        [TestMethod]
        public void Replacement_DoubleFailureRetainsModelsUntilSuccessfulRetry()
        {
            var old = new Model();
            var fresh = new Model();
            var next = new Model();
            var previous = new List<Model> { old };
            var valid = true;
            var unreleased = new List<Model>();
            Assert.ThrowsException<InvalidOperationException>(() =>
                MainForm.ReplaceBoundModels(ref valid, previous, new List<Model> { fresh },
                    new List<Model>(), unreleased, _ => throw new InvalidOperationException("bind failed"),
                    _ => Assert.Fail("Unexpected commit")));
            Assert.IsFalse(valid);
            Assert.AreEqual(0, old.Disposals);
            Assert.AreEqual(0, fresh.Disposals);
            CollectionAssert.AreEqual(new List<Model> { fresh }, unreleased);

            MainForm.ReplaceBoundModels(ref valid, previous, new List<Model> { next },
                new List<Model>(), unreleased, _ => { }, _ => { });
            Assert.IsTrue(valid);
            Assert.AreEqual(1, old.Disposals);
            Assert.AreEqual(1, fresh.Disposals);
            Assert.AreEqual(0, next.Disposals);
            Assert.AreEqual(0, unreleased.Count);
        }
    }
}
