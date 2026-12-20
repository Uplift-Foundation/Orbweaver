using System.Reflection;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: what a person sees when a session cannot find tmux. The orb's tooltip
// leads with the warning, and the chat panel shows the headline and the fix,
// for a local session and for one on another desk (which names the machine),
// read-only or not. And the Settings switch that turns the ~/.zshenv block on
// and off: it applies at once through a runner seam (a fake here), says what
// happened on a line under it, and is not there at all on Windows.
//
// "Settings" because the panel and the switch read and write the settings static.
[Collection("Settings")]
public class TmuxWarningUiTests : IDisposable
{
    private readonly string _statusDir = Path.Combine(Path.GetTempPath(), "cb-tmuxwarn-" + Guid.NewGuid());
    private readonly SettingsDirScope _settings = new();
    private readonly List<string> _toClean = new();

    public TmuxWarningUiTests() => Directory.CreateDirectory(_statusDir);

    public void Dispose()
    {
        foreach (var id in _toClean) ChatPanel.HideFor(id);
        RemoteControlSessions.SetSnapshotForTests(Array.Empty<RemoteControlSessions.Remote>());
        OrbweaverSettings.HeadlessShellPath = true;
        try { Directory.Delete(_statusDir, recursive: true); } catch { }
        _settings.Dispose();
    }

    private const string Cwd = "/Users/user/project";

    private static SessionStatus Local(bool missing, string pane = "%3") => new()
    {
        Source = SessionSource.ClaudeCode, State = "idle", Cwd = Cwd, TmuxPane = pane, TmuxMissing = missing,
    };

    private static SessionStatus Far(string? warn, string machine = "mini") => new()
    {
        Source = SessionSource.RemoteControl, State = "idle", Title = "far", RemoteMachine = machine,
        RemoteRoute = "s:far", RemoteWarn = warn,
    };

    // Never closed: closing a headless OrbWindow corrupts a process-wide FontManager resource (ChatPanelTests).
    private static OrbWindow Orb(SessionStatus status)
    {
        var orb = new OrbWindow(Guid.NewGuid().ToString());
        orb.UpdateFrom(status);
        return orb;
    }

    private FakeChatSession Fake(bool readOnly = false)
    {
        var id = "tmux-warn-" + Guid.NewGuid();
        _toClean.Add(id);
        return new FakeChatSession(null) { SessionId = id, DisplayName = "Adrienne", IsReadOnly = readOnly };
    }

    private static ChatPanel Open(OrbWindow orb, FakeChatSession session)
    {
        ChatPanel.OpenFor(orb, session);
        Dispatcher.UIThread.RunJobs();
        return ChatPanelTestAccess.Instance!;
    }

    // --- the orb's tooltip -------------------------------------------------

    [AvaloniaFact]
    public void ALocalOrbWhoseTmuxIsMissingLeadsItsTipWithTheWarningAboveTheFolder()
    {
        Assert.Equal(TmuxReach.Headline + "\n" + Cwd, Orb(Local(missing: true)).TipBody);
    }

    [AvaloniaFact]
    public void ALocalOrbWhoseTmuxWasFoundKeepsItsTipAsItWas()
    {
        Assert.Equal(Cwd, Orb(Local(missing: false)).TipBody);
    }

    [AvaloniaFact]
    public void TheWarningGoesWhenTheHookWritesAgainWithTmuxFound()
    {
        var orb = Orb(Local(missing: true));

        orb.UpdateFrom(Local(missing: false));

        Assert.Equal(Cwd, orb.TipBody);
    }

    [AvaloniaFact]
    public void AnOrbWithNoFolderStillShowsTheWarningAlone()
    {
        var status = Local(missing: true);
        status.Cwd = "";

        Assert.Equal(TmuxReach.Headline, Orb(status).TipBody);
    }

    [AvaloniaFact]
    public void AFarOrbCarryingTheCodeShowsTheSameWarningAndAnUnknownCodeShowsNothing()
    {
        Assert.Equal(TmuxReach.Headline, Orb(Far("tmux_unreachable")).TipBody);
        Assert.Null(Orb(Far("disk_full")).TipBody);
        Assert.Null(Orb(Far(null)).TipBody);
    }

