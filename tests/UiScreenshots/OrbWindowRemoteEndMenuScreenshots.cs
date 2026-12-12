using Avalonia.Controls;
using Avalonia.Headless.XUnit;

namespace Orbweaver.Tests;

// CB-437: a remote orb's right-click menu with its End row refused — the one
// state this ticket adds that a reviewer cannot get from the plain row, which
// already exists. "Couldn't end: …" with the far desk's own sentence, on the
// row that asked.
//
// Same harness as OrbWindowOpenClawMenuScreenshots: the real menu opened on a
// shown orb, the window widened for the capture alone so the overlay has room,
// and the request answered through the orb's seam so no peer link is involved.
public class OrbWindowRemoteEndMenuScreenshots
{
    private static OrbWindow RemoteOrb(PeerEndResult answer)
    {
        var orb = new OrbWindow("rc:.claude:sid:abc")
        {
            PeerOnline = _ => true,
            RemoteEndAction = (_, _, _) => Task.FromResult(answer),
        };

        orb.UpdateFrom(new SessionStatus
        {
            Source = SessionSource.RemoteControl,
            RemoteCli = MirrorProtocol.CliClaudeCode,
            RemoteMachine = "far-mac",
            RemoteRoute = "sid:abc",
            RemoteEnd = 1,
            State = "idle",
            Title = "job-hunter",
        });

        return orb;
    }

    private static void CaptureMenu(OrbWindow orb, string fileName)
    {
        orb.Show();
        orb.Width = 360;
        orb.Height = 560;
        ScreenshotHelper.Flush();

        var root = orb.FindControl<Grid>("Root")!;
        var menu = root.ContextMenu!;
        menu.Open(root);
        ScreenshotHelper.Flush();

        try
        {
            ScreenshotHelper.CaptureControl(menu, fileName);
        }
        finally
        {
            menu.Close();
        }
    }

    [AvaloniaFact]
    public async Task ARefusedRemoteEndShowsTheFarDesksSentenceOnTheRow()
    {
        var orb = RemoteOrb(PeerEndResult.Fail(
            PeerEndCodes.HostingDaemon, "it is hosting 2 background jobs that would stop with it."));

        await orb.EndRemoteAsync();

        CaptureMenu(orb, "orb-window-remote-end-refused.png");
    }

    [AvaloniaFact]
    public void ARemoteOrbOffersEndInItsPlainWords()
    {
        CaptureMenu(RemoteOrb(new PeerEndResult(true, PeerEndCodes.Ended)), "orb-window-remote-end-offered.png");
    }
}
