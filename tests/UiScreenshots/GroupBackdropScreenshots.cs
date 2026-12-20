using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

// CB-268: what the group backdrops look like. A backdrop is a window of its own,
// so each is captured as a window — on a dark page, with a circle standing in for
// every orb it encloses at the orb's real radius (the orbs are separate windows
// and cannot be photographed inside another one) — and the pair is composed
// side by side. The circles are drawn from the same discs the outline was fitted
// to, so a ring that does not clear them would show here.
[Collection("Settings")]
public class GroupBackdropScreenshots : IDisposable
{
    private readonly List<OrbWindow> _orbs = new();
    private readonly Func<OrbWindow, (Point Centre, double Scale)?> _measure = GroupBackdrops.Measure;
    private readonly Func<double> _clock = BackdropMotion.Clock;

    public GroupBackdropScreenshots()
    {
        GroupBackdrops.Measure = o => (new Point(o.Position.X + o.CentreDip, o.Position.Y + o.CentreDip), 1.0);
        BackdropMotion.Enabled = false;
        GroupBackdrops.Update(Array.Empty<BackdropSpec>());
        GroupBackdrops.SetOutlinesVisible(true);
        GroupBackdrops.SetArranged(true);
        GroupBackdrops.SetLooseOrbs(Array.Empty<OrbWindow>());
        GroupBackdrops.PreviewPair(null);
        GroupBackdrops.Highlight(null);
    }

    public void Dispose()
    {
        GroupBackdrops.Update(Array.Empty<BackdropSpec>());
        GroupBackdrops.ParkAll();
        GroupBackdrops.SetArranged(true);
        GroupBackdrops.SetLooseOrbs(Array.Empty<OrbWindow>());
        GroupBackdrops.PreviewPair(null);
        GroupBackdrops.Measure = _measure;
        BackdropMotion.Enabled = true;
        BackdropMotion.Clock = _clock;
        foreach (var o in _orbs) o.Close();
    }

    private OrbWindow Orb(string id, int x, int y, bool member = false)
    {
        var orb = new OrbWindow(id);
        if (member) orb.SetTeamRole(true);
        orb.Position = new PixelPoint(x, y);
        orb.Show();
        _orbs.Add(orb);
        return orb;
    }

    // Puts the page behind the transparent window and a circle where each orb is.
    private static Window Dress(string groupId, IEnumerable<OrbWindow> orbs, string page = "#1E1E24")
    {
        var w = GroupBackdrops.WindowOf(groupId)!;
        var s = GroupBackdrops.StateOf(groupId)!.Value;

        // A pooled window comes back with the previous test's stage still in it:
        // take the outline back out of that rather than stacking stages.
        var shape = w.Content is Panel old ? old.Children[0] : (Control)w.Content!;
        if (w.Content is Panel prior) prior.Children.Clear();
        w.Content = null;

        // CB-282: the caption is a window of its own above the backdrop, so the
        // page is made taller by what sits above the backdrop window, and the
        // caption is drawn into it at the same spot, in the same colour.
        var caption = GroupBackdrops.CaptionOf(groupId);
        var lift = caption is { Visible: true } c ? Math.Max(0, s.Position.Y - c.Rect.Y) : 0;

        var stage = new Panel { Background = new SolidColorBrush(Color.Parse(page)) };
        shape.Margin = new Thickness(0, lift, 0, 0);
        stage.Children.Add(shape);
        if (caption is { Visible: true } cap)
        {
            stage.Children.Add(new TextBlock
            {
                Text = cap.Text,
                FontSize = GroupCaption.FontSizeDip,
                Foreground = new SolidColorBrush(cap.Colour),
                Margin = new Thickness(Math.Max(0, cap.Rect.X - s.Position.X), 0, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            });
            w.Height += lift;
        }

        foreach (var o in orbs)
        {
            var cx = o.Position.X + o.CentreDip - s.Position.X;
            var cy = o.Position.Y + o.CentreDip - s.Position.Y;
            stage.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = o.OrbRadius * 2,
                Height = o.OrbRadius * 2,
                Fill = new SolidColorBrush(Color.Parse(o.OrbRadius < 18 ? "#C97B4A" : "#5B8DEF")),
                Margin = new Thickness(cx - o.OrbRadius, cy - o.OrbRadius + lift, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            });
        }

        w.Content = stage;
        ScreenshotHelper.Flush();
        return w;
    }