    private SessionManager NewManager() => (SessionManager)typeof(SessionManager)
        .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, new[] { typeof(string) })!
        .Invoke(new object[] { _statusDir });

    [AvaloniaFact]
    public void AFarRosterRowWithTheCodeReachesTheNearOrbThroughARealScan()
    {
        OrbweaverSettings.PeerLinkEnabled = true;
        RemoteControlSessions.SetSnapshotForTests(new[]
        {
            new RemoteControlSessions.Remote("lost", "mini", "idle", DateTime.UtcNow, ".claude", Route: "s:lost",
                Cli: MirrorProtocol.CliClaudeCode, Warn: "tmux_unreachable"),
            new RemoteControlSessions.Remote("fine", "mini", "idle", DateTime.UtcNow, ".claude", Route: "s:fine",
                Cli: MirrorProtocol.CliClaudeCode),
        });
        var m = NewManager();
        m.ScanAndUpdate();

        var windows = (Dictionary<string, OrbWindow>)typeof(SessionManager)
            .GetField("_windows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m)!;

        Assert.Equal(TmuxReach.Headline, windows["rc:.claude:s:lost"].TipBody);
        Assert.NotEqual(TmuxReach.Headline, windows["rc:.claude:s:fine"].TipBody);
    }

    // --- the chat panel ----------------------------------------------------

    [AvaloniaFact]
    public void TheChatPanelShowsTheHeadlineAndTheFixForALocalSession()
    {
        var panel = Open(Orb(Local(missing: true)), Fake());

        Assert.True(panel.TmuxWarningVisible);
        Assert.Equal(TmuxReach.Headline + "\n" + TmuxReach.Fix(null), panel.TmuxWarningTextValue);
        Assert.DoesNotContain(" on ", panel.TmuxWarningTextValue!.Split('\n')[1].Split("Settings")[1]);
    }

    [AvaloniaFact]
    public void TheWarningShowsWhetherOrNotThePanelIsReadOnly()
    {
        Assert.True(Open(Orb(Local(missing: true)), Fake(readOnly: true)).TmuxWarningVisible);
        Assert.True(Open(Orb(Local(missing: true)), Fake(readOnly: false)).TmuxWarningVisible);
    }

    [AvaloniaFact]
    public void ThePanelStaysQuietWhenTmuxWasFound()
    {
        var panel = Open(Orb(Local(missing: false)), Fake());

        Assert.False(panel.TmuxWarningVisible);
        Assert.Equal("", panel.TmuxWarningTextValue);
    }

    [AvaloniaFact]
    public void ThePanelNamesTheFarMachineInTheFix()
    {
        var panel = Open(Orb(Far("tmux_unreachable", "Warrens-Mini")), Fake());

        Assert.True(panel.TmuxWarningVisible);
        Assert.EndsWith("in Orbweaver's Settings on Warrens-Mini and start it again.", panel.TmuxWarningTextValue);
    }

    [AvaloniaFact]
    public void ThePanelFollowsTheOrbWhenTheHookWritesAgainWhileItIsOpen()
    {
        var orb = Orb(Local(missing: true));
        var panel = Open(orb, Fake());
        Assert.True(panel.TmuxWarningVisible);

        orb.UpdateFrom(Local(missing: false));

        Assert.False(panel.TmuxWarningVisible);
    }

    [AvaloniaFact]
    public void AReusedPanelDoesNotCarryTheWarningToTheNextConversation()
    {
        Open(Orb(Local(missing: true)), Fake());

        var panel = Open(Orb(Local(missing: false)), Fake());

        Assert.False(panel.TmuxWarningVisible);
    }

    // --- the Settings switch -----------------------------------------------

    private static SettingsWindow NewSettings()
    {
        OrbweaverSettings.ReloadForTests();
        return (SettingsWindow)typeof(SettingsWindow)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!.Invoke(null);
    }

    private static IEnumerable<T> Descendants<T>(Control root) where T : Control
    {
        if (root is T self) yield return self;
        var children = root switch
        {
            Panel panel => panel.Children.OfType<Control>(),
            Decorator decorator when decorator.Child is Control only => new[] { only },
            ContentControl holder when holder.Content is Control only => new[] { only },
            _ => Enumerable.Empty<Control>()
        };
        foreach (var child in children)
        foreach (var found in Descendants<T>(child))
            yield return found;
    }

    private static void Wait(Task task)
    {
        for (var i = 0; i < 400 && !task.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(task.IsCompleted, "the switch never finished applying");
    }

    private static HookInstallResult Ok() => new(HookInstallOutcome.Ok, "headless-path.sh", 0);

    [AvaloniaFact]
    public void TheRowIsOnMacWithItsLabelAndHelpAndNotOnWindows()
    {
        var window = NewSettings();

        var mac = window.HeadlessShellRows(macOs: true);
        var text = string.Join(" | ", mac.SelectMany(Descendants<TextBlock>).Select(t => t.Text));

        Assert.Contains("Let SSH commands find tmux", text);
        Assert.Contains("Adds a marked block to ~/.zshenv so commands run over ssh find tmux and agent CLIs.", text);
        Assert.Empty(window.HeadlessShellRows(macOs: false));
    }

    [AvaloniaFact]
    public void TheSwitchReflectsTheSettingAndDefaultsOn()
    {
        OrbweaverSettings.ReloadForTests();
        Assert.True(OrbweaverSettings.HeadlessShellPath);
        OrbweaverSettings.HeadlessShellPath = false;

        var off = NewSettings().HeadlessShellRows(true).SelectMany(r =>
            Descendants<ToggleSwitch>(r).Select(t => t.IsChecked ?? false)
                .Concat(Descendants<CheckBox>(r).Select(c => c.IsChecked ?? false))).Single();

        Assert.False(off);
    }

    [AvaloniaFact]
    public void FlippingTheSwitchSavesAndCallsTheRunnerAtOnceBothWays_AndSaysWhatHappened()
    {
        var window = NewSettings();
        var calls = new List<bool>();
        window.HeadlessShellRunner = on => { lock (calls) calls.Add(on); return Ok(); };
        var rows = window.HeadlessShellRows(true);

        void Flip(bool to)
        {
            foreach (var t in rows.SelectMany(Descendants<ToggleSwitch>)) t.IsChecked = to;
            foreach (var c in rows.SelectMany(Descendants<CheckBox>)) c.IsChecked = to;
        }

        Flip(false);
        Assert.False(OrbweaverSettings.HeadlessShellPath);
        Wait(window.HeadlessShellApplied);
        Assert.Equal([false], calls);
        Assert.Equal("Removed the block from ~/.zshenv.", window.HeadlessShellStatusText);

        Flip(true);
        Assert.True(OrbweaverSettings.HeadlessShellPath);
        Wait(window.HeadlessShellApplied);
        Assert.Equal([false, true], calls);
        Assert.Equal("Added the block to ~/.zshenv.", window.HeadlessShellStatusText);
    }

    [AvaloniaFact]
    public void AFailingRunnerIsSaidOnTheLineNotInADialog_AndAThrowingOneToo()
    {
        var window = NewSettings();
        window.HeadlessShellRunner = _ => new HookInstallResult(HookInstallOutcome.Failed, "headless-path.sh", 1,
            Error: "headless-path: damaged markers in /x (start with no end), nothing written\n");

        window.OnHeadlessShellPathToggled(true);
        Wait(window.HeadlessShellApplied);
        Assert.StartsWith("Couldn't add the block to ~/.zshenv: it exited with code 1 (headless-path: damaged markers", window.HeadlessShellStatusText);

        window.HeadlessShellRunner = _ => throw new InvalidOperationException("no bash");
        window.OnHeadlessShellPathToggled(false);
        Wait(window.HeadlessShellApplied);
        Assert.StartsWith("Couldn't remove the block from ~/.zshenv: no bash.", window.HeadlessShellStatusText);
    }

    [AvaloniaFact]
    public void TheSwitchIsInTheClaudeCodeSectionOnlyWhereTheRowsAre()
    {
        var window = NewSettings();
        var text = string.Join(" | ", window.ClaudeCodeSection().SelectMany(Descendants<TextBlock>).Select(t => t.Text));

        Assert.Equal(OperatingSystem.IsMacOS(), text.Contains("Let SSH commands find tmux"));
    }
}
