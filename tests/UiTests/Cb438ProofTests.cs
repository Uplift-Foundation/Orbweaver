using System;
using System.IO;
using Xunit;

namespace Orbweaver.UiTests;

// THROWAWAY (CB-438 proof run, reverted before merge): fails on the first
// attempt of a CI run only, so the retry loop's per-attempt reports can be seen.
public class Cb438ProofTests
{
    [Fact]
    public void FailsOnceThenPasses()
    {
        var dir = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (Environment.GetEnvironmentVariable("CI") != "true" || string.IsNullOrEmpty(dir)) return;
        var sentinel = Path.Combine(dir, "cb438-sentinel");
        if (File.Exists(sentinel)) return;
        File.WriteAllText(sentinel, "attempt 1 ran");
        throw new InvalidOperationException("CB-438 proof: deliberate attempt-1 failure");
    }
}