    private readonly Dictionary<IReadOnlyList<OrbWindow>, GroupOutline.PlacedCurve?> _curves = new();

    // Orbs placed by the real arrangement (ComputeGroups, not hand-placed), so the
    // picture shows what a group looks like when the app laid it out, and the
    // curve is the one ComputeGroups reports. leadOf marks team members.
    private List<OrbWindow> Arranged(string prefix, string shape, int[] leadOf, PixelRect work)
    {
        var (at, groups) = OrbArrangement.ComputeGroups(
            leadOf.Length, leadOf, new int[leadOf.Length],
            new[] { new OrbArrangement.GroupLayout(shape, null) },
            new OrbArrangement.Layout(work, 1.0, shape, 1.0));

        var orbs = at.Select((p, i) => Orb($"{prefix}{i}", p.X, p.Y, member: leadOf[i] >= 0)).ToList();
        var g = groups[0];
        _curves[orbs] = g.CurveScale > 0 ? new GroupOutline.PlacedCurve(g.CurveCentre, g.CurveScale) : null;
        return orbs;
    }

    private GroupOutline.PlacedCurve? CurveOf(IReadOnlyList<OrbWindow> orbs) => _curves[orbs];

    private static readonly PixelRect Stage = new(0, 0, 900, 720);

    [AvaloniaFact]
    public void TwoUserGroupsEachInItsOwnShape()
    {
        var heart = Arranged("h", "heart", Enumerable.Repeat(-1, 10).ToArray(), Stage);
        var ring = Arranged("c", "circle", Enumerable.Repeat(-1, 8).ToArray(), Stage);

        GroupBackdrops.Update(new[]
        {
            new BackdropSpec("g-heart", "heart", heart, null, CurveOf(heart)),
            new BackdropSpec("g-circle", "circle", ring, null, CurveOf(ring))
        });

        ScreenshotHelper.SideBySide(new[] { Dress("g-heart", heart), Dress("g-circle", ring) },
            "group-backdrops-heart-and-circle.png");
    }

    // CB-282: the two groups with their names written above their outlines, in
    // each group's own stroke colour at full opacity.
    [AvaloniaFact]
    public void TwoGroupsWithTheirNamesShown()
    {
        var created = new List<string>();
        var namesBefore = OrbweaverSettings.GroupNamesVisible;
        try
        {
            var a = OrbweaverSettings.CreateOrbGroup("heart");
            var b = OrbweaverSettings.CreateOrbGroup("circle");
            created.Add(a.Id);
            created.Add(b.Id);
            OrbweaverSettings.RenameOrbGroup(a.Id, "Reviewers");
            OrbweaverSettings.RenameOrbGroup(b.Id, "Build farm");

            var heart = Arranged("nh", "heart", Enumerable.Repeat(-1, 10).ToArray(), Stage);
            var ring = Arranged("nc", "circle", Enumerable.Repeat(-1, 8).ToArray(), Stage);

            GroupBackdrops.SetNamesVisible(true);
            GroupBackdrops.Update(new[]
            {
                new BackdropSpec(a.Id, "heart", heart, new GroupStyle("#58A6FF", 0.7, null, null), CurveOf(heart)),
                new BackdropSpec(b.Id, "circle", ring, new GroupStyle("#FF7B72", 0.7, null, null), CurveOf(ring))
            });

            ScreenshotHelper.SideBySide(new[] { Dress(a.Id, heart), Dress(b.Id, ring) },
                "group-backdrops-names-shown.png");
        }
        finally
        {
            GroupBackdrops.SetNamesVisible(false);
            foreach (var id in created) OrbweaverSettings.DeleteOrbGroup(id);
            OrbweaverSettings.GroupNamesVisible = namesBefore;
        }
    }

