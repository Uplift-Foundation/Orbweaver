using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace Orbweaver.UiTests;

// CB-536: a click on a group's desktop caption turns it into a box that renames
// the group. Real caption windows on the headless platform, real clicks and key
// events; the native activation behind GroupBackdrops.CaptionActivationForTests
// is swapped for a recorder, since the real one talks to the window server.
[Collection("Settings")]
public class GroupCaptionEditTests : IDisposable
{
    private readonly List<OrbWindow> _orbs = new();
    private readonly List<string> _groups = new();
    private readonly List<bool> _activations = new();
    private readonly List<bool> _demotes = new();
    private readonly Func<OrbWindow, (Point Centre, double Scale)?> _measure = GroupBackdrops.Measure;
    private readonly bool _names = OrbweaverSettings.GroupNamesVisible;

    public GroupCaptionEditTests()
    {
        GroupBackdrops.Measure = o => (new Point(o.Position.X + o.CentreDip, o.Position.Y + o.CentreDip), 1.0);
        GroupBackdrops.CaptionActivationForTests = (_, begin, demote) => { _activations.Add(begin); if (!begin) _demotes.Add(demote); };
        GroupBackdrops.AppIsRegularForTests = () => false;
        Reset();
    }

    private static void Reset()
    {
        GroupBackdrops.Update(Array.Empty<BackdropSpec>());
        GroupBackdrops.ParkAll();
        GroupBackdrops.SetNamesVisible(false);
        GroupBackdrops.SetOutlinesVisible(true);
        GroupBackdrops.SetArranged(true);
        GroupBackdrops.SetLooseOrbs(Array.Empty<OrbWindow>());
    }

    public void Dispose()
    {
        Reset();
        foreach (var o in _orbs) o.Close();
        foreach (var id in _groups) OrbweaverSettings.DeleteOrbGroup(id);
        OrbweaverSettings.GroupNamesVisible = _names;
        GroupBackdrops.Measure = _measure;
        GroupBackdrops.CaptionActivationForTests = null;
        GroupBackdrops.AppIsRegularForTests = null;
    }

    private string Setup(string? name)
    {
        var group = OrbweaverSettings.CreateOrbGroup("circle");
        _groups.Add(group.Id);
        if (name is not null) OrbweaverSettings.RenameOrbGroup(group.Id, name);
        var orbs = new List<OrbWindow>();
        for (var i = 0; i < 2; i++)
        {
            var o = new OrbWindow(group.Id + i) { Position = new PixelPoint(300 + i * 100, 300) };
            o.Show();
            _orbs.Add(o);
            orbs.Add(o);
        }

        GroupBackdrops.SetNamesVisible(true);
        GroupBackdrops.Update(new[] { new BackdropSpec(group.Id, "circle", orbs, null) });
        return group.Id;
    }

    private static string NameOf(string id) =>
        OrbweaverSettings.OrbGroupList().First(g => g.Id == id).Name ?? "";

    private static Window Caption(string id) => GroupBackdrops.CaptionWindowFor(id)!;

    private static TextBox Click(string id)
    {
        var w = Caption(id);
        w.MouseDown(new Point(2, 2), MouseButton.Left);
        return Assert.IsType<TextBox>(w.Content);
    }

    private static void Press(TextBox box, Key key) =>
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    private static void Blur(TextBox box) =>
        box.RaiseEvent(new FocusChangedEventArgs(InputElement.LostFocusEvent));

    // What the backdrop reports once the next Refresh has re-read the table, which is
    // what the app's own scan does after any settings change.
    private static string Shown(string id)
    {
        GroupBackdrops.Refresh();
        return GroupBackdrops.CaptionOf(id)!.Value.Text!;
    }

    [AvaloniaFact]
    public void AClickTurnsTheCaptionIntoABoxHoldingTheName()
    {
        var id = Setup("Evidence");
        var before = GroupBackdrops.CaptionOf(id)!.Value;
        Assert.False(before.ClickThrough);

        var box = Click(id);

        Assert.Equal("Evidence", box.Text);
        Assert.Equal(new[] { true }, _activations);
        // The box is wider than a short name, about the caption's own centre.
        Assert.True(Caption(id).Width >= GroupCaption.EditMinWidthDip - 1e-6);
        var centre = Caption(id).Position.X + Caption(id).Width / 2;
        Assert.Equal(before.Rect.Center.X, centre, 1);
    }

