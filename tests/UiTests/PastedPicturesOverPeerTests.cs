using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-583: a picture pasted into the near panel of another machine's Claude Code session. The far
// side is the real RemoteMirrorServer with the real PictureSendHandler; the near side is the real
// RemoteMirrorClient, the real RemoteControlChatSession and the real ChatPanel. Only the courier
// between them is a method call, and the far terminal and messaging socket are recorders.
//
// Every negative control (a far Buddy too old to take pictures, a Claude Desktop-hosted session, an
// over-limit picture, a stream of bytes that is not a picture, a partial failure, an upload that
// breaks, every route refusing) asserts the same three things: what the far side received, what the
// near panel's strip kept, and what the transcript says beside the text.
[Collection("Settings")]
public class PastedPicturesOverPeerTests : IDisposable
{
    private const string Account = ".claude";
    private const string Far = "claude-buddy-rc--claude-mini";
    private const string Near = "claude-buddy-rc--claude-laptop";
    private const string Name = "painter";
    private const string Ready = "ready-marker";

    private readonly bool _peerWas = OrbweaverSettings.PeerLinkEnabled;
    private readonly List<string> _panels = new();
    private readonly string _root;
    private readonly string _nearDir;
    private readonly string _farDir;
    private RemoteMirrorClient _client = null!;
    private RemoteMirrorServer _server = null!;

    // The far machine.
    private readonly List<string> _typed = new();
    private readonly List<string> _handed = new();
    private bool _canType = true;
    private bool _canDeliver;
    private Func<int, bool>? _failSave;
    private int _saves;

    // The courier.
    private bool _predates;
    private bool _dropPicsReplies;
    private int? _failPicsAfter;
    private bool _loseFirstPiece;
    private int _pieceDelayMs;
    private int _picsFrames;
    private int _picsSeen;
    private readonly HashSet<string> _picsIds = new();

    public PastedPicturesOverPeerTests()
    {
        OrbweaverSettings.PeerLinkEnabled = true;
        _root = Path.Combine(Path.GetTempPath(), "cb583-ui-" + Guid.NewGuid().ToString("N"));
        _nearDir = Path.Combine(_root, "near");
        _farDir = Path.Combine(_root, "far");
        Directory.CreateDirectory(_nearDir);
        Directory.CreateDirectory(_farDir);
    }