    // CB-409: four groups in "Random per group" mode, none with an override, so
    // each wears the hue its id hashes to. Captured on a dark and on a light page
    // because the palette has to read on both.
    [AvaloniaFact]
    public void FourGroupsInRandomColourMode()
    {
        var created = new List<string>();
        var wasRandom = OrbweaverSettings.GroupColourRandom;
        try
        {
            OrbweaverSettings.GroupColourRandom = true;
            var shapes = new[] { "heart", "circle", "diamond", "star" };
            var small = new PixelRect(0, 0, 420, 420);
            var sets = new List<(string Id, List<OrbWindow> Orbs)>();
            foreach (var shape in shapes)
            {
                var g = OrbweaverSettings.CreateOrbGroup(shape);
                created.Add(g.Id);
                OrbweaverSettings.RenameOrbGroup(g.Id, shape);
                sets.Add((g.Id, Arranged("r" + shape, shape, Enumerable.Repeat(-1, 6).ToArray(), small)));
            }

            GroupBackdrops.SetNamesVisible(true);
            GroupBackdrops.Update(sets.Select(x =>
                new BackdropSpec(x.Id, OrbweaverSettings.OrbGroupFor(x.Id)!.Shape, x.Orbs, null, CurveOf(x.Orbs))).ToArray());
            ScreenshotHelper.SideBySide(sets.Select(x => Dress(x.Id, x.Orbs)).ToArray(),
                "group-backdrops-random-dark.png");

            GroupBackdrops.Update(sets.Select(x =>
                new BackdropSpec(x.Id, OrbweaverSettings.OrbGroupFor(x.Id)!.Shape, x.Orbs, null, CurveOf(x.Orbs))).ToArray());
            ScreenshotHelper.SideBySide(sets.Select(x => Dress(x.Id, x.Orbs, "#F2F2F5")).ToArray(),
                "group-backdrops-random-light.png");
        }
        finally
        {
            GroupBackdrops.SetNamesVisible(false);
            OrbweaverSettings.GroupColourRandom = wasRandom;
            foreach (var id in created) OrbweaverSettings.DeleteOrbGroup(id);
        }
    }

    // CB-536: a group's caption after a click on it, as the rename box. The caption
    // is a transparent window of its own, so the box is put on a dark page for the
    // photograph, as the backdrops above are.
    [AvaloniaFact]
    public void ACaptionBeingRenamed()
    {
        var g = OrbweaverSettings.CreateOrbGroup("circle");
        GroupBackdrops.CaptionActivationForTests = (_, _, _) => { };
        try
        {
            OrbweaverSettings.RenameOrbGroup(g.Id, "Evidence");
            var orbs = Arranged("e", "circle", Enumerable.Repeat(-1, 4).ToArray(), new PixelRect(0, 0, 420, 420));
            GroupBackdrops.SetNamesVisible(true);
            GroupBackdrops.Update(new[] { new BackdropSpec(g.Id, "circle", orbs, null, CurveOf(orbs)) });

            var caption = GroupBackdrops.CaptionWindowFor(g.Id)!;
            caption.MouseDown(new Point(2, 2), Avalonia.Input.MouseButton.Left);
            var box = Assert.IsType<TextBox>(caption.Content);

            // The caption window is transparent and, headless, is not laid out at its
            // edit width in a capture, so the box is photographed in a host of its own
            // on the same dark page. The window's own width is asserted, so a narrow
            // edit window fails here rather than passing as a blank picture.
            Assert.True(caption.Width >= GroupCaption.EditMinWidthDip - 1e-6);

            caption.Content = null;
            var host = new Window
            {
                Width = 220, Height = 60, CanResize = false, SizeToContent = SizeToContent.Manual,
                Background = new SolidColorBrush(Color.Parse("#1E1E24")),
                Content = new Border { Padding = new Thickness(20, 16), Child = box },
            };
            ScreenshotHelper.Capture(host, "group-caption-rename.png");

            caption.Content = null;
            box.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
        }
        finally
        {
            GroupBackdrops.CaptionActivationForTests = null;
            GroupBackdrops.SetNamesVisible(false);
            OrbweaverSettings.DeleteOrbGroup(g.Id);
        }
    }

