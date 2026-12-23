using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests;

// CB-587: an orb's right-click menu has to be dismissable without choosing a row.
// The orb window is Topmost and never activated, so neither Avalonia's light-dismiss
// nor Escape reached the menu. Each way of looking away is driven here the way the
// platform delivers it: a key press on the menu, the window's own Deactivated
// callback, a pointer press on the owner window. None may fire a row's Click.
//
// [Collection("Settings")]: constructing an OrbWindow reads a colour setting.
[Collection("Settings")]
public class OrbMenuDismissTests
{
    private static void Flush() => Dispatcher.UIThread.RunJobs();

    private static (OrbWindow Orb, ContextMenu Menu, Func<int> Clicks) OpenOrbMenu()
    {
        var orb = new OrbWindow(Guid.NewGuid().ToString());
        orb.UpdateFrom(new SessionStatus
        {
            Source = SessionSource.ClaudeCode, State = "idle", SessionPid = 4321, Cwd = "/Users/user/project",
        });
        orb.Show();
        var menu = orb.FindControl<Grid>("Root")!.ContextMenu!;
        var clicks = 0;
        foreach (var item in menu.Items) if (item is MenuItem m) m.Click += (_, _) => clicks++;
        menu.Open(orb.FindControl<Grid>("Root")!);
        Flush();
        Assert.True(menu.IsOpen);
        return (orb, menu, () => clicks);
    }

    // A press delivered to the owner window's own content, the way the platform does
    // for a click on the orb. (The headless popup is an overlay inside the window, so a
    // hit-tested MouseDown would land on the menu; a real popup is its own window.)
    private static void PressOn(Window owner, Control target)
    {
        var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        target.RaiseEvent(new PointerPressedEventArgs(
            target, pointer, owner, new Point(28, 28), 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None));
    }

    private static void PressEscape(ContextMenu menu) =>
        menu.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = menu,
        });

    [AvaloniaFact]
    public void EscapeClosesTheOrbMenuWithoutChoosingARow()
    {
        var (_, menu, clicks) = OpenOrbMenu();

        PressEscape(menu);
        Flush();

        Assert.False(menu.IsOpen);
        Assert.Equal(0, clicks());
    }

    [AvaloniaFact]
    public void LosingActivationClosesTheOrbMenuWithoutChoosingARow()
    {
        var (orb, menu, clicks) = OpenOrbMenu();

        ChatPanelTestAccess.Deactivate(orb);
        Flush();

        Assert.False(menu.IsOpen);
        Assert.Equal(0, clicks());
    }

    [AvaloniaFact]
    public void APressOnTheOrbClosesItsOpenMenuWithoutChoosingARow()
    {
        var (orb, menu, clicks) = OpenOrbMenu();

        PressOn(orb, orb.FindControl<Grid>("Root")!);
        Flush();

        Assert.False(menu.IsOpen);
        Assert.Equal(0, clicks());
    }

    [AvaloniaFact]
    public void OpeningTheMenuActivatesTheOrbWindow()
    {
        var (orb, _, _) = OpenOrbMenu();

        Assert.True(orb.IsActive);
    }

    // The control: a stay-open row (End this session, on a remote orb) keeps the
    // menu up while its report is read.
    [AvaloniaFact]
    public async Task ClickingAStayOpenRowDoesNotCloseTheMenu()
    {
        var answer = new TaskCompletionSource<PeerEndResult>();
        var orb = new OrbWindow("rc:.claude:sid:abc")
        {
            PeerOnline = machine => machine == "mini",
            RemoteEndAction = (_, _, _) => answer.Task,
        };
        orb.UpdateFrom(new SessionStatus
        {
            Source = SessionSource.RemoteControl, RemoteCli = "claude", RemoteMachine = "mini",
            RemoteRoute = "sid:abc", RemoteEnd = 1, State = "idle", Title = "job-hunter",
        });
        orb.Show();
        var menu = orb.FindControl<Grid>("Root")!.ContextMenu!;
        menu.Open(orb.FindControl<Grid>("Root")!);
        Flush();

        Assert.Null(orb.ClickMenuItemForTest("end"));
        Flush();

        Assert.True(menu.IsOpen);
        answer.SetResult(new PeerEndResult(false, PeerEndCodes.EndFailed));
        await Task.Yield();
    }

    // The account orb's menu is the same window recipe and gets the same three ways out.
    private static (AccountOrbWindow Orb, ContextMenu Menu) OpenAccountMenu()
    {
        var orb = new AccountOrbWindow("acct-" + Guid.NewGuid());
        orb.Show();
        var root = orb.FindControl<Canvas>("Root")!;
        root.ContextMenu!.Open(root);
        Flush();
        Assert.True(root.ContextMenu.IsOpen);
        return (orb, root.ContextMenu);
    }

    [AvaloniaFact]
    public void EscapeClosesTheAccountOrbMenu()
    {
        var (_, menu) = OpenAccountMenu();
        PressEscape(menu);
        Flush();
        Assert.False(menu.IsOpen);
    }

    [AvaloniaFact]
    public void LosingActivationClosesTheAccountOrbMenu()
    {
        var (orb, menu) = OpenAccountMenu();
        ChatPanelTestAccess.Deactivate(orb);
        Flush();
        Assert.False(menu.IsOpen);
    }

    [AvaloniaFact]
    public void APressOnTheAccountOrbClosesItsOpenMenu()
    {
        var (orb, menu) = OpenAccountMenu();
        PressOn(orb, orb.FindControl<Canvas>("Root")!);
        Flush();
        Assert.False(menu.IsOpen);
    }
}
