using System;
using System.Linq;
using System.Reflection;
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

    private static void PressKey(ContextMenu menu, Key key) =>
        menu.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = menu,
        });

    private static void PressEscape(ContextMenu menu) => PressKey(menu, Key.Escape);

    // The key goes in through the owner window, the way the platform delivers it to
    // whatever holds focus, so the menu's own built-in handling gets no head start.
    private static void KeyThroughOwner(Window owner, Key key) =>
        owner.KeyPress(key, RawInputModifiers.None, key == Key.Escape ? PhysicalKey.Escape : PhysicalKey.A, null);

    private static int DeactivatedHandlers(Window owner) =>
        ((Delegate?)typeof(Window).GetField("Deactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(owner))?.GetInvocationList().Length ?? 0;

    [AvaloniaFact]
    public void EscapeSentThroughTheOwnerClosesTheOrbMenuWithoutChoosingARow()
    {
        var (orb, menu, clicks) = OpenOrbMenu();

        KeyThroughOwner(orb, Key.Escape);
        Flush();

        Assert.False(menu.IsOpen);
        Assert.Equal(0, clicks());
    }

    [AvaloniaFact]
    public void AnotherKeyLeavesTheOrbMenuOpen()
    {
        var (orb, menu, _) = OpenOrbMenu();

        KeyThroughOwner(orb, Key.A);
        PressKey(menu, Key.A);
        Flush();

        Assert.True(menu.IsOpen);
    }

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
        orb.Activate();

        ChatPanelTestAccess.Deactivate(orb);
        Flush();

        Assert.False(orb.IsActive);
        Assert.False(menu.IsOpen);
        Assert.Equal(0, clicks());
    }

    [AvaloniaFact]
    public void TheOwnersDeactivatedHandlerIsRemovedWhenTheMenuCloses()
    {
        var orb = new OrbWindow(Guid.NewGuid().ToString());
        orb.Show();
        var menu = orb.FindControl<Grid>("Root")!.ContextMenu!;
        var before = DeactivatedHandlers(orb);

        menu.Open(orb.FindControl<Grid>("Root")!);
        Flush();
        Assert.Equal(before + 1, DeactivatedHandlers(orb));

        menu.Close();
        Flush();
        Assert.Equal(before, DeactivatedHandlers(orb));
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

    // A press on the orb window that is not a close gesture is not tested here; the control
    // below is the other half: a stay-open row clicked after the owner is active.
    [AvaloniaFact]
    public async Task ClickingAStayOpenRowAfterActivateKeepsTheMenuOpen()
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
        orb.Activate();
        Flush();

        Assert.Null(orb.ClickMenuItemForTest("end"));
        Flush();

        Assert.True(menu.IsOpen);
        Assert.True(orb.IsActive);
        answer.SetResult(new PeerEndResult(false, PeerEndCodes.EndFailed));
        await Task.Yield();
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

    [AvaloniaFact]
    public void OpeningTheMenuActivatesTheAccountOrbWindow()
    {
        var (orb, _) = OpenAccountMenu();

        Assert.True(orb.IsActive);
    }

    // Opening the popup can move focus and raise Deactivated; the owner is active again
    // by the time the check runs, so the menu must stay.
    [AvaloniaFact]
    public void AMomentaryDeactivationKeepsTheAccountOrbMenuOpen()
    {
        var (orb, menu) = OpenAccountMenu();

        ChatPanelTestAccess.Deactivate(orb);
        orb.Activate();
        Flush();

        Assert.True(orb.IsActive);
        Assert.True(menu.IsOpen);
    }

    [AvaloniaFact]
    public void EscapeSentThroughTheOwnerClosesTheAccountOrbMenu()
    {
        var (orb, menu) = OpenAccountMenu();
        KeyThroughOwner(orb, Key.Escape);
        Flush();
        Assert.False(menu.IsOpen);
    }
}
