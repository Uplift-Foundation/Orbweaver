using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Xunit;

namespace Orbweaver.UiTests;

// CB-598: the Claude Desktop look block of Settings, driven through the
// controls a person uses. The state reader is a fake, so no test waits on a
// file or a clock; the look file is real, in the test's scratch settings
// directory, and every switch is asserted on what was written there.
[Collection("Settings")]
public class DesktopLookSettingsTests : IDisposable
{
    private sealed class FakeState : IDesktopLookStateSource
    {
        public Dictionary<string, DesktopLookReading> Readings { get; } = new();
        public DesktopLookReading Read(ProfileView profile) =>
            Readings.TryGetValue(Path.GetFileName(profile.Directory), out var r) ? r : Reading(Path.GetFileName(profile.Directory), DesktopLookStatus.WaitingForSession, "no state file yet");
    }

    private sealed class FakeFacts : IDesktopLookAppFacts
    {
        public string? AppVersion(ProfileView profile) => "19.39161.4";
        public DateTimeOffset? LastLaunch(ProfileView profile) => null;
    }

    private readonly IDesktopLookAppFacts _wasFacts = SettingsWindow.LookAppFacts;
    private readonly FakeState _state = new();
    private readonly IDesktopLookStateSource _was = SettingsWindow.LookStateSource;
    private readonly Func<bool> _wasPlatform = SettingsWindow.LookPlatformSupported;
    private readonly Func<IReadOnlyList<ProfileView>> _wasProfiles = SettingsWindow.LookProfilesSource;
    private readonly string _id = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _ids = new();
    private readonly List<string> _accounts = new();
    private readonly Action<string, bool> _wasRepaint = ClaudeDesktopManager.RepaintProfile;
    private readonly List<string> _repainted = new();

    // Its own settings directory (CB-598): ORBWEAVER_SETTINGS_DIR is process-wide,
    // and a class that ran earlier can leave it on a directory of its own, so
    // deleting "whatever DesktopLookPaths.Directory() resolves to" deleted
    // someone else's folder. This class makes one, deletes only that, and puts
    // the previous value back.
    private readonly string? _wasSettingsDir = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
    private readonly string _settingsDir = Directory.CreateTempSubdirectory("cb598-look-ui-").FullName;

