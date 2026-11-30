using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Orbweaver.Tests;

// CB-526: the cloud chat's repeating reads are nobody's doing, so they must not
// prompt. Beside TheCloudSessionPollReadsInTheBackground, which covers the
// roster poll. A partial of ClaudeCloudEventsTests for its fakes.
public partial class ClaudeCloudEventsTests
{
    // Records the intent of every read, and answers like a source that has a
    // login either way.
    private sealed class IntentRecordingCredentials : ICloudCredentialSource
    {
        internal List<CredentialReadIntent> Intents { get; } = new();

        public string? Stamp() => "stamp-1";

        public CredentialRead Read() => Read(CredentialReadIntent.Deliberate);

        public CredentialRead Read(CredentialReadIntent intent)
        {
            lock (Intents) Intents.Add(intent);
            return new CredentialRead(CredentialOutcome.Found, Token, null, "a credential is present");
        }

        internal CredentialReadIntent[] Snapshot()
        {
            lock (Intents) return Intents.ToArray();
        }
    }

    // The live-status loop re-reads the credential on every tick while a panel
    // is open: a timer, so Background.
    [Fact]
    public async Task TheLiveStatusLoopReadsInTheBackground()
    {
        var creds = new IntentRecordingCredentials();
        var chat = Sender(new RoutingApi(Answer(200, Receipt)), creds: creds, session: BusyRow());

        chat.PanelOpened();
        await Until(() => chat.LiveTask is not null);
        await chat.LiveTask!;

        var intents = creds.Snapshot();
        Assert.NotEmpty(intents);
        Assert.All(intents, i => Assert.Equal(CredentialReadIntent.Background, i));
    }

    // The stream's first read is the panel opening, which a person did, and may
    // prompt (the negative control: Background is not applied to everything).
    // The reconnect after it is nobody's doing.
    [Fact]
    public async Task AStreamReconnectReadsInTheBackgroundAfterTheDeliberateOpen()
    {
        var creds = new IntentRecordingCredentials();
        var (chat, _, stream, _) = Streaming(creds: creds);

        chat.PanelOpened();
        (await stream.NextOpenAsync()).TryWrite(EndedWith(503));
        await stream.NextOpenAsync();

        Assert.Equal(
            new[] { CredentialReadIntent.Deliberate, CredentialReadIntent.Background },
            creds.Snapshot().Take(2));
        await Close(chat);
    }

    // Negative control: the panel's own transcript load is a person opening a
    // chat and keeps the Deliberate intent.
    [Fact]
    public async Task ThePanelsOwnLoadStaysDeliberate()
    {
        var creds = new IntentRecordingCredentials();
        var chat = Sender(new RoutingApi(Answer(200, Receipt)), creds: creds);

        await chat.LoadAsync(System.Threading.CancellationToken.None);

        Assert.Equal(new[] { CredentialReadIntent.Deliberate }, creds.Snapshot());
    }
}
