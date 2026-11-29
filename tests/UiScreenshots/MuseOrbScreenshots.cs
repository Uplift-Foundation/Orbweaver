using Avalonia.Headless.XUnit;
using Xunit;

namespace Orbweaver.Tests;

// CB-521: what a person sees of Muse on the desktop, drawn through real Skia: the main
// chat idle and working, a side chat, a scheduled task, and the dimmed main orb a lapsed
// sign-in leaves behind. One image so the Muse badge is judged against the others'
// together, which is the check the plan asks for at orb size.
public class MuseOrbScreenshots
{
    private static SessionStatus Status(string title, string state = "idle", OrbPresence presence = OrbPresence.Present,
        SessionKind kind = SessionKind.Unknown, bool heartbeat = false, string[]? hover = null) => new()
    {
        Source = SessionSource.Muse, State = state, Title = title, Cwd = "", Presence = presence,
        Kind = kind, Heartbeat = heartbeat, HoverLines = hover ?? [],
    };

    private static OrbWindow Shown(string key, SessionStatus status, int x)
    {
        var orb = new OrbWindow(key) { Position = new Avalonia.PixelPoint(x, 40) };
        orb.UpdateFrom(status);
        orb.Show();
        return orb;
    }

    [AvaloniaFact]
    public void MuseOrbs_MainSideTaskAndExpired()
    {
        var orbs = new List<OrbWindow>
        {
            Shown("muse:main", Status("Muse"), 40),
            Shown("muse:s1", Status("Research side chat", "generating"), 140),
            Shown("muse:task:t", Status("Daily digest", kind: SessionKind.Cron, hover: ["daily", "next run in 5 m"]), 240),
            Shown("muse:task:h", Status("Heartbeat", kind: SessionKind.Cron, heartbeat: true), 340),
            Shown("muse:expired", Status("Muse", presence: OrbPresence.Parked, hover: [MuseScan.ExpiredLine]), 440),
        };
        try
        {
            ScreenshotHelper.Flush();
            ScreenshotHelper.SideBySide(orbs, "muse-orbs.png");
        }
        finally { foreach (var o in orbs) o.Close(); }
    }
}