    [AvaloniaFact]
    public void AGroupContainingATeam()
    {
        // A lead with five fanned members, and four solo orbs, in one heart.
        var leadOf = new[] { -1, 0, 0, 0, 0, 0, -1, -1, -1, -1, -1, -1 };
        var all = Arranged("t", "heart", leadOf, Stage);

        GroupBackdrops.Update(new[] { new BackdropSpec("g-team", "heart", all, null, CurveOf(all)) });

        ScreenshotHelper.Capture(Dress("g-team", all), "group-backdrops-with-team.png");
    }

    [AvaloniaFact]
    public void AStyleOverrideBesideTheGlobalStyle()
    {
        var left = Arranged("l", "circle", Enumerable.Repeat(-1, 7).ToArray(), Stage);
        var right = Arranged("r", "circle", Enumerable.Repeat(-1, 7).ToArray(), Stage);

        GroupBackdrops.Update(new[]
        {
            new BackdropSpec("g-default", "circle", left, null, CurveOf(left)),
            new BackdropSpec("g-custom", "circle", right, new GroupStyle("#FF5A5F", 0.9, "#FF9F1C", 0.25), CurveOf(right))
        });

        ScreenshotHelper.SideBySide(new[] { Dress("g-default", left), Dress("g-custom", right) },
            "group-backdrops-style-override.png");
    }