    [AvaloniaFact]
    public void TypingAndEnterRenamesTheGroupAndTheCaptionShowsIt()
    {
        var id = Setup("Evidence");
        var box = Click(id);

        box.Text = "  Suspects ";
        Press(box, Key.Enter);

        Assert.Equal("Suspects", NameOf(id));
        Assert.IsType<TextBlock>(Caption(id).Content);
        Assert.Equal("Suspects", ((TextBlock)Caption(id).Content!).Text);
        Assert.Equal("Suspects", Shown(id));
        Assert.Equal(new[] { true, false }, _activations);
        // Back to the text's own size.
        Assert.True(Caption(id).Width < GroupCaption.EditMinWidthDip);
    }

    [AvaloniaFact]
    public void EscapeRestoresTheNameAndWritesNothing()
    {
        var id = Setup("Evidence");
        var box = Click(id);

        box.Text = "Nope";
        Press(box, Key.Escape);

        Assert.Equal("Evidence", NameOf(id));
        Assert.Equal("Evidence", ((TextBlock)Caption(id).Content!).Text);
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void ABlankNameIsIgnored()
    {
        var id = Setup("Evidence");
        var box = Click(id);

        box.Text = "   ";
        Press(box, Key.Enter);

        Assert.Equal("Evidence", NameOf(id));
        Assert.Equal("Evidence", ((TextBlock)Caption(id).Content!).Text);
    }

    [AvaloniaFact]
    public void AnUnchangedNameWritesNothing()
    {
        var id = Setup("Evidence");
        var box = Click(id);

        Press(box, Key.Enter);

        Assert.Equal("Evidence", NameOf(id));
        Assert.IsType<TextBlock>(Caption(id).Content);
    }

    [AvaloniaFact]
    public void LosingFocusSavesTheName()
    {
        var id = Setup("Evidence");
        var box = Click(id);

        box.Text = "Alibis";
        Blur(box);

        Assert.Equal("Alibis", NameOf(id));
        Assert.Equal("Alibis", Shown(id));
    }

    [AvaloniaFact]
    public void EnterThenTheBlurItCausesSavesOnce()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Once";
        Press(box, Key.Enter);
        Assert.Equal("Once", NameOf(id));

        // Somebody else renames it; the blur the Enter caused, arriving late, must
        // not write "Once" back over it.
        OrbweaverSettings.RenameOrbGroup(id, "Elsewhere");
        Blur(box);
        Press(box, Key.Enter);

        Assert.Equal("Elsewhere", NameOf(id));
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void AClickOnTheCaptionNeverRaisesBackdropPressed()
    {
        var id = Setup("Evidence");
        var raised = 0;
        void Count(string g, PointerPressedEventArgs e, Window w) => raised++;
        GroupBackdrops.BackdropPressed += Count;
        try { Click(id); }
        finally { GroupBackdrops.BackdropPressed -= Count; }

        Assert.Equal(0, raised);
    }

    [AvaloniaFact]
    public void ARefreshDuringTheEditKeepsTheBoxItsTextAndItsWidth()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Half typed";
        var width = Caption(id).Width;

        GroupBackdrops.Refresh();
        GroupBackdrops.Update(new[] { new BackdropSpec(id, "circle", _orbs.Take(2).ToList(), null) });

        Assert.Same(box, Caption(id).Content);
        Assert.Equal("Half typed", box.Text);
        Assert.Equal(width, Caption(id).Width, 3);

        Press(box, Key.Enter);
        Assert.Equal("Half typed", Shown(id));
    }

    [AvaloniaFact]
    public void ParkingTheCaptionMidEditCancelsIt()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Lost";

        GroupBackdrops.SetNamesVisible(false);

        Assert.Equal("Evidence", NameOf(id));
        Assert.IsType<TextBlock>(Caption(id).Content);
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void ARightClickDoesNotStartAnEdit()
    {
        var id = Setup("Evidence");

        Caption(id).MouseDown(new Point(2, 2), MouseButton.Right);

        Assert.IsType<TextBlock>(Caption(id).Content);
        Assert.Empty(_activations);
    }

    [AvaloniaFact]
    public void ADefaultGroupNameCommittedUnchangedLeavesTheTableAsItWas()
    {
        // A table group is born with a default "Group N" name, which is what the
        // caption shows; committing it untouched must leave the table as it was.
        var id = Setup(null);
        var before = NameOf(id);
        Assert.StartsWith("Group ", Shown(id));
        var box = Click(id);
        Assert.StartsWith("Group ", box.Text);

        Press(box, Key.Enter);

        Assert.Equal(before, NameOf(id));

        // A real name typed over the fallback does save.
        box = Click(id);
        box.Text = "Real";
        Press(box, Key.Enter);
        Assert.Equal("Real", NameOf(id));
    }

