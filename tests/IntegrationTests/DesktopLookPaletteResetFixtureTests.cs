using Xunit;

namespace Orbweaver.Tests;

// CB-598: the two palette-reset problems lines are a contract between the mod
// and Orbweaver's reader. The mod writes "palette reset refused: ..." when the
// engine refuses the empty palette that clears ours, and "palette reset not
// drawn: ..." when it took it with no client drawing (register.tsx, from #650).
// The reader must not call either Applied. One fixture per line lives in the
// mod's own test folder, so both sides read the same files, and here each runs
// through the real reader from a real state directory, then the Settings
// line and the overlay rule.
public class DesktopLookPaletteResetFixtureTests
{
    private const string App = "20.3155.1";

    private static readonly string Fixtures = Path.Combine(FindRepoRoot(), "mods", "orbweaver-account-look", "tests", "fixtures");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "Orbweaver.iss"))) return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root from " + AppContext.BaseDirectory);
    }

    [Theory]
    [InlineData("state-palette-reset-refused.json", DesktopLookState.PaletteResetRefusedPrefix, true)]
    [InlineData("state-palette-reset-not-drawn.json", DesktopLookState.PaletteResetNotDrawnPrefix, false)]
    public void EachResetLineReadsAsColoursStillShowingNeverApplied(string fixture, string prefix, bool drawn)
    {
        var json = File.ReadAllText(Path.Combine(Fixtures, fixture));
        var settings = Path.Combine(Path.GetTempPath(), "cb598-reset-" + Guid.NewGuid().ToString("N"));
        var state = DesktopLookPaths.StateFile(settings, "Claude-Work");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, json);
        try
        {
            var reading = DesktopLookState.Read(settings, "Claude-Work", App, null);

            // The fixture carries the line the mod writes, under the prefix the
            // reader matches.
            Assert.Contains(reading.Problems, line => line.StartsWith(prefix, StringComparison.Ordinal));
            Assert.Equal(DesktopLookStatus.LayerDropped, reading.Status);
            Assert.StartsWith(prefix, reading.Reason);
            Assert.Equal("set", reading.Layers["palette"]);
            Assert.Equal(drawn, reading.Drawn);

            var line = DesktopLookStateText.For(reading);
            Assert.Equal("Claude Desktop is still showing this account's colours. Orbweaver asks again at the next session.", line.Text);
            Assert.Equal(DesktopLookTone.Warning, line.Tone);
            Assert.Equal(reading.Reason, line.Detail);

            // Refused: our palette is still painted, so the look is drawn and
            // fallback hides the overlay. Not drawn: nothing draws, so it shows.
            Assert.Equal(!drawn, DesktopOverlayRule.Shows(DesktopOverlayMode.Fallback, reading));
        }
        finally
        {
            Directory.Delete(settings, recursive: true);
        }
    }

    [Fact]
    public void TheFixturesAreTheTwoLinesAndNothingElse()
    {
        Assert.Equal(
            new[] { "state-palette-reset-not-drawn.json", "state-palette-reset-refused.json" },
            Directory.GetFiles(Fixtures, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
    }
}
