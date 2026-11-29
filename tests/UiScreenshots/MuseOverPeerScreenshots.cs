using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-521 round 2: another desktop's Muse orbs as they look on this one, drawn through real Skia. The far
// roster is turned into statuses the way the scan does it, so the badge, the kind marks, the dimming and the
// hover words are the real ones. The hover itself is a native popup the headless renderer does not draw, so
// its content is rendered by the same ThoughtBubble the popup is made of.
public class MuseOverPeerScreenshots
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    private static SessionStatus Far(string title, MirrorProtocol.PeerMuse muse, string state = "idle", bool parked = false) => new()
    {
        Source = SessionSource.RemoteControl,
        RemoteCli = MirrorProtocol.CliMuse,
        State = state,
        Title = title,
        Cwd = "",
        Kind = MuseOverPeer.KindFor(muse),
        Heartbeat = muse.Kind == MirrorProtocol.MuseKindHeartbeat,
        HoverLines = MuseOverPeer.HoverLines(muse, Now),
        Presence = parked ? OrbPresence.Parked : OrbPresence.Present,
        Color = "#C04FD8",
    };

    private static OrbWindow Shown(string key, SessionStatus status, int x)
    {
        var orb = new OrbWindow(key) { Position = new Avalonia.PixelPoint(x, 40) };
        orb.UpdateFrom(status);
        orb.Show();
        return orb;
    }

    private static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();

    [AvaloniaFact]
    public void AnotherDesktopsMuseOrbs_MainWorkingSideTaskHeartbeatAndExpired()
    {
        var orbs = new List<OrbWindow>
        {
            Shown("rc:muse:main", Far("Aria", new MirrorProtocol.PeerMuse("chat", "Looking into it")), 40),
            Shown("rc:muse:s1", Far("Research", new MirrorProtocol.PeerMuse("chat"), "generating"), 140),
            Shown("rc:muse:task:t", Far("Daily digest", new MirrorProtocol.PeerMuse("cron", "on a schedule")), 240),
            Shown("rc:muse:task:h", Far("Heartbeat", new MirrorProtocol.PeerMuse("heartbeat")), 340),
            Shown("rc:muse:expired", Far("Muse", new MirrorProtocol.PeerMuse("chat", MuseScan.ExpiredLine), parked: true), 440),
        };
        try
        {
            ScreenshotHelper.Flush();
            ScreenshotHelper.SideBySide(orbs, "muse-over-peer-orbs.png");
        }
        finally { foreach (var o in orbs) o.Close(); }
    }

    [AvaloniaFact]
    public void AFarTasksHover_CadenceCountdownLastRunAndSummary()
    {
        var muse = new MirrorProtocol.PeerMuse("cron", "on a schedule", NextRun: Unix(Now.AddHours(3)),
            LastRun: Unix(Now.AddMinutes(-20)), LastStatus: "completed", LastSummary: "Sent the digest to 12 people");
        var window = new Avalonia.Controls.Window
        {
            Width = 340, Height = 140, SizeToContent = Avalonia.Controls.SizeToContent.Manual,
            Content = OrbWindow.ThoughtBubble("Daily digest", string.Join("\n", MuseOverPeer.HoverLines(muse, Now))),
        };
        try
        {
            window.Show();
            ScreenshotHelper.Flush();
            ScreenshotHelper.Capture(window, "muse-over-peer-task-hover.png");
        }
        finally { window.Close(); }
    }
}