    [AvaloniaFact]
    public void ThePressesOnTheCaptionNeverRaiseBackdropPressedWhileEditingEither()
    {
        var id = Setup("Evidence");
        var raised = 0;
        void Count(string g, PointerPressedEventArgs e, Window w) => raised++;
        GroupBackdrops.BackdropPressed += Count;
        try
        {
            Click(id);
            Caption(id).MouseDown(new Point(4, 4), MouseButton.Left);
        }
        finally { GroupBackdrops.BackdropPressed -= Count; }

        Assert.Equal(0, raised);
    }

    [AvaloniaFact]
    public void ShowingTheCaptionTakesNoFocusAndTheWindowIsTheTextsOwnSize()
    {
        var id = Setup("Evidence");
        var window = Caption(id);
        var rect = GroupBackdrops.CaptionOf(id)!.Value.Rect;

        Assert.False(window.ShowActivated);
        Assert.Empty(_activations);
        Assert.Equal(rect.Width, window.Width, 1);
        Assert.Equal(rect.Height, window.Height, 1);
        // A point just outside the text is outside the window.
        Assert.False(new Rect(window.Position.X, window.Position.Y, window.Width, window.Height)
            .Contains(new Point(rect.X - 2, rect.Center.Y)));
    }

    [AvaloniaFact]
    public void ARenameFromElsewhereMidEditDoesNotOverwriteTheTypedText()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Typing";

        OrbweaverSettings.RenameOrbGroup(id, "Elsewhere");
        GroupBackdrops.Refresh();

        Assert.Same(box, Caption(id).Content);
        Assert.Equal("Typing", box.Text);
    }

    [AvaloniaFact]
    public void ACaptionCanBeEditedAgainAfterACommit()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "First";
        Press(box, Key.Enter);

        box = Click(id);
        Assert.Equal("First", box.Text);
        box.Text = "Second";
        Press(box, Key.Enter);

        Assert.Equal("Second", NameOf(id));
        Assert.Equal(new[] { true, false, true, false }, _activations);
    }

    [AvaloniaFact]
    public void EscapeThenTheBlurItCausesWritesNothingAndEndsOnce()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Changed";

        Press(box, Key.Escape);
        Blur(box);

        Assert.Equal("Evidence", NameOf(id));
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void DeactivatingTheWindowCommitsTheTypedNameOnce()
    {
        var id = Setup("Evidence");
        var box = Click(id);
        box.Text = "Clicked away";

        Orbweaver.Tests.ChatPanelTestAccess.Deactivate(Caption(id));
        Blur(box);

        Assert.Equal("Clicked away", NameOf(id));
        Assert.IsType<TextBlock>(Caption(id).Content);
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void DeactivatingWithTheTextUnchangedWritesNothingButClosesTheBox()
    {
        var id = Setup("Evidence");
        Click(id);

        Orbweaver.Tests.ChatPanelTestAccess.Deactivate(Caption(id));

        Assert.Equal("Evidence", NameOf(id));
        Assert.IsType<TextBlock>(Caption(id).Content);
        Assert.Equal(new[] { true, false }, _activations);
    }

    [AvaloniaFact]
    public void TheActivationPolicyIsHandedBackOnlyIfThisEditPromotedIt()
    {
        var id = Setup("Evidence");

        // The app was a background one: this edit promoted it, so it demotes it.
        Press(Click(id), Key.Escape);
        Assert.Equal(new[] { true }, _demotes);

        // Settings (or similar) already made it regular: leave it so.
        GroupBackdrops.AppIsRegularForTests = () => true;
        Press(Click(id), Key.Escape);
        Assert.Equal(new[] { true, false }, _demotes);
    }

    [AvaloniaFact]
    public void ALongerNameWidensTheCaptionWindowAtOnceAboutTheSameCentre()
    {
        var id = Setup("Ab");
        var before = GroupBackdrops.CaptionOf(id)!.Value.Rect;
        var box = Click(id);
        box.Text = "A much longer group name";
        Press(box, Key.Enter);

        var w = Caption(id);
        Assert.True(w.Width > before.Width + 20);
        // Position is whole pixels, so allow the floor.
        Assert.InRange(Math.Abs(before.Center.X - (w.Position.X + w.Width / 2)), 0, 1);
        Assert.InRange(Math.Abs(before.Bottom - (w.Position.Y + w.Height)), 0, 1);
    }
}