    public DesktopLookSettingsTests()
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _settingsDir);
        OrbweaverSettings.ReloadForTests();
        SettingsWindow.LookStateSource = _state;
        SettingsWindow.LookAppFacts = new FakeFacts();
        SettingsWindow.LookPlatformSupported = () => true;
        ClaudeDesktopManager.RepaintProfile = (folder, _) => _repainted.Add(folder);
        Publish(_id);
    }

    public void Dispose()
    {
        SettingsWindow.LookStateSource = _was;
        SettingsWindow.LookAppFacts = _wasFacts;
        SettingsWindow.LookPlatformSupported = _wasPlatform;
        SettingsWindow.LookProfilesSource = _wasProfiles;
        foreach (var id in _ids) OrbweaverSettings.RemoveProfile(id);
        ClaudeDesktopManager.RepaintProfile = _wasRepaint;
        foreach (var key in _accounts) AccountOrbCustomization.Reset(key);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _wasSettingsDir);
        OrbweaverSettings.ReloadForTests();
        Directory.Delete(_settingsDir, recursive: true);
    }

    private static DesktopLookReading Reading(
        string id, DesktopLookStatus status, string? reason = null, string[]? dropped = null, string[]? problems = null) =>
        new(id, status, reason, null, null, false, [], new Dictionary<string, string>(),
            dropped ?? [], problems ?? [], [], null);

    private static ProfileView Profile(string directory) =>
        new(DisplayName: "Acme", Directory: directory, IsDefault: false, IsRunning: false,
            Pid: 0, Activity: ProfileActivity.None, Message: null, ThemeMode: "system");

    private void Publish(params string[] ids)
    {
        _ids.AddRange(ids);
        SettingsWindow.LookProfilesSource = () => ids.Select(i => Profile("/tmp/" + i)).ToList();
    }

    private static SettingsWindow NewWindow() =>
        (SettingsWindow)typeof(SettingsWindow)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!
            .Invoke(null);

    private static IEnumerable<T> Of<T>(IEnumerable<Control> rows) where T : class =>
        rows.SelectMany(r => new[] { r }.Concat(r.GetLogicalDescendants().OfType<Control>())).OfType<T>();

    private static string Texts(IEnumerable<Control> rows) => string.Join("\n", Of<TextBlock>(rows).Select(t => t.Text));

    private Control[] Rows(SettingsWindow? window = null) =>
        (window ?? NewWindow()).DesktopLookRows(Profile("/tmp/" + _id));

    private static ToggleButton[] Switches(IEnumerable<Control> rows) => Of<ToggleButton>(rows).ToArray();

    private static Button Reapply(IEnumerable<Control> rows) =>
        Of<Button>(rows).Single(b => (string?)b.Content == "Re-apply");

    private string LookText() => File.ReadAllText(DesktopLookPaths.LookFile(_id));

    private DesktopLookLayers WrittenLayers() => DesktopLookPreview.Parse(LookText())!.Layers;

    // ---- where the block exists ------------------------------------------------

    [AvaloniaFact]
    public void TheBlockIsNotDrawnWhereClaudeDesktopDoesNotExist()
    {
        SettingsWindow.LookPlatformSupported = () => false;

        Assert.Null(NewWindow().DesktopLookCard());
    }

    [AvaloniaFact]
    public void TheBlockIsNotDrawnWithNoProfile()
    {
        SettingsWindow.LookProfilesSource = () => [];

        Assert.Null(NewWindow().DesktopLookCard());
    }

    [AvaloniaFact]
    public void AFolderThatIsNotAProfileIdIsSkipped()
    {
        SettingsWindow.LookProfilesSource = () => [Profile("/tmp/..")];

        Assert.Null(NewWindow().DesktopLookCard());
    }

    [AvaloniaFact]
    public void TheCardHoldsEachProfilesBlockAndTheNoteAboutStandIns()
    {
        var second = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
        Publish(_id, second);

        var text = Texts([NewWindow().DesktopLookCard()!]);

        Assert.Equal(2, text.Split('\n').Count(l => l.StartsWith(SettingsWindow.LookHeading + ": ")));
        Assert.Contains(SettingsWindow.LookPreviewNote, text);
    }

    // ---- the state line, one case per state -------------------------------------

    [AvaloniaTheory]
    [InlineData("Applied", "Applied. Claude Desktop is showing this look.", "good")]
    [InlineData("WaitingForSession", "Waiting for a session.", "waiting")]
    [InlineData("Rechecking", "App updated, re-checking.", "waiting")]
    [InlineData("NotSupported", "Not supported on this version", "warning")]
    [InlineData("AppPredatesMods", "Not seen working on Claude 19.39161.4 yet.", "waiting")]
    [InlineData("LookFileUnusable", "Orbweaver's look file for this profile could not be read (why).", "warning")]
    [InlineData("LayerDropped", "Applied, but this version dropped: badge.", "warning")]
    public void EachStateShowsItsLineInItsTone(string statusName, string text, string colour)
    {
        var status = Enum.Parse<DesktopLookStatus>(statusName);
        _state.Readings[_id] = Reading(_id, status, "why", dropped: ["badge"], problems: ["detail line"]);

        var line = Of<TextBlock>(Rows()).Single(t => t.Name == "LookState-" + _id);

        Assert.StartsWith(text, line.Text);
        var dark = Application.Current!.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var expected = DesktopLookTones.Colour(Enum.Parse<DesktopLookTone>(colour, ignoreCase: true), dark);

        Assert.Equal(Color.Parse(expected), ((SolidColorBrush)line.Foreground!).Color);
        Assert.Equal(1.0, line.Opacity);
    }

    // CB-598: a palette reset the app refused, read by the real reader from a
    // state file shaped like the mod's: the page says the colours are still
    // showing, in the warning tone, with the mod's line under it.
    [AvaloniaFact]
    public void ARefusedPaletteResetShowsTheColoursStillShowingLine()
    {
        const string problem = "palette reset refused: Error: the theme was not accepted";
        var json = "{\"version\":1,\"profile\":\"" + _id + "\",\"appVersion\":\"20.3155.1\",\"drawn\":true,"
            + "\"layers\":{\"palette\":\"set\",\"badge\":\"drawn\",\"backdrop\":\"off\",\"style\":\"off\",\"sound\":\"off\"},"
            + "\"problems\":[\"" + problem + "\"]}";
        _state.Readings[_id] = DesktopLookState.Interpret(_id, json, null, "20.3155.1", null);

        var line = Of<TextBlock>(Rows()).Single(t => t.Name == "LookState-" + _id);

        Assert.Equal("Claude Desktop is still showing this account's colours. Orbweaver asks again at the next session.", line.Text);
        var dark = Application.Current!.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        Assert.Equal(Color.Parse(DesktopLookTones.Colour(DesktopLookTone.Warning, dark)), ((SolidColorBrush)line.Foreground!).Color);
        Assert.Contains(problem, Texts(Rows()));
        Assert.DoesNotContain("Applied. Claude Desktop is showing this look.", Texts(Rows()));
    }

    [AvaloniaFact]
    public void TheDetailUnderTheLineIsShownWhenThereIsOne()
    {
        _state.Readings[_id] = Reading(_id, DesktopLookStatus.Rechecking, "the app was updated");
        Assert.Contains("the app was updated", Texts(Rows()));

        _state.Readings[_id] = Reading(_id, DesktopLookStatus.Applied);
        Assert.DoesNotContain("the app was updated", Texts(Rows()));
    }

    // ---- the switches, on the file that is written -------------------------------

    [AvaloniaFact]
    public void ThereIsOneSwitchPerLayerAtTheContractsDefaults()
    {
        var switches = Switches(Rows());

        Assert.Equal(new bool?[] { true, true, true, true, false }, switches.Select(s => s.IsChecked).ToArray());
    }

    [AvaloniaTheory]
    [InlineData(0, "palette")]
    [InlineData(1, "badge")]
    [InlineData(2, "backdrop")]
    [InlineData(3, "style")]
    [InlineData(4, "sound")]
    public void FlippingASwitchRewritesTheLookFileWithThatLayerChanged(int index, string key)
    {
        var window = NewWindow();
        var before = DesktopLookLayerStore.For(_id);
        var toggle = Switches(Rows(window))[index];

        toggle.IsChecked = !toggle.IsChecked;

        var written = WrittenLayers();
        Assert.Equal(!DesktopLookLayerStore.IsOn(before, key), DesktopLookLayerStore.IsOn(written, key));
        foreach (var other in DesktopLookLayerStore.Layers.Select(l => l.Key).Where(k => k != key))
            Assert.Equal(DesktopLookLayerStore.IsOn(before, other), DesktopLookLayerStore.IsOn(written, other));
        Assert.Equal(written, DesktopLookLayerStore.For(_id));
    }

    [AvaloniaFact]
    public void ASwitchedOffLayerShowsInThePreviewAfterTheRebuild()
    {
        var window = NewWindow();
        var rows = Rows(window);
        Assert.NotNull(Of<Control>(rows).FirstOrDefault(c => c.Name == "LookBadge"));

        Switches(rows)[1].IsChecked = false;
        var after = Rows(window);

        Assert.Null(Of<Control>(after).FirstOrDefault(c => c.Name == "LookBadge"));
        Assert.False(Switches(after)[1].IsChecked);
    }

    // ---- Re-apply ------------------------------------------------------------------

    [AvaloniaFact]
    public void ReapplyWritesTheFileEvenWhenItsTextIsUnchanged()
    {
        var window = NewWindow();
        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var file = DesktopLookPaths.LookFile(_id);
        var before = File.ReadAllText(file);
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, old);

        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(before, File.ReadAllText(file));
        Assert.True(File.GetLastWriteTimeUtc(file) > old);
        Assert.Contains("The look file was written. The change takes effect in the next session", Texts(Rows(window)));
    }

    // The failure is in a per-file write, which the writer swallows and reports
    // on SyncFailed; the page must not say the file is up to date.
    [AvaloniaFact]
    public void AFileThatFailsToWriteInsideTheSyncIsReportedToo()
    {
        var window = NewWindow();
        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var file = DesktopLookPaths.LookFile(_id);
        var directory = DesktopLookPaths.Directory();
        // The edit has to change the file's text, or there is nothing to write.
        DesktopLookLayerStore.Set(_id, new DesktopLookLayers(Badge: false));
        FileStream? held = null;
        UnixFileMode? mode = null;
        if (OperatingSystem.IsWindows())
        {
            held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        else
        {
            mode = File.GetUnixFileMode(directory);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        try
        {
            Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            Assert.Contains("The look file could not be written:", Texts(Rows(window)));
            Assert.DoesNotContain("The look file was written.", Texts(Rows(window)));
        }
        finally
        {
            held?.Dispose();
            if (mode is { } m) File.SetUnixFileMode(directory, m);
        }
    }

    [AvaloniaFact]
    public void ReapplyNeverTouchesTheStateFile()
    {
        var state = DesktopLookPaths.StateFile(_id);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, "the mod's");

        Reapply(Rows()).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.Equal("the mod's", File.ReadAllText(state));
    }

    [AvaloniaFact]
    public void ReapplyRestoresAFileSomebodyDeleted()
    {
        var window = NewWindow();
        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        File.Delete(DesktopLookPaths.LookFile(_id));

        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.True(File.Exists(DesktopLookPaths.LookFile(_id)));
    }

    [AvaloniaFact]
    public void AFileThatCannotBeWrittenIsReportedNotThrown()
    {
        // A file where the desktop-look folder should be: CreateDirectory throws.
        File.WriteAllText(DesktopLookPaths.Directory(), "in the way");
        var window = NewWindow();

        Reapply(Rows(window)).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.Contains("The look file could not be written:", Texts(Rows(window)));
    }

    // ---- colour: one store, two doors -----------------------------------------------

    private static ComboBox ColourPicker(IEnumerable<Control> rows, string id) =>
        Of<ComboBox>(rows).Single(c => c.Name == "LookColour-" + id);

    private static int IndexOf(string colour) => ClaudeDesktopColors.Names.ToList().IndexOf(colour) + 1;

    private string AccentOnDisk(string id) =>
        DesktopLookPreview.Parse(File.ReadAllText(DesktopLookPaths.LookFile(id)))!.Accent;

    [AvaloniaFact]
    public void AnUnlinkedProfilesPickerSetsItsOwnColourAndFileOnly()
    {
        var other = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
        Publish(_id, other);
        var window = NewWindow();
        var otherBefore = DesktopLookLayerStore.For(other);
        // The other profile's file as the writer makes it before the pick. Its
        // derived colour comes from its name, so it can be red by chance: the pick
        // is judged by that file not changing, never by "not red".
        window.ReapplyDesktopLook(Profile("/tmp/" + other));
        var otherFileBefore = File.ReadAllText(DesktopLookPaths.LookFile(other));

        ColourPicker(Rows(window), _id).SelectedIndex = IndexOf("red");

        Assert.Equal("red", OrbweaverSettings.For(_id).Color);
        Assert.Equal(AccountLookPalette.Hex(ClaudeDesktopColors.ByName("red")), AccentOnDisk(_id));
        Assert.Equal(otherFileBefore, File.ReadAllText(DesktopLookPaths.LookFile(other)));
        Assert.Null(OrbweaverSettings.For(other).Color);
        Assert.Equal(new[] { _id }, _repainted);
        Assert.Equal(otherBefore, DesktopLookLayerStore.For(other));
        Assert.DoesNotContain("belongs to the account", Texts(Rows(window)));
    }

    [AvaloniaFact]
    public void PickingAutoClearsAnUnlinkedProfilesColour()
    {
        OrbweaverSettings.SetProfileColor(_id, "red");

        ColourPicker(Rows(), _id).SelectedIndex = 0;

        Assert.Null(OrbweaverSettings.For(_id).Color);
    }

    [AvaloniaFact]
    public void ALinkedProfilesPickerSetsTheAccountsColourAndEveryLinkedFile()
    {
        var other = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
        var loner = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
        var key = AccountOrbs.PositionKey("/tmp/cb598-ui-" + Guid.NewGuid().ToString("N")[..8]);
        _accounts.Add(key);
        Publish(_id, other, loner);
        OrbweaverSettings.SetProfileAccount(_id, key);
        OrbweaverSettings.SetProfileAccount(other, key);
        AccountOrbCustomization.SetColour(key, "blue");
        var window = NewWindow();
        var rows = Rows(window);
        var red = AccountLookPalette.Hex(ClaudeDesktopColors.ByName("red"));
        // The loner's file as the writer makes it before the pick.
        window.ReapplyDesktopLook(Profile("/tmp/" + loner));
        var lonerBefore = File.ReadAllText(DesktopLookPaths.LookFile(loner));

        ColourPicker(rows, _id).SelectedIndex = IndexOf("red");

        Assert.Equal("red", AccountOrbCustomization.Current(key)!.Color);
        Assert.Null(OrbweaverSettings.For(_id).Color);
        Assert.Equal(red, AccentOnDisk(_id));
        Assert.Equal(red, AccentOnDisk(other));
        Assert.Equal(lonerBefore, File.ReadAllText(DesktopLookPaths.LookFile(loner)));
    }

    [AvaloniaFact]
    public void ALinkedProfilesColourRowSaysWhoseItIsAndWhoSharesIt()
    {
        var other = "Claude-cb598ui-" + Guid.NewGuid().ToString("N")[..8];
        var key = AccountOrbs.PositionKey("/tmp/cb598-ui-" + Guid.NewGuid().ToString("N")[..8]);
        _accounts.Add(key);
        Publish(_id, other);
        OrbweaverSettings.SetProfileAccount(_id, key);
        OrbweaverSettings.SetProfileAccount(other, key);
        AccountOrbCustomization.SetName(key, "Acme Corp");

        var text = Texts(Rows());

        Assert.Contains("This colour belongs to the account Acme Corp. Changing it changes the account's orb and "
            + AccountLooks.FolderDisplayName(other) + " too.", text);
        Assert.Contains("This account has no logo. A logo is set in the account's orb editor.", text);
    }

    [AvaloniaFact]
    public void ALinkedProfileAloneOnItsAccountSaysOnlyTheOrb()
    {
        var key = AccountOrbs.PositionKey("/tmp/cb598-ui-" + Guid.NewGuid().ToString("N")[..8]);
        _accounts.Add(key);
        OrbweaverSettings.SetProfileAccount(_id, key);

        Assert.Contains("Changing it changes the account's orb too.", Texts(Rows()));
    }

    [AvaloniaFact]
    public void ALinkedAccountWithALogoSaysWhereItIsSet()
    {
        var key = AccountOrbs.PositionKey("/tmp/cb598-ui-" + Guid.NewGuid().ToString("N")[..8]);
        _accounts.Add(key);
        OrbweaverSettings.SetProfileAccount(_id, key);
        var src = Path.Combine(Path.GetTempPath(), "cb598-src-" + Guid.NewGuid().ToString("N")[..6] + ".png");
        File.WriteAllBytes(src, Png);
        try
        {
            Assert.NotNull(AccountOrbCustomization.SetIcon(key, src).FileName);

            Assert.Contains("The logo is set in the account's orb editor.", Texts(Rows()));
        }
        finally
        {
            AccountOrbCustomization.RemoveIcon(key);
            File.Delete(src);
        }
    }

    // ---- the preview follows a colour changed elsewhere --------------------------------

    [AvaloniaFact]
    public void ThePreviewIsDrawnFromTheProfilesColour()
    {
        OrbweaverSettings.SetProfileColor(_id, "purple");
        var expected = ClaudeDesktopColors.ByName("purple");

        var bubble = Of<Border>(Rows()).First(b => b.Name == "LookBubbleUser");

        Assert.Equal(Color.Parse(AccountLookPalette.Hex(expected)), ((SolidColorBrush)bubble.Background!).Color);
    }

    [AvaloniaFact]
    public void AStatusTickRebuildsWhenTheLookChangedAndNotOtherwise()
    {
        OrbweaverSettings.SetProfileColor(_id, "red");
        var window = NewWindow();
        var key = typeof(SettingsWindow).GetField("_lookKey", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.NotNull(window.DesktopLookCard());
        var first = (string)key.GetValue(window)!;

        window.OnStatusTick(null, EventArgs.Empty);
        Assert.Equal(first, (string)key.GetValue(window)!);

        OrbweaverSettings.SetProfileColor(_id, "blue");
        window.OnStatusTick(null, EventArgs.Empty);
        Assert.NotEqual(first, (string)key.GetValue(window)!);
    }

    // ---- the picture ---------------------------------------------------------------------

    private static PreviewFrame Frame(DesktopLookLayers? layers = null, string? logo = null, bool dark = false)
    {
        var entry = new DesktopLookEntry("Claude-Acme", "/tmp/x",
            new AccountLook("Acme", "blue", Color.Parse("#3B82F6"), "AB", null, null, false), logo, layers);
        return DesktopLookPreview.Compose(DesktopLookPreview.Parse(DesktopLookFiles.LookJson(entry))!, dark);
    }

    [AvaloniaFact]
    public void ThePreviewDrawsDiscsMonogramBubblesAndBadgeOnTheScenesField()
    {
        var canvas = (Canvas)SettingsWindow.PreviewOf(Frame(), "p");

        Assert.Equal(3, canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().Count());
        Assert.Equal("AB", canvas.Children.OfType<TextBlock>().Single().Text);
        Assert.Equal(new[] { "LookBubbleUser", "LookBubbleAssistant", "LookBubbleTool" },
            canvas.Children.OfType<StackPanel>().Single(s => s.Name is null).Children.Select(c => c.Name));
        Assert.Contains(canvas.Children, c => c.Name == "LookBadge");
        Assert.Equal(0.18, canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().First().Opacity);
    }

    [AvaloniaFact]
    public void AllLayersOffDrawsOnlyTheBubblesOnPlainColours()
    {
        var off = new DesktopLookLayers(Palette: false, Badge: false, Backdrop: false, Style: false, Sound: false);
        var canvas = (Canvas)SettingsWindow.PreviewOf(Frame(off), "p");

        Assert.Empty(canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>());
        Assert.DoesNotContain(canvas.Children, c => c.Name == "LookBadge");
        Assert.Single(canvas.Children);
    }

    [AvaloniaFact]
    public void ADarkPreviewUsesTheDarkDiscOpacity()
    {
        var canvas = (Canvas)SettingsWindow.PreviewOf(Frame(dark: true), "p");

        Assert.All(canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>(), e => Assert.Equal(0.24, e.Opacity));
    }

    // A 1x1 PNG.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [AvaloniaFact]
    public void TheBadgeShowsTheLogoWhenThereIsAFileAndInitialsWhenThereIsNot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb598-logo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var good = Path.Combine(dir, "good.png");
            File.WriteAllBytes(good, Png);

            var withLogo = (Canvas)SettingsWindow.PreviewOf(Frame(logo: good), "p");
            var missing = (Canvas)SettingsWindow.PreviewOf(Frame(logo: Path.Combine(dir, "gone.png")), "p");

            Assert.Single(Of<Avalonia.Controls.Image>(withLogo.Children.OfType<StackPanel>().Where(s => s.Name == "LookBadge")));
            Assert.Empty(Of<Avalonia.Controls.Image>(missing.Children.OfType<StackPanel>().Where(s => s.Name == "LookBadge")));
            Assert.Equal("AB", Of<TextBlock>(missing.Children.OfType<StackPanel>().Where(s => s.Name == "LookBadge")).First().Text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
