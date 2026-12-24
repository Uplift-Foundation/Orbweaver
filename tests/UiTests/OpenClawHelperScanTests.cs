using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace Orbweaver.Tests;

// CB-591: a running OpenClaw helper on the board, from real sessions.list JSON
// through a scan to what its orb and its chat panel wear.
[Collection("Settings")]
public class OpenClawHelperScanTests : IDisposable
{
    private const string Parent = "openclaw:agent:fern:dashboard:p";
    private const string Helper = "openclaw:agent:fern:subagent:h";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-helperscan-" + Guid.NewGuid());
    private readonly bool _enabled = OrbweaverSettings.OpenClawEnabled;

    public OpenClawHelperScanTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ChatPanel.HideFor(Helper);
        OpenClawSessions.Parse(JsonDocument.Parse("""{"sessions":[]}""").RootElement);
        OpenClawSessions.SetSnapshotForTests(Array.Empty<OpenClawSessions.Session>());
        OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>());
        OpenClawHelperPersonas.Clear();
        OrbweaverSettings.RestoreAllHiddenOrbs();
        OrbweaverSettings.OpenClawEnabled = _enabled;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static void Publish(bool helperRunning, string label = "Mags: team check-in")
    {
        OrbweaverSettings.OpenClawEnabled = true;
        OrbweaverSettings.OpenClawHeartbeatMode = ClusterMode.WithChats;
        OrbweaverSettings.OpenClawActiveWithinMinutes = OrbweaverSettings.OpenClawActiveWithinAll;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var state = helperRunning
            ? """ "status":"running","hasActiveSubagentRun":true,"hasActiveRun":true """
            : $$""" "status":"done","hasActiveSubagentRun":false,"hasActiveRun":false,"endedAt":{{now}} """;

        var (sessions, _) = OpenClawSessions.Parse(JsonDocument.Parse($$"""
            {"sessions":[
              {"key":"agent:fern:dashboard:p","classification":"dashboard","label":"Planning","lastActivityAt":{{now}}},
              {"key":"agent:fern:subagent:h","classification":"subagent","label":"{{label}}","lastActivityAt":{{now}},
               "parentSessionKey":"agent:fern:dashboard:p","spawnedBy":"agent:fern:dashboard:p",{{state}}}
            ]}
            """).RootElement, DateTime.UtcNow);
        OpenClawSessions.SetSnapshotForTests(sessions);
    }

    private static SessionManager Manager(string dir) =>
        (SessionManager)typeof(SessionManager).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!.Invoke(new object[] { dir });

    private static T Field<T>(SessionManager manager, string name) =>
        (T)typeof(SessionManager).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;

    private static List<(OrbWindow Member, OrbWindow Lead)> LinkPairs() =>
        (List<(OrbWindow Member, OrbWindow Lead)>)typeof(SessionManager).Assembly.GetType("Orbweaver.TeamLinks")!
            .GetField("Pairs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static string Initials(OrbWindow orb) => orb.FindControl<TextBlock>("Glyph")!.Text!;

    private static byte[] Png(SKColor? colour = null)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(colour ?? SKColors.Orange);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void Faces() =>
        OpenClawSessions.SetIdentitiesForTests(new Dictionary<string, OpenClawSessions.AgentIdentity>
        {
            ["fern"] = new("Grace", "🌸", Png()),
        });

    [AvaloniaFact]
    public void ARunningHelperHangsUnderItsParentAndGoesWhenItEnds()
    {
        Faces();
        Publish(helperRunning: true);
        var manager = Manager(_dir);
        manager.ScanAndUpdate();

        var windows = Field<Dictionary<string, OrbWindow>>(manager, "_windows");
        var status = Field<Dictionary<string, SessionStatus>>(manager, "_statuses")[Helper];
        Assert.Equal(Parent, status.Lead);
        Assert.Equal("Mags: team check-in", status.Agent);
        Assert.Equal("Mags: team check-in", status.Title);
        Assert.Contains(LinkPairs(), p => p.Member == windows[Helper] && p.Lead == windows[Parent]);

        // No persona yet: initials, and not the parent agent's face.
        Assert.False(windows[Helper].FindControl<Image>("AvatarImage")!.IsVisible);
        Assert.True(windows[Parent].FindControl<Image>("AvatarImage")!.IsVisible);
        Assert.NotEqual(Initials(windows[Parent]), Initials(windows[Helper]));

        Publish(helperRunning: false);
        manager.ScanAndUpdate();
        Assert.DoesNotContain(Helper, windows.Keys);
        Assert.Contains(Parent, windows.Keys);
    }

    [AvaloniaFact]
    public void APersonaGivesTheOrbAndItsPanelTheHelpersNameAndPicture()
    {
        Faces();
        Publish(helperRunning: true);
        var manager = Manager(_dir);
        manager.ScanAndUpdate();

        // A panel opened before the persona is found, then the persona lands.
        var orb = Field<Dictionary<string, OrbWindow>>(manager, "_windows")[Helper];
        ChatPanel.OpenFor(orb, new FakeChatSession(null) { SessionId = Helper, DisplayName = "Mags: team check-in" });
        Dispatcher.UIThread.RunJobs();
        var panel = ChatPanel.PanelFor(Helper)!;
        Assert.Equal("Mags: team check-in", panel.FindControl<TextBlock>("TitleText")!.Text);

        OpenClawHelperPersonas.SetForTests("fern", "mags", new(null, null, Png()));
        manager.ScanAndUpdate();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Mags", Field<Dictionary<string, SessionStatus>>(manager, "_statuses")[Helper].Agent);
        Assert.True(orb.FindControl<Image>("AvatarImage")!.IsVisible);

        Assert.Equal("Mags", SessionIdentity.NameFor(Helper));
        Assert.NotNull(SessionIdentity.For(Helper).Avatar);
        Assert.NotSame(SessionIdentity.For(Helper).Avatar, SessionIdentity.For(Parent).Avatar);

        Assert.Equal("Mags", panel.FindControl<TextBlock>("TitleText")!.Text);
    }

    // A reconnect drops the personas; the bitmap cache must not go on answering
    // for a helper that no longer has a picture, nor with the one from before.
    [AvaloniaFact]
    public void AHelperNeverWearsAPictureItNoLongerHas()
    {
        Faces();
        Publish(helperRunning: true);
        OpenClawHelperPersonas.SetForTests("fern", "mags", new(null, null, Png()));
        var before = OpenClawSessions.AvatarForSession(Helper);
        Assert.NotNull(before);

        OpenClawHelperPersonas.Clear();
        Assert.Null(OpenClawSessions.AvatarForSession(Helper));
        OpenClawHelperPersonas.SetForTests("fern", "mags", new(null, null, null));
        Assert.Null(OpenClawSessions.AvatarForSession(Helper));

        OpenClawHelperPersonas.SetForTests("fern", "mags", new(null, null, Png(SKColors.Teal)));
        Assert.NotSame(before, OpenClawSessions.AvatarForSession(Helper));
    }

    [AvaloniaTheory]
    [InlineData("Mags", "Mags", "Mags")]
    [InlineData("MenuUX", "backlog check", "MenuUX · backlog check")]
    public void TheMenuHeaderSaysANameOnce(string agent, string title, string expected)
    {
        var orb = new OrbWindow(Helper);
        orb.UpdateFrom(new SessionStatus
        {
            Source = SessionSource.OpenClaw, State = "idle", Title = title, Agent = agent, Lead = Parent,
        });

        Assert.Equal(expected, orb.FindControl<MenuItem>("SessionInfoItem")!.Header);
    }

    [AvaloniaFact]
    public void HidingTheParentOrbHidesItsHelper()
    {
        Publish(helperRunning: true);
        OrbweaverSettings.HideOrb(HiddenOrbs.Describe(
            Parent, new SessionStatus { Source = SessionSource.OpenClaw, State = "idle" }, DateTime.UtcNow, null));
        var manager = Manager(_dir);
        manager.ScanAndUpdate();

        var windows = Field<Dictionary<string, OrbWindow>>(manager, "_windows");
        Assert.DoesNotContain(Parent, windows.Keys);
        Assert.DoesNotContain(Helper, windows.Keys);
    }
}
