using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orbweaver.UnitTests;
using Xunit;

namespace Orbweaver.Tests;

// CB-526: a timer-driven credential read must never raise a Keychain prompt.
//
// On a locked Mac with nobody there, a prompt nobody answers blocks the read for
// ever, and the process's other Keychain work (relay identity, peer TLS signing)
// queues behind it until every peer link is refused. The seam is the decision
// whether a read may prompt: KeychainReadPolicy, and the intent that reaches it
// through ReadWithinAsync. The native call is excluded from coverage.
public class BackgroundCredentialReadTests
{
    // Behaves like the Keychain: a Deliberate read parks on a prompt nobody
    // answers, a Background one fails at once the way
    // kSecUseAuthenticationUIFail does.
    private sealed class PromptingSource : ICloudCredentialSource, IDisposable
    {
        private readonly ManualResetEventSlim _prompt = new(false);
        internal ManualResetEventSlim Entered { get; } = new(false);
        internal List<CredentialReadIntent> Intents { get; } = new();

        public string? Stamp() => "s";

        public CredentialRead Read() => Read(CredentialReadIntent.Deliberate);

        public CredentialRead Read(CredentialReadIntent intent)
        {
            lock (Intents) Intents.Add(intent);
            Entered.Set();
            if (KeychainReadPolicy.MayPrompt(intent))
            {
                _prompt.Wait();
                return new CredentialRead(CredentialOutcome.Found, "late", null, "late");
            }

            return new CredentialRead(CredentialOutcome.CannotPrompt, null, null,
                "the Keychain could not prompt in this context");
        }

        public void Dispose() => _prompt.Set();
    }

    [Fact]
    public void ABoundSourceReportsTheWrappedStamp()
    {
        using var source = new PromptingSource();

        Assert.Equal("s", new IntentBoundSource(source, CredentialReadIntent.Background).Stamp());
    }

    [Fact]
    public void OnlyADeliberateReadMayPrompt()
    {
        Assert.True(KeychainReadPolicy.MayPrompt(CredentialReadIntent.Deliberate));
        Assert.False(KeychainReadPolicy.MayPrompt(CredentialReadIntent.Background));
    }

    [Fact]
    public async Task ABackgroundReadThatWouldPromptComesBackPromptlyAsCannotPrompt()
    {
        using var source = new PromptingSource();

        var read = await ClaudeCliCredentials.ReadWithinAsync(source, TestBudgets.AlwaysAnswers,
            CancellationToken.None, CredentialReadIntent.Background);

        Assert.Equal(CredentialOutcome.CannotPrompt, read.Outcome);
        Assert.Equal(new[] { CredentialReadIntent.Background }, source.Intents);
    }

    // The negative control: the same source on the deliberate path still goes to
    // the prompt, and is only cut off by the budget.
    [Fact]
    public async Task ADeliberateReadStillReachesThePromptAndIsOnlyCutOffByTheBudget()
    {
        using var source = new PromptingSource();

        var read = await ClaudeCliCredentials.ReadWithinAsync(source, TestBudgets.ExpiresAtOnce,
            CancellationToken.None);

        Assert.Equal(CredentialOutcome.NoAnswer, read.Outcome);
        // The budget can win before the pool thread starts the read, so wait for it.
        Assert.True(source.Entered.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(new[] { CredentialReadIntent.Deliberate }, source.Intents);
    }

    [Fact]
    public async Task TheIntentReachesEachChildOfAMultiSource()
    {
        using var first = new PromptingSource();
        var multi = new MultiCredentialSource(new (string, ICloudCredentialSource)[] { ("a", first) });

        var read = await ClaudeCliCredentials.ReadWithinAsync(multi, TestBudgets.AlwaysAnswers,
            CancellationToken.None, CredentialReadIntent.Background);

        Assert.Equal(CredentialOutcome.CannotPrompt, read.Outcome);
        Assert.Equal(new[] { CredentialReadIntent.Background }, first.Intents);
    }

    [Fact]
    public async Task TheIntentReachesTheSourceAGatedAccountChooses()
    {
        using var inner = new PromptingSource();
        var gated = new GatedStub(inner);

        var read = await ClaudeCliCredentials.ReadWithinAsync(gated, TestBudgets.AlwaysAnswers,
            CancellationToken.None, CredentialReadIntent.Background);

        Assert.Equal(CredentialOutcome.CannotPrompt, read.Outcome);
        Assert.Equal(new[] { CredentialReadIntent.Background }, inner.Intents);
    }

    private sealed class GatedStub : IGatedCredentialSource
    {
        private readonly ICloudCredentialSource _inner;
        internal GatedStub(ICloudCredentialSource inner) => _inner = inner;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ICloudCredentialSource Choose() => _inner;
        public void Report(CredentialRead read) { }
        public string? Stamp() => "s";
        public CredentialRead Read() => _inner.Read();
    }

    // The poll is the background caller: ClaudeCloudSessions.StepAsync must ask
    // for a non-interactive read.
    [Fact]
    public async Task TheCloudSessionPollReadsInTheBackground()
    {
        using var source = new PromptingSource();

        await ClaudeCloudSessions.StepAsync(new NoApi(), source,
            ClaudeCloudSessions.ArmState.Initial, DateTime.UtcNow, CancellationToken.None,
            readBudget: TestBudgets.AlwaysAnswers);

        Assert.Equal(new[] { CredentialReadIntent.Background }, source.Intents);
    }
}

internal sealed class NoApi : ICloudApi
{
    public Task<CloudApiResult> SendAsync(CloudRequestContext context, CancellationToken token) =>
        throw new InvalidOperationException("the poll must stop before the network");
}