    public void Dispose()
    {
        foreach (var id in _panels) ChatPanel.HideFor(id);
        OrbweaverSettings.PeerLinkEnabled = _peerWas;
        RemoteControlSessions.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // --- fixtures -------------------------------------------------------------------------------

    private static byte[] Png(int w, int h, SKColor colour)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(colour);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] PngOfLength(int length)
    {
        var bytes = new byte[length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        return bytes;
    }

    private string Near_(string name, byte[] bytes)
    {
        var path = Path.Combine(_nearDir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Row(string type, string uuid, string text)
    {
        var at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var content = type == "user" ? JsonSerializer.Serialize(text) : $"[{{\"type\":\"text\",\"text\":{JsonSerializer.Serialize(text)}}}]";
        return $"{{\"type\":\"{type}\",\"uuid\":\"{uuid}\",\"timestamp\":\"{at}\",\"message\":{{\"role\":\"{type}\",\"content\":{content}}}}}";
    }

    private string? SaveFar(byte[] bytes, string kind)
    {
        if (_failSave?.Invoke(++_saves) == true) return null;
        var path = Path.Combine(_farDir, $"paste-{Guid.NewGuid():N}.{kind}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void Build(bool desktop = false, bool predates = false, bool canType = true, bool canDeliver = false)
    {
        _predates = predates;
        _canType = canType;
        _canDeliver = canDeliver;

        var transcript = Path.Combine(_root, "t.jsonl");
        File.WriteAllLines(transcript, [Row("user", "u1", "hello"), Row("assistant", "a1", Ready)]);

        var sessionId = Guid.NewGuid().ToString();
        var status = new SessionStatus
        {
            Source = SessionSource.ClaudeCode, Title = Name, State = "idle",
            TranscriptPath = transcript, Cwd = _root, SessionPid = 4242,
            Entrypoint = desktop ? SessionStatus.DesktopEntrypoint : "",
        };

        _server = new RemoteMirrorServer(Account, new RemoteMirrorServer.Seams(
            async (peer, line) =>
            {
                var frame = MirrorProtocol.TryParseFrame(line)!;
                if (_dropPicsReplies && _picsIds.Contains(frame.Id) && frame.Type is MirrorProtocol.Ok or MirrorProtocol.Err) return true;

                // A far Buddy that predates PICS says no ps in its HELLO.
                if (_predates && frame.Fields.ContainsKey(MirrorProtocol.PicturesField))
                {
                    frame = frame with
                    {
                        Fields = frame.Fields.Where(f => f.Key != MirrorProtocol.PicturesField)
                            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal)
                    };
                }

                await _client.OnFrameAsync(Far, frame);
                return true;
            },
            () => new List<(string, SessionStatus)> { (sessionId, status) },
            () => new List<AgentRoster.Entry> { new(Name, sessionId, 4242) },
            _ => true, _ => _canType,
            (_, text) => { _typed.Add(text); return Task.FromResult(true); },
            CanDeliver: _ => _canDeliver,
            Deliver: (_, text) => { _handed.Add(text); return Task.FromResult(new DeliveryReceipt(DeliveryResult.Accepted, "idle")); },
            PeerAllowed: _ => true, UserConfigDirs: () => Array.Empty<string>(),
            SavePicture: SaveFar));

        _client = new RemoteMirrorClient(Account, new RemoteMirrorClient.Seams(async (peer, line) =>
        {
            var frame = MirrorProtocol.TryParseFrame(line)!;
            if (frame.Type == MirrorProtocol.Pics)
            {
                _picsFrames++;
                _picsIds.Add(frame.Id);

                // A far Buddy that predates PICS never answers one.
                if (_predates) return true;

                // A link that drops after the first pieces.
                if (_failPicsAfter is { } after && ++_picsSeen > after) return false;

                if (_pieceDelayMs > 0) await Task.Delay(_pieceDelayMs);

                // A first piece the far side never gathers (evicted or swept before the rest came).
                if (_loseFirstPiece && frame.Num("seq", -1) == 0) return true;
            }

            await _server.HandleAsync(Near, frame);
            return true;
        }));
        _client.TimeoutOverrideForTests = TimeSpan.FromSeconds(3);
        RemoteControlSessions.UseMirrorClientForTests(Account, _client);
        PeerSessions.UseClientForTests(_client);
        _client.RosterUpdated += () => RemoteControlSessions.RaiseMirrorChanged(Account);
    }

    private static async Task PumpUntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
    }

    private async Task<RemoteControlChatSession> OpenAsync()
    {
        var session = new RemoteControlChatSession($"rc:{Account}:{Name}", Account, Name);
        session.PanelOpened();
        await _client.AskWhatTheyHaveAsync(new[] { Far });
        await PumpUntilAsync(() => session.History.Any(t => t.Text.Contains(Ready)));
        Assert.Contains(session.History, t => t.Text.Contains(Ready));
        return session;
    }

    private static List<ChatTurn> Notes(RemoteControlChatSession session) =>
        session.History.Where(t => t.Role == ChatRole.System).Skip(1).ToList();   // the first is the panel's own banner

    // The paths a typed line ends in: everything after the caption's words.
    private static string[] PathsIn(string line, string caption) =>
        line[caption.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // --- the claim ----------------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task ATwoPictureMessageIsTypedOnTheFarMachineAsTheCaptionThenItsOwnCopiesOfTheFiles()
    {
        Build();
        var session = await OpenAsync();
        var a = Png(40, 30, new SKColor(200, 30, 30));
        var b = Png(50, 20, new SKColor(30, 200, 30));
        var paths = new[] { Near_("a.png", a), Near_("b.png", b) };

        Assert.True(session.CanSendImages);
        var result = await session.SendPicturesAsync("look at these", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Empty(result.Kept);
        Assert.True(_picsFrames >= 1);

        var typed = Assert.Single(_typed);
        Assert.StartsWith("look at these ", typed);
        var far = PathsIn(typed, "look at these");
        Assert.Equal(2, far.Length);
        Assert.All(far, p => Assert.StartsWith(_farDir, p));
        // New copies of the same bytes under names the far side made, never the near paths.
        Assert.Equal(a, File.ReadAllBytes(far[0]));
        Assert.Equal(b, File.ReadAllBytes(far[1]));
        Assert.DoesNotContain(paths[0], typed);

        // The near bubble is the caption with a thumbnail of the first picture, and nothing is said beside it.
        var mine = session.History.Last(t => t.Role == ChatRole.User);
        Assert.Equal("look at these", mine.Text);
        Assert.Equal(a, mine.ImageBytes);
        Assert.Empty(Notes(session));

        // The far transcript echoes either the caption (its CLI turned the paths into pictures) or the line
        // it was typed; both settle this bubble, and a different message does not.
        Assert.True(session.Echoes("look at these"));
        Assert.True(session.Echoes(typed));
        Assert.False(session.Echoes("something else entirely"));
    }

    [AvaloniaFact]
    public async Task APictureOnlyMessageIsTypedAsJustTheFarPaths()
    {
        Build();
        var session = await OpenAsync();

        var result = await session.SendPicturesAsync("", [Near_("a.png", Png(10, 10, SKColors.Red))]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Single(PathsIn(_typed.Single(), ""));
        Assert.StartsWith(_farDir, _typed.Single());
    }

    [AvaloniaFact]
    public async Task AMessageHandedToTheMessagingSocketKeepsItsPicturesToo()
    {
        Build(canType: false, canDeliver: true);
        var session = await OpenAsync();

        var result = await session.SendPicturesAsync("by socket", [Near_("a.png", Png(10, 10, SKColors.Red))]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Empty(_typed);
        Assert.StartsWith("by socket " + _farDir, _handed.Single());
        Assert.Contains(Notes(session), n => n.Text.StartsWith("Handed to"));
    }

    // --- a far side that cannot take pictures ----------------------------------------------------------

    [AvaloniaFact]
    public async Task AFarBuddyThatPredatesPicturesGetsTheTextAloneNoPicsIsSentAndThePicturesStay()
    {
        Build(predates: true);
        var session = await OpenAsync();
        var paths = new[] { Near_("a.png", Png(10, 10, SKColors.Red)), Near_("b.png", Png(10, 10, SKColors.Blue)) };

        var result = await session.SendPicturesAsync("is anyone old", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal(paths, result.Kept);
        Assert.Equal(0, _picsFrames);
        Assert.Equal(["is anyone old"], _typed);

        // The note sits beside the delivered text, after it, and says why.
        var history = session.History.Where(t => t.Text.Length > 0).ToList();
        var user = history.FindIndex(t => t.Role == ChatRole.User && t.Text == "is anyone old");
        var note = history.FindIndex(t => t.Role == ChatRole.System && t.Text.Contains("version of"));
        Assert.True(user >= 0 && note > user);
        Assert.Contains("still here", history[note].Text);
    }

    [AvaloniaFact]
    public async Task AClaudeDesktopHostedSessionGetsTheTextAloneAndNoPicsIsSent()
    {
        Build(desktop: true, canType: false, canDeliver: true);
        var session = await OpenAsync();
        var paths = new[] { Near_("a.png", Png(10, 10, SKColors.Red)) };

        var result = await session.SendPicturesAsync("hello desktop", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal(paths, result.Kept);
        Assert.Equal(0, _picsFrames);
        Assert.Equal(["hello desktop"], _handed);
        Assert.Empty(_typed);
        Assert.Contains(Notes(session), n => n.Text.Contains("Claude Desktop") && n.Text.Contains("still here"));
    }

    [AvaloniaFact]
    public async Task APicturesOnlyMessageToASideThatCannotTakeThemSendsNothingAndSaysSo()
    {
        Build(predates: true);
        var session = await OpenAsync();
        var paths = new[] { Near_("a.png", Png(10, 10, SKColors.Red)) };
        var before = session.History.Count;

        var result = await session.SendPicturesAsync("  ", paths);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal(paths, result.Kept);
        Assert.Empty(_typed);
        // One note and no bubble: there was nothing to send.
        Assert.Equal(before + 1, session.History.Count);
        Assert.Contains("They're still here.", session.History[^1].Text);
    }

    // --- pictures that fail a check ------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task OverLimitAndUnreadablePicturesAreNamedByPlaceAndTheRestAndTheTextGo()
    {
        Build();
        var session = await OpenAsync();
        var paths = new List<string> { Near_("huge.png", PngOfLength((int)PeerPictures.MaxPictureBytes + 1)) };
        for (var i = 1; i <= 9; i++) paths.Add(Near_($"p{i}.png", Png(8 + i, 8, new SKColor((byte)(i * 20), 40, 90))));
        paths.Add(Path.Combine(_nearDir, "gone.png"));

        var result = await session.SendPicturesAsync("a lot", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        // Pasted places 1 (too large), 9 and 10 (past the eighth), 11 (not on disk) stay in the strip; the
        // seven others in between are kept on the far side.
        Assert.Equal([paths[0], paths[8], paths[9], paths[10]], result.Kept);
        var typed = Assert.Single(_typed);
        Assert.Equal(7, PathsIn(typed, "a lot").Length);
    }

    [AvaloniaFact]
    public async Task AStreamOfBytesThatIsNotAPictureIsRefusedByTheFarSideAndStaysInTheStrip()
    {
        Build();
        var session = await OpenAsync();
        var fake = Near_("fake.png", System.Text.Encoding.UTF8.GetBytes("#!/bin/sh\necho not a picture\n"));
        var good = Near_("good.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("one is a script", [fake, good]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([fake], result.Kept);
        var far = PathsIn(_typed.Single(), "one is a script");
        Assert.Single(far);
        Assert.Single(Directory.GetFiles(_farDir));
        Assert.Contains(Notes(session), n => n.Text.Contains("picture 1 (not a PNG or JPEG)") && n.Text.Contains("Everything else went"));
    }

    [AvaloniaFact]
    public async Task APictureTheFarSideCannotKeepIsNamedWhileTheTextAndTheOthersGo()
    {
        Build();
        _failSave = n => n == 2;
        var session = await OpenAsync();
        var paths = new[]
        {
            Near_("a.png", Png(10, 10, SKColors.Red)), Near_("b.png", Png(11, 10, SKColors.Green)),
            Near_("c.png", Png(12, 10, SKColors.Blue))
        };

        var result = await session.SendPicturesAsync("three", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([paths[1]], result.Kept);
        Assert.Equal(2, PathsIn(_typed.Single(), "three").Length);
        Assert.Contains(Notes(session), n => n.Text.Contains("picture 2 (couldn't be saved on the other machine)"));
    }

    [AvaloniaFact]
    public async Task NothingToTypeIsSaidAndNothingIsTypedAndEveryPictureStays()
    {
        Build();
        var session = await OpenAsync();
        var fake = Near_("fake.png", System.Text.Encoding.UTF8.GetBytes("not a picture"));

        var result = await session.SendPicturesAsync("", [fake]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([fake], result.Kept);
        Assert.Empty(_typed);
        Assert.Contains(Notes(session), n => n.Text.StartsWith("Nothing was sent") && n.Text.Contains("picture 1"));
    }

    [AvaloniaFact]
    public async Task APictureThatCannotBeReadAtSendTimeIsNamedAndTheRestAndTheTextGo()
    {
        Build();
        var session = await OpenAsync();
        var good = Near_("good.png", Png(10, 10, SKColors.Red));
        var locked = Near_("locked.png", Png(11, 10, SKColors.Blue));

        // Held open exclusively, as a file another program is still writing would be: its size is known and
        // its bytes cannot be read.
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await session.SendPicturesAsync("one is busy", [locked, good]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([locked], result.Kept);
        Assert.Single(PathsIn(_typed.Single(), "one is busy"));
        Assert.Contains(Notes(session), n => n.Text.Contains("picture 1 (couldn't be read)"));
    }

    [AvaloniaFact]
    public async Task WhenNoPictureSurvivesTheNearCheckTheTextGoesAloneAndNamesThemAll()
    {
        Build();
        var session = await OpenAsync();
        var gone = Path.Combine(_nearDir, "gone.png");
        var huge = Near_("huge.png", PngOfLength((int)PeerPictures.MaxPictureBytes + 1));

        var result = await session.SendPicturesAsync("none of them", [gone, huge]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([gone, huge], result.Kept);
        Assert.Equal(["none of them"], _typed);
        Assert.Equal(0, _picsFrames);
        Assert.Contains(Notes(session), n => n.Text.Contains("picture 1 (couldn't be read)")
            && n.Text.Contains("picture 2 (over 20 MB)") && n.Text.Contains("Everything else went"));

        // With no words either there is nothing to send, and it says so.
        var before = _typed.Count;
        var silent = await session.SendPicturesAsync(" ", [gone]);
        Assert.Equal(ChatSendOutcome.Failed, silent.Outcome);
        Assert.Equal(before, _typed.Count);
        Assert.Contains(Notes(session), n => n.Text.StartsWith("Nothing was sent") && n.Text.Contains("picture 1"));
    }

    // --- an upload that fails: the text goes alone ------------------------------------------------------------

    [AvaloniaFact]
    public async Task AnUploadThatBreaksPartWayTypesTheTextAloneAndNamesThePicturesThatDidNotGo()
    {
        Build();
        var session = await OpenAsync();
        var path = Near_("big.png", PngOfLength(MirrorProtocol.PictureChunkBytes * 2 + 10));

        // Control: with the link up, the same picture arrives, in three pieces.
        var ok = await session.SendPicturesAsync("first", [path]);
        Assert.Equal(ChatSendOutcome.Sent, ok.Outcome);
        Assert.Equal(3, _picsFrames);
        Assert.StartsWith("first " + _farDir, _typed.Single());

        _typed.Clear();
        _failPicsAfter = 1;
        _picsSeen = 0;
        var broken = await session.SendPicturesAsync("second", [path]);

        Assert.Equal(ChatSendOutcome.Sent, broken.Outcome);
        Assert.Equal([path], broken.Kept);
        Assert.Equal(["second"], _typed);
        Assert.Contains(Notes(session), n => n.Text.Contains("didn't reach") && n.Text.Contains("only your message went"));
    }

    [AvaloniaFact]
    public async Task AMessageTheFarSideDropsBeforeItIsCompleteStillTypesTheTextAndKeepsThePictures()
    {
        Build();
        var session = await OpenAsync();
        var path = Near_("dropped.png", PngOfLength(MirrorProtocol.PictureChunkBytes * 2 + 10));

        _loseFirstPiece = true;
        var result = await session.SendPicturesAsync("still arrives", [path]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Equal(["still arrives"], _typed);
        Assert.Contains(Notes(session), n => n.Text.Contains("only your message went"));
    }

    [AvaloniaFact]
    public async Task TheWaitForTheAnswerStartsAfterTheLastPieceIsHandedOverNotAtTheFirst()
    {
        Build();
        var session = await OpenAsync();
        var path = Near_("slow.png", PngOfLength(MirrorProtocol.PictureChunkBytes * 2 + 10));

        // Three pieces at 1.2 s each take 3.6 s to hand over, longer than the 3 s wait; the answer
        // still counts because the wait only begins with the last piece.
        _pieceDelayMs = 1200;
        var result = await session.SendPicturesAsync("slowly", [path]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.StartsWith("slowly " + _farDir, _typed.Single());
        Assert.DoesNotContain(Notes(session), n => n.Text.Contains("only your message went"));
    }

    [AvaloniaFact]
    public async Task AnUploadThatBreaksWithNoTextSaysNothingWasSent()
    {
        Build();
        var session = await OpenAsync();
        _failPicsAfter = 0;
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Empty(_typed);
        Assert.Contains(Notes(session), n => n.Text.Contains("nothing was sent"));
    }

    // --- the far side answers with a refusal of the line itself ------------------------------------------------

    [AvaloniaFact]
    public async Task WhenEveryFarRouteRefusesTheMessageStaysOnScreenWithItsReasonAndThePicturesStay()
    {
        Build(canType: false);
        var session = await OpenAsync();
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("to no one", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Empty(_typed);
        Assert.Contains(session.History, t => t.Role == ChatRole.User && t.Text == "to no one");
        Assert.Contains(Notes(session), n => n.Text.Contains("nowhere to type"));
    }

    [AvaloniaFact]
    public async Task ARefusalAlongsideRefusedPicturesNamesBothAndKeepsEverythingInTheStrip()
    {
        Build(canType: false);
        var session = await OpenAsync();
        var fake = Near_("fake.png", System.Text.Encoding.UTF8.GetBytes("not a picture"));
        var good = Near_("good.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("both wrong", [fake, good]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([fake, good], result.Kept);
        Assert.Contains(Notes(session), n => n.Text.Contains("nowhere to type"));
        Assert.Contains(Notes(session), n => n.Text.StartsWith("Nothing was sent") && n.Text.Contains("picture 1"));
    }

    // --- silence ------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task AnAnswerThatNeverComesIsNotAFailureBecauseTheFarSideMayHaveTypedIt()
    {
        Build();
        var session = await OpenAsync();
        _client.TimeoutOverrideForTests = TimeSpan.FromMilliseconds(300);
        _dropPicsReplies = true;

        var result = await session.SendPicturesAsync("did it go", [Near_("a.png", Png(10, 10, SKColors.Red))]);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Empty(result.Kept);
        // It did: the far side typed it, and only the answer was lost.
        Assert.StartsWith("did it go ", _typed.Single());
        Assert.Contains(Notes(session), n => n.Text.Contains("didn't answer in time"));
    }

    // --- the link ------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public async Task WithTheLinkSwitchedOffNoPictureIsTakenAndASendSaysSoAndKeepsThem()
    {
        Build();
        var session = await OpenAsync();
        session.PeerLinkOnSeam = () => false;
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        Assert.False(session.CanSendImages);
        var result = await session.SendPicturesAsync("off", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Empty(_typed);
        Assert.Contains(Notes(session), n => n.Text == RemoteControlChatSession.RemoteControlOffNote);

        // Control: the same session with the link on takes the paste.
        session.PeerLinkOnSeam = () => true;
        Assert.True(session.CanSendImages);
    }

    [AvaloniaFact]
    public async Task ALinkWithNoClientTakesNoPictureAndSaysItIsNotConnected()
    {
        Build();
        var session = await OpenAsync();
        session.ClientSeam = () => null;
        session.FarTakesPicturesSeam = () => true;
        session.PicFlagSeam = () => MirrorProtocol.PicYes;
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        Assert.False(session.CanSendImages);
        var result = await session.SendPicturesAsync("nowhere", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Contains(Notes(session), n => n.Text == RemoteControlChatSession.NotConnectedNote);
    }

    [AvaloniaFact]
    public async Task ASessionWithNoLiveViewSendsTheTextThroughTheOrdinaryRouteWhichSaysWhyItCannot()
    {
        // No server at all: the session never upgrades to a live view.
        var session = new RemoteControlChatSession($"rc:{Account}:lonely", Account, "lonely");
        session.PeerLinkOnSeam = () => true;
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("anyone?", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Contains(session.History, t => t.Text.StartsWith("No live view of"));
        Assert.Contains(session.History, t => t.Text.Contains("no live view of") && t.Text.StartsWith("Pictures weren't sent"));
    }

    // --- what comes back, driven by hand ---------------------------------------------------------------------------

    private static RemoteMirrorClient.PicturesOutcome Outcome(
        string? error = null, IReadOnlyList<(int, string)>? rejected = null, string? via = "typed", string? why = null) =>
        new(error, via, null, why, rejected ?? [], []);

    private async Task<(RemoteControlChatSession Session, string[] Paths)> SeamedAsync(
        Func<string, IReadOnlyList<byte[]>, RemoteMirrorClient.PicturesOutcome> answer, int pictures = 2)
    {
        Build();
        var session = await OpenAsync();
        session.SendPicturesSeam = (text, bytes) => Task.FromResult(answer(text, bytes));
        var paths = Enumerable.Range(0, pictures)
            .Select(i => Near_($"s{i}.png", Png(10 + i, 10, SKColors.Red))).ToArray();
        return (session, paths);
    }

    [AvaloniaFact]
    public async Task APositionTheFarSideRefusesOutsideWhatWasSentIsIgnoredAndOneInsideIsKept()
    {
        var (session, paths) = await SeamedAsync((_, _) => Outcome(rejected: [(1, "not_picture"), (7, "too_large")]));

        var result = await session.SendPicturesAsync("x", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal([paths[1]], result.Kept);
    }

    [AvaloniaFact]
    public async Task ARefusalOfTheLineWithPicturesRefusedNamesBothAndFails()
    {
        var (session, paths) = await SeamedAsync((_, _) =>
            Outcome(MirrorProtocol.ErrReplyOff, [(0, "too_large")], why: "off"));

        var result = await session.SendPicturesAsync("x", paths);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal(paths, result.Kept);
        Assert.Contains(Notes(session), n => n.Text.Contains("replying to sessions switched off"));
        Assert.Contains(Notes(session), n => n.Text.StartsWith("Nothing was sent") && n.Text.Contains("picture 1 (over 20 MB)"));
    }

    [AvaloniaTheory]
    [InlineData(MirrorProtocol.ErrUnsupported)]
    [InlineData(MirrorProtocol.ErrBadHash)]
    [InlineData(MirrorProtocol.ErrBadFrame)]
    [InlineData(MirrorProtocol.ErrTooLarge)]
    public async Task EachWayTheFarSideCanDeclineTheWholeUploadFallsBackToTheTextAlone(string code)
    {
        var (session, paths) = await SeamedAsync((_, _) => Outcome(code));

        var result = await session.SendPicturesAsync("still arrives", paths);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Equal(paths, result.Kept);
        Assert.Equal(["still arrives"], _typed);
        Assert.Contains(Notes(session), n => n.Text.Contains("only your message went") && n.Text.Contains("All 2 pictures"));
    }

    [AvaloniaFact]
    public async Task AnUploadDeclinedForAPictureAloneSaysThePictureIsStillHere()
    {
        var (session, paths) = await SeamedAsync((_, _) => Outcome(MirrorProtocol.ErrTooLarge), pictures: 1);

        await session.SendPicturesAsync("one", paths);

        Assert.Contains(Notes(session), n => n.Text.Contains("The picture is still here"));
    }

    [AvaloniaFact]
    public async Task ATextAloneThatTheFarSideAlsoRefusesAfterAFailedUploadIsAFailureWithBothSaid()
    {
        Build(canType: false);
        var session = await OpenAsync();
        session.SendPicturesSeam = (_, _) => Task.FromResult(Outcome(MirrorProtocol.ErrTooLarge));
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        var result = await session.SendPicturesAsync("x", [path]);

        Assert.Equal(ChatSendOutcome.Failed, result.Outcome);
        Assert.Equal([path], result.Kept);
        Assert.Contains(Notes(session), n => n.Text.Contains("nowhere to type"));
        Assert.Contains(Notes(session), n => n.Text.Contains("nothing was sent"));
    }

    [AvaloniaFact]
    public async Task NoPicturesAtAllIsJustTheOrdinarySend()
    {
        Build();
        var session = await OpenAsync();

        var result = await session.SendPicturesAsync("plain", []);

        Assert.Equal(ChatSendOutcome.Sent, result.Outcome);
        Assert.Empty(result.Kept);
        Assert.Equal(["plain"], _typed);
        Assert.Equal(0, _picsFrames);
    }

    [AvaloniaFact]
    public async Task TheOlderContractReadsTheSameAsTheNewOne()
    {
        Build();
        var session = await OpenAsync();
        var path = Near_("a.png", Png(10, 10, SKColors.Red));

        Assert.Equal(ChatSendOutcome.Sent, await session.SendWithImagesAsync("old call", [path]));
        Assert.StartsWith("old call ", _typed.Single());
    }

    // --- the whole panel ---------------------------------------------------------------------------------------------

    private ChatPanel Panel(RemoteControlChatSession session)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        _panels.Add(session.SessionId);
        Dispatcher.UIThread.RunJobs();

        // The panel keeps an unsent draft per session id, and every test here is the same session: the
        // last one's leftover text would otherwise lead this one's.
        var panel = ChatPanelTestAccess.Instance!;
        panel.FindControl<TextBox>("Input")!.Text = "";
        return panel;
    }

    private static async Task PasteABitmap(ChatPanel panel)
    {
        var input = panel.FindControl<TextBox>("Input")!;
        input.Focus();
        var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96));
        await panel.Clipboard!.SetBitmapAsync(bitmap);
        var gesture = TextBox.PasteGesture!;
        input.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = gesture.Key, KeyModifiers = gesture.KeyModifiers
        });
        for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
    }

    private static async Task SendAsync(ChatPanel panel, string text)
    {
        var before = panel.CompletedSendsForTests;
        var input = panel.FindControl<TextBox>("Input")!;
        input.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
        Dispatcher.UIThread.RunJobs();
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        for (var i = 0; i < 300 && panel.CompletedSendsForTests == before; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
        Assert.True(panel.CompletedSendsForTests > before);
    }

    // The headless platform's bitmap encoder does not write a real PNG, so the files the paste saved are
    // overwritten with real ones before the send: the far side reads bytes, never names.
    private static void MakeTheStripRealPngs(ChatPanel panel)
    {
        var i = 0;
        foreach (var held in ((System.Collections.IList)panel.FindControl<ItemsControl>("Attachments")!.ItemsSource!)
                     .Cast<ChatPanel.PendingImage>())
            File.WriteAllBytes(held.Path, Png(10 + i++, 10, SKColors.Teal));
    }

    private static int StripCount(ChatPanel panel) =>
        ((System.Collections.IList)panel.FindControl<ItemsControl>("Attachments")!.ItemsSource!).Count;

    [AvaloniaFact]
    public async Task PastingTwoPicturesAndPressingEnterDeliversThemToTheFarSessionAndEmptiesTheStrip()
    {
        Build();
        var session = await OpenAsync();
        var panel = Panel(session);
        await PasteABitmap(panel);
        await PasteABitmap(panel);
        Assert.Equal(2, StripCount(panel));
        MakeTheStripRealPngs(panel);

        await SendAsync(panel, "two screenshots");

        var typed = Assert.Single(_typed);
        Assert.StartsWith("two screenshots ", typed);
        Assert.Equal(2, PathsIn(typed, "two screenshots").Length);
        Assert.All(PathsIn(typed, "two screenshots"), p => Assert.True(File.Exists(p)));
        Assert.Equal(0, StripCount(panel));
        Assert.False(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);
        Assert.Equal("", panel.FindControl<TextBox>("Input")!.Text);
    }

    [AvaloniaFact]
    public async Task OnAFarBuddyThatCannotTakeThemTheTextGoesTheNoteSaysWhyAndThePicturesStayInTheStrip()
    {
        Build(predates: true);
        var session = await OpenAsync();
        var panel = Panel(session);
        await PasteABitmap(panel);
        await PasteABitmap(panel);

        await SendAsync(panel, "do you take these");

        Assert.Equal(["do you take these"], _typed);
        Assert.Equal(0, _picsFrames);
        Assert.Equal(2, StripCount(panel));
        Assert.True(panel.FindControl<ItemsControl>("Attachments")!.IsVisible);
        Assert.Equal("", panel.FindControl<TextBox>("Input")!.Text);
        Assert.Contains(Notes(session), n => n.Text.Contains("version of"));
    }

    [AvaloniaFact]
    public async Task OnAFarSideThatRefusesTheLineTheTextAndEveryPictureStayInThePanel()
    {
        Build(canType: false);
        var session = await OpenAsync();
        var panel = Panel(session);
        await PasteABitmap(panel);

        await SendAsync(panel, "nobody home");

        Assert.Empty(_typed);
        Assert.Equal(1, StripCount(panel));
        Assert.Equal("nobody home", panel.FindControl<TextBox>("Input")!.Text);
    }
}
