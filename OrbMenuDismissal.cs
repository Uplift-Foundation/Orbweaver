using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Orbweaver
{
    // CB-587. An orb window is Topmost and ShowActivated="False", so it is never
    // the active window, and Avalonia's popup light-dismiss (which needs the owner
    // active and receiving input) and Escape (which needs focus inside the menu)
    // never fire. The menu stayed up until a row was chosen.
    //
    // While the menu is open this activates the owner, so the platform's own
    // light-dismiss and Escape can work, and in case that is not enough closes
    // the menu itself on Escape (whether the key reaches the menu or the activated owner), on the owner losing activation, and on a pointer
    // press landing on the owner (a click on the same orb, a right-click on it
    // again). A press inside the popup never reaches the owner, so a row that
    // stays open on click (End this session, remote) is untouched.
    internal static class OrbMenuDismissal
    {
        // Wires one menu to its owner for the life of the window. Safe to call once
        // per menu; the per-open handlers are added on Opened and removed on Closed.
        internal static void Attach(Window owner, ContextMenu menu)
        {
            EventHandler<KeyEventArgs> keyDown = (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                menu.Close();
                e.Handled = true;
            };
            EventHandler<PointerPressedEventArgs> pressed = (_, _) => CloseIfOpen(menu);
            EventHandler deactivated = (_, _) => Dispatcher.UIThread.Post(
                () => { if (!owner.IsActive) CloseIfOpen(menu); }, DispatcherPriority.Background);

            menu.Opened += (_, _) =>
            {
                menu.AddHandler(InputElement.KeyDownEvent, keyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                owner.AddHandler(InputElement.KeyDownEvent, keyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                owner.AddHandler(InputElement.PointerPressedEvent, pressed, RoutingStrategies.Tunnel, handledEventsToo: true);
                owner.Deactivated += deactivated;
                owner.Activate();
            };
            menu.Closed += (_, _) =>
            {
                menu.RemoveHandler(InputElement.KeyDownEvent, keyDown);
                owner.RemoveHandler(InputElement.KeyDownEvent, keyDown);
                owner.RemoveHandler(InputElement.PointerPressedEvent, pressed);
                owner.Deactivated -= deactivated;
            };
        }

        private static void CloseIfOpen(ContextMenu menu)
        {
            if (menu.IsOpen) menu.Close();
        }
    }
}
