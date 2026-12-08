using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dzmac.Tests
{
    [TestClass]
    public class RuntimeArchitectureTests
    {
        [TestMethod]
        public void Runtime_MatchesRequestedArchitecture()
        {
            var expected = Environment.GetEnvironmentVariable("DZMAC_EXPECTED_ARCHITECTURE");
            if (string.IsNullOrEmpty(expected))
            {
                return;
            }

            Assert.AreEqual(expected, Environment.Is64BitProcess ? "x64" : "x86");
        }
    }
}