    // Free mode (Arrange off): a user group is still its own shape with a backdrop,
    // beside the loose orbs, which stand in a column with nothing behind them.
    // There is no backdrop for "main" here, which is the point of the picture.
    private void FreeModeShot(int[] leadOf, int loose, string file)
    {
        var heart = Arranged("g", "heart", leadOf, Stage);
        var stack = Enumerable.Range(0, loose).Select(i => Orb($"loose{i}", 0, 0)).ToList();

        GroupBackdrops.SetArranged(false);
        GroupBackdrops.SetLooseOrbs(stack);
        GroupBackdrops.Update(new[]
        {
            new BackdropSpec("g-free", "heart", heart, null, CurveOf(heart)),
            new BackdropSpec("main", "circle", stack, null, null)        // offered, and ignored in free mode
        });

        Assert.Null(GroupBackdrops.StateOf("main"));

        var groupWindow = Dress("g-free", heart);

        // The loose stack, drawn as the orbs alone on the same page: a column.
        var column = new StackPanel { Background = new SolidColorBrush(Color.Parse("#1E1E24")), Spacing = 14, Margin = new Thickness(0) };
        column.Children.Add(new TextBlock { Text = "loose", Foreground = Brushes.Gray, Margin = new Thickness(18, 8, 0, 0) });
        foreach (var _ in stack)
            column.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = 36, Height = 36, Fill = new SolidColorBrush(Color.Parse("#5B8DEF")),
                Margin = new Thickness(18, 0, 18, 0)
            });
        var stackWindow = new Window
        {
            Width = 72,
            Height = Math.Max(groupWindow.Height, 300),
            Content = column,
            WindowDecorations = WindowDecorations.None,
            Background = new SolidColorBrush(Color.Parse("#1E1E24"))
        };
        stackWindow.Show();
        ScreenshotHelper.Flush();

        ScreenshotHelper.SideBySide(new Window[] { groupWindow, stackWindow }, file);
    }

    [AvaloniaFact]
    public void AFreeModeGroupWithATeamBesideTheLooseStack() =>
        FreeModeShot(new[] { -1, 0, 0, 0, 0, 0, -1, -1, -1, -1, -1, -1 }, 5, "group-backdrops-free-mode.png");

    // F6's picture: a heart of three orbs beside a column of four loose ones.
    [AvaloniaFact]
    public void AFreeModeHeartOfThreeBesideAColumnOfFour() =>
        FreeModeShot(new[] { -1, -1, -1 }, 4, "group-backdrops-free-mode-three.png");

    // The Pair preview: while a free-mode Pair is the snap outcome, a provisional
    // highlighted circle around both teams — here a lead with two members and a
    // second, solo orb. It is a window of its own, dressed like the backdrops.
    [AvaloniaFact]
    public void ThePairPreviewAroundTwoTeams()
    {
        var lead = Orb("pl", 160, 160);
        var members = new[] { Orb("pm1", 100, 250, member: true), Orb("pm2", 220, 250, member: true) };
        var other = Orb("po", 400, 190);
        var pair = new List<OrbWindow> { lead, members[0], members[1], other };

        GroupBackdrops.PreviewPair(pair);

        var window = GroupBackdrops.PreviewWindow!;
        var s = GroupBackdrops.PreviewState!.Value;
        window.Content = Stage_(window, s, pair);
        ScreenshotHelper.Flush();

        ScreenshotHelper.Capture(window, "group-backdrops-pair-preview.png");
    }

    // M3: a frame from the middle of an outline morph, at a fixed time on a clock
    // that is held still: six orbs in a circle, and a seventh has just joined from
    // far to the right, so the outline is partway between the old circle and the
    // new, larger shape (and a little past it, as a swell overshoots).
    [AvaloniaFact]
    public void AnOutlineMidMorph()
    {
        double now = 50;
        var clock = BackdropMotion.Clock;
        BackdropMotion.Clock = () => now;
        BackdropMotion.Enabled = true;
        try
        {
            var orbs = Arranged("m", "circle", Enumerable.Repeat(-1, 6).ToArray(), new PixelRect(0, 0, 900, 720));
            GroupBackdrops.Update(new[] { new BackdropSpec("g-morph", "circle", orbs, null, null) });

            var joiner = Orb("m-join", orbs.Max(o => o.Position.X) + 230, orbs.Min(o => o.Position.Y) + 20);
            orbs.Add(joiner);
            GroupBackdrops.Update(new[] { new BackdropSpec("g-morph", "circle", orbs, null, null) });

            now += 0.09;                                   // 90 ms into the 300 ms morph
            GroupBackdrops.Tick();
            Assert.True(GroupBackdrops.StateOf("g-morph")!.Value.Morphing);

            ScreenshotHelper.Capture(Dress("g-morph", orbs), "group-backdrops-mid-morph.png");
        }
        finally
        {
            BackdropMotion.Clock = clock;
            BackdropMotion.Enabled = false;                // the fixture's own setting
        }
    }

    private static Panel Stage_(Window w, BackdropState s, IEnumerable<OrbWindow> orbs)
    {
        var shape = w.Content is Panel old ? old.Children[0] : (Control)w.Content!;
        if (w.Content is Panel prior) prior.Children.Clear();
        w.Content = null;

        var stage = new Panel { Background = new SolidColorBrush(Color.Parse("#1E1E24")) };
        stage.Children.Add(shape);
        foreach (var o in orbs)
            stage.Children.Add(new Avalonia.Controls.Shapes.Ellipse
            {
                Width = o.OrbRadius * 2, Height = o.OrbRadius * 2,
                Fill = new SolidColorBrush(Color.Parse(o.OrbRadius < 18 ? "#C97B4A" : "#5B8DEF")),
                Margin = new Thickness(o.Position.X + o.CentreDip - s.Position.X - o.OrbRadius, o.Position.Y + o.CentreDip - s.Position.Y - o.OrbRadius, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            });
        return stage;
    }
}
