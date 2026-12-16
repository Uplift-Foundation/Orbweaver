using System.Text.Json;
using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-568: is the dialog in the lead's pane the one for this request? Every screen named by a fixture is a real
// capture paired with the request it was drawn for (Fixtures/teammate-dialog/README.md). A screen changed in a
// test says so by the Replace beside it. Each refusal sits next to the same screen being accepted.
public class TeammateDialogTests
{
    internal const string Cwd = "/private/tmp/cb568/dlg/proj";
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "TeammateDialogFixtures");
    private static readonly JsonElement Requests = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "requests.json"))).RootElement;

    internal static string Screen(string name) => File.ReadAllText(Path.Combine(Dir, name + ".txt")).Replace("\r", "");

    internal static TeammateAsk Ask(string name, string? agent = null)
    {
        var r = Requests.GetProperty(name);
        return new(name, agent ?? r.GetProperty("agent").GetString()!, r.GetProperty("tool").GetString()!, r.GetProperty("input"));
    }

    internal static TeammateAsk With(TeammateAsk ask, object input) => ask with { Input = JsonSerializer.SerializeToElement(input) };

    private static string Why(string screen, TeammateAsk ask, string cwd = Cwd)
    {
        var (shown, why) = TeammateDialog.Read(screen, ask, cwd);
        Assert.Equal(shown is null, why.Length > 0);
        return why;
    }

    [Theory]
    [InlineData("bash-short", "bash-short-150x23")]
    [InlineData("bash-short", "bash-short-45x23")]
    [InlineData("bash-short", "bash-short-zoom60x23")]
    [InlineData("bash-long", "bash-long-150x23")]
    [InlineData("bash-long", "bash-long-110x50")]
    [InlineData("bash-long", "bash-long-45x23")]
    [InlineData("bash-multi", "bash-multi-110x50")]
    [InlineData("bash-multi", "bash-multi-zoom60x23")]
    [InlineData("bash-multi", "bash-multi-45x23")]
    [InlineData("bash-odd", "bash-odd-110x139")]
    [InlineData("bash-tall", "bash-tall-110x139")]
    [InlineData("queue-1of2", "queue-1of2-45x23")]
    [InlineData("queue-2of3", "queue-2of3-110x50")]
    [InlineData("queue-3of3", "queue-3of3-110x50")]
    [InlineData("longname", "longname-60x59")]
    [InlineData("longname", "longname-150x59")]
    [InlineData("write-new", "write-new-110x50")]
    [InlineData("write-new", "write-new-zoom60x23")]
    [InlineData("write-new", "write-new-45x23")]
    [InlineData("write-outside", "write-outside-110x139")]
    [InlineData("write-tall", "write-tall-110x139")]
    [InlineData("write-over", "write-over-110x139")]
    [InlineData("write-over", "write-over-60x139")]
    [InlineData("edit", "edit-110x50")]
    [InlineData("edit", "edit-zoom60x23")]
    [InlineData("edit", "edit-45x23")]
    [InlineData("mcp-args", "mcp-args-110x139")]
    [InlineData("mcp-args", "mcp-args-60x139")]
    [InlineData("mcp-noargs", "mcp-noargs-110x139")]
    [InlineData("webfetch", "webfetch-110x139")]
    [InlineData("fetch-alpha", "fetch-alpha-110x60")]
    [InlineData("fetch-alpha", "fetch-alpha-60x60")]
    [InlineData("fetch-bravo", "fetch-bravo-60x60")]
    [InlineData("read-a", "read-a-60x60")]
    [InlineData("read-b", "read-b-60x60")]
    [InlineData("guide", "guide-44x399")]              // lines of up to 350 characters, wrapped
    [InlineData("bash-tab", "bash-tab-110x139")]       // a tab drawn as eight spaces
    [InlineData("write-tab", "write-tab-110x139")]     // and as two
    public void ARealDialogIsMatchedToItsOwnRequestAndNoIsItsThirdOption(string request, string screen)
    {
        var (shown, why) = TeammateDialog.Read(Screen(screen), Ask(request), Cwd);

        Assert.Equal("", why);
        Assert.Equal((true, "3"), (shown!.YesHighlighted, shown.NoKey));
        Assert.Equal((true, false), (shown.Sure, shown.Alone));
    }

    // The same screens against every other recorded request: none is ever taken for another's.
    [Fact]
    public void NoRealDialogIsMatchedToAnyOtherRequest()
    {
        var asks = Requests.EnumerateObject().Select(r => Ask(r.Name)).ToList();
        var matches = Directory.GetFiles(Dir, "*.txt").Select(Path.GetFileNameWithoutExtension)
            .SelectMany(f => asks.Where(a => TeammateDialog.Read(Screen(f!), a, Cwd).Shown is not null).Select(a => (File: f!, a.Id))).ToList();

        Assert.True(matches.Count >= 50);
        // down1, down2 and plain-tall are more pictures of requests recorded under another name.
        Assert.All(matches.Where(m => !m.File.StartsWith("down") && !m.File.StartsWith("plain-tall")), m => Assert.StartsWith(m.Id, m.File));
        Assert.All(matches.Where(m => m.File.StartsWith("plain-tall")), m => Assert.Equal("bash-tall", m.Id));
        Assert.All(matches.Where(m => m.File.StartsWith("down")), m => Assert.Equal("bash-short", m.Id));
    }

    // ---- too small to read: the caller zooms ----

    [Theory]
    [InlineData("bash-short", "bash-short-12x23", AskKeyAnswer.Unreadable)]     // option 1 is off the top
    [InlineData("fetch-alpha", "fetch-alpha-45x60", AskKeyAnswer.Unreadable)]   // its No takes two rows
    [InlineData("edit", "edit-24x23", AskKeyAnswer.TooTall)]                    // three rows of the change, and four are the least
    [InlineData("bash-multi", "bash-multi-24x23", AskKeyAnswer.TooTall)]        // two spaces where a row ends, and no name to forgive them by
    public void ADialogTheSizeHidesIsNotMatchedAndTheReasonIsOneThatZooms(string request, string screen, string why) =>
        Assert.Equal(why, Why(Screen(screen), Ask(request)));

    // ---- the top is cut off ----

    // Their real sizes: twelve pictures of four files and two commands, some of their lines wrapped. Nothing says
    // whose they are, so each is marked as one that only counts alone, and after the zoom.
    [Theory]
    [InlineData("write-90", "write-90-24x40")]         // a heading of two rows
    [InlineData("write-90", "write-90-44x40")]
    [InlineData("write-90", "write-90-60x60")]
    [InlineData("write-90", "write-90-80x20")]
    [InlineData("write-90", "write-90-zoom120x40")]
    [InlineData("guide", "guide-44x40")]
    [InlineData("guide", "guide-zoom120x40")]
    [InlineData("write-tall", "write-tall-60x23")]
    [InlineData("bash-tall", "bash-tall-110x50")]
    [InlineData("bash-tall", "plain-tall-110x50")]
    [InlineData("bash-long", "bash-long-24x23")]
    [InlineData("write-new", "write-new-24x23")]
    public void ADialogTallerThanThePaneIsMatchedOnItsEnd(string request, string screen)
    {
        var (shown, why) = TeammateDialog.Read(Screen(screen), Ask(request), Cwd);

        Assert.Equal("", why);
        Assert.Equal(("3", false, true), (shown!.NoKey, shown.Sure, shown.Alone));
    }

    private static string Content(TeammateAsk ask) => ask.Input.GetProperty("content").GetString()!;

    private static string Wrote(string screen, TeammateAsk ask, string content, string? path = null) =>
        Why(screen, With(ask, new { file_path = path ?? ask.Input.GetProperty("file_path").GetString(), content }));

    [Theory]
    [InlineData("write-90", "write-90-44x40")]
    [InlineData("guide", "guide-zoom120x40")]
    public void ACutNewFileIsRefusedWhenItsEndItsNameOrItsLineNumbersDoNotFit(string request, string screen)
    {
        var (ask, look) = (Ask(request), Screen(screen));
        var content = Content(ask);
        var lines = content.TrimEnd('\n').Split('\n');
        var end = content.EndsWith('\n') ? "\n" : "";

        Assert.Equal("", Wrote(look, ask, content));
        Assert.Equal(AskKeyAnswer.TooTall, Wrote(look, ask, content.TrimEnd('\n') + "x" + end));
        Assert.Equal(AskKeyAnswer.TooTall, Wrote(look, ask, string.Join("\n", lines.SkipLast(4).Append("x").Concat(lines.TakeLast(3))) + end));
        Assert.Equal(AskKeyAnswer.TooTall, Wrote(look, ask, content, "/private/tmp/cb568/dlg/proj/other.md"));
        Assert.Equal(AskKeyAnswer.TooTall, Wrote(look, ask, "one more line\n" + content));                    // every number is one out
    }

    // The limit of a cut dialog, written down: a line that is off the top is not seen, whatever it says and however
    // long it is. That is why the caller also wants this to be the only thing that could be asking.
    [Fact]
    public void AHiddenLineThatDiffersIsNotSeenOnACutDialog()
    {
        var ask = Ask("write-90");

        Assert.Equal("", Wrote(Screen("write-90-44x40"), ask, Content(ask).Replace("line 3\n", "LINE 3\n")));
        Assert.Equal("", Wrote(Screen("write-90-44x40"), ask, Content(ask).Replace("line 3\n", new string('x', 2000) + "\n")));
        Assert.Equal(AskKeyAnswer.TooTall, Wrote(Screen("write-90-44x40"), ask, Content(ask).Replace("line 88", "LINE 88")));
    }

    [Fact]
    public void ACutCommandIsRefusedWhenItsEndDoesNotFit()
    {
        var ask = Ask("bash-tall");
        var (command, about) = (ask.Input.GetProperty("command").GetString()!, ask.Input.GetProperty("description").GetString()!);
        string Ran(string c) => Why(Screen("bash-tall-110x50"), With(ask, new { command = c, description = about }));

        Assert.Equal("", Ran(command));
        Assert.Equal(AskKeyAnswer.TooTall, Ran(command + "x"));
        Assert.Equal(AskKeyAnswer.TooTall, Ran(command[..^1]));
        Assert.Equal(AskKeyAnswer.TooTall, Ran(command + "\nrm x"));
        Assert.Equal("", Ran("rm x\n" + command));            // off the top, like the file's line above
    }

    // Four rows that say something. Brackets, blank rows and a file's own line numbers say nothing.
    [Fact]
    public void AnEndOfFewerThanFourTellingRowsIsNotEnough()
    {
        string[] command = [" a", " b", " c", " d"], file = ["  5 a", "  6 b", "  7 c", "  8 d"];
        Assert.True(TeammateDialog.CommandEnds(command, 24, "x\na\nb\nc\nd"));
        Assert.False(TeammateDialog.CommandEnds(command[1..], 24, "x\na\nb\nc\nd"));
        Assert.False(TeammateDialog.CommandEnds([" }", .. command[1..], " }"], 24, "x\n}\nb\nc\nd\n}"));
        Assert.True(TeammateDialog.CommandEnds([" }", .. command, " }"], 24, "x\n}\na\nb\nc\nd\n}"));

        Assert.True(TeammateDialog.CreateEnds(file, 24, "1\n2\n3\n4\na\nb\nc\nd"));
        Assert.False(TeammateDialog.CreateEnds(file[1..], 24, "1\n2\n3\n4\na\nb\nc\nd"));
        Assert.False(TeammateDialog.CreateEnds(["  4 }", .. file[1..], "  8"], 24, "1\n2\n3\n}\nb\nc\nd\n"));
        Assert.False(TeammateDialog.CreateEnds(["  5 {", "  6", "  7 }", "  8 ]", "  9 )"], 24, "1\n2\n3\n4\n{\n\n}\n]\n)"));
        Assert.False(TeammateDialog.CreateEnds(["  0 z", .. Enumerable.Range(1, 4).Select(i => $"  {i} {"abcd"[i - 1]}")], 24, "a\nb\nc\nd"));      // more rows than the file has
    }

    // Everything between the rules is there and only the heading is gone: no least number of rows, but still alone.
    [Fact]
    public void ADialogThatLostOnlyItsHeadingIsMatchedWholeAndOnlyAlone()
    {
        var (shown, _) = TeammateDialog.Read(Screen("bash-short-24x23"), Ask("bash-short"), Cwd);

        Assert.Equal((false, true), (shown!.Sure, shown.Alone));
        Assert.Equal(AskKeyAnswer.TooTall, Why(Screen("bash-short-24x23"), Ask("queue-1of2")));

        var write = string.Join("\n", Screen("write-new-45x23").Split('\n').SkipWhile(l => !l.StartsWith(" notes.md"))).Replace("   3. No", "   3. No\n ↑ 2 more lines");
        Assert.Equal("", Why(write, Ask("write-new")));
        Assert.Equal(AskKeyAnswer.TooTall, Why(write.Replace(" notes.md\n", " ../notes.md\n"), Ask("write-new")));
    }

    // Tools whose end was never measured cut are not matched on it.
    [Fact]
    public void OnlyAFileAnEditAndACommandAreMatchedOnTheirEnd()
    {
        static string Cut(string screen) => string.Join("\n", Screen(screen).Split('\n').SkipWhile(l => !l.StartsWith('╌')).Skip(1)).Replace("   3. No", "   3. No\n ↑ 5 more lines")
            .Replace(" more lines, and tell Claude what to do differently", " more lines");

        Assert.Equal(AskKeyAnswer.TooTall, Why(Cut("mcp-args-110x139"), Ask("mcp-args")));
        Assert.NotEqual("", Why(Cut("fetch-alpha-110x60"), Ask("fetch-alpha")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(" Do you want to proceed?\n ❯ 1. Yes\n   2. No\n ↑ 9 more lines\n tab to amend · esc to cancel", Ask("mcp-noargs")));
    }

    // A screen that shows the top and says it is cut, or does neither, is one that is being drawn.
    [Fact]
    public void TheTopIsEitherThereOrSaidToBeGone()
    {
        var whole = Screen("bash-tall-110x139");
        Assert.Equal("", Why(whole, Ask("bash-tall")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(whole.Replace("   3. No", "   3. No\n ↑ 6 more lines"), Ask("bash-tall")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(Screen("bash-tall-110x50").Replace(" ↑ 6 more lines\n", ""), Ask("bash-tall")));
    }

    // ---- a heading in two columns ----

    [Fact]
    public void AHeadingInTwoColumnsNeverProvesWhoseItIsButCanSayItIsNot()
    {
        var screen = Screen("longname-45x59");
        var (shown, why) = TeammateDialog.Read(screen, Ask("longname"), Cwd);

        Assert.Equal(("", false, false), (why, shown!.Sure, shown.Alone));
        Assert.Equal(AskKeyAnswer.NotFirst, Why(screen, Ask("longname", agent: "omar")));
        Assert.Equal(AskKeyAnswer.OtherAgent, Why(screen.Replace("· from", "  from"), Ask("longname")));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen.Replace(" Bash ", " Tool "), Ask("longname")));
        Assert.Equal("", Why(screen.Replace(" agent", " agen…"), Ask("longname")));     // a name that cannot be pieced together says nothing
    }

    [Fact]
    public void AScreenWithNoDialogSaysSo() => Assert.Equal(AskKeyAnswer.ToolNotShown, Why(Screen("idle"), Ask("bash-short")));

    // ---- whose dialog ----

    [Fact]
    public void AnotherTeammatesDialogAndTheLeadsOwnAreNotThisOnes()
    {
        var screen = Screen("bash-short-110x50");

        Assert.Equal("", Why(screen, Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.NotFirst, Why(screen, Ask("bash-short", agent: "omar")));
        Assert.Equal(AskKeyAnswer.NotFirst, Why(screen, Ask("bash-short", agent: "tin")));
        Assert.Equal(AskKeyAnswer.OtherAgent, Why(screen.Replace(" · from the tina agent", ""), Ask("bash-short")));
    }

    [Fact]
    public void TheCounterBesideTheHeadingIsNotPartOfTheDialog()
    {
        var one = Screen("queue-2of3-110x50");
        var ask = Ask("queue-2of3");

        Assert.Equal(TeammateDialog.Read(one, ask, Cwd).Shown!.Signature, TeammateDialog.Read(one.Replace("2 of 3", "2 of 4"), ask, Cwd).Shown!.Signature);
    }

    // ---- the options ----

    [Fact]
    public void AMovedHighlightIsReportedAndAnOptionBeingAmendedIsNotPlain()
    {
        Assert.False(TeammateDialog.Read(Screen("down1-110x50"), Ask("bash-short"), Cwd).Shown!.YesHighlighted);
        Assert.False(TeammateDialog.Read(Screen("down2-110x50"), Ask("bash-short"), Cwd).Shown!.YesHighlighted);
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(Screen("amend-yes-110x50"), Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(Screen("amend-no-110x50"), Ask("bash-short")));
    }

    // Real pictures at 24 and 45 columns. Option 2 wraps there, and its first row reads "Yes, and switch": never a
    // second Yes. A Yes or a No that is not whole on its own row is no answer; the same dialog, wider, is.
    [Fact]
    public void AnOptionThatIsWrappedOrCutIsNeverYesOrNo()
    {
        var tall = Screen("write-90-24x40");
        Assert.Contains("   2. Yes, and switch\n", tall);
        Assert.Equal("3", TeammateDialog.Read(tall, Ask("write-90"), Cwd).Shown!.NoKey);
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(string.Join("\n", tall.Split('\n').Where(l => !l.Contains(" 3. No"))), Ask("write-90")));

        Assert.Equal(AskKeyAnswer.Unreadable, Why(Screen("fetch-alpha-45x60"), Ask("fetch-alpha")));
        Assert.Equal("3", TeammateDialog.Read(Screen("fetch-alpha-60x60"), Ask("fetch-alpha"), Cwd).Shown!.NoKey);

        var whole = Screen("bash-short-110x50");
        Assert.Equal(AskKeyAnswer.Unreadable, Why(whole.Replace("handles these prompts for you", "handles…"), Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(whole.Replace(" · esc to cancel", ""), Ask("bash-short")));
    }

    // "No, and tell Claude what to do differently" is WebFetch's own third option. On any other tool it is what
    // Tab makes of a plain No while somebody is typing.
    [Fact]
    public void TheLongNoCountsForWebFetchAndForNothingElse()
    {
        Assert.Equal("", Why(Screen("webfetch-110x139"), Ask("webfetch")));
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(Screen("webfetch-110x139"), Ask("webfetch") with { Tool = "Bash" }));
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(Screen("webfetch-110x139").Replace("3. No, and tell Claude what to do differently", "3. No"), Ask("webfetch")));
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(Screen("bash-short-110x50").Replace("3. No", "3. No, and tell Claude what to do differently"), Ask("bash-short")));
    }

    // ---- WebFetch ----

    // Two fetches one teammate had open at the same time, whose addresses differ in their last word.
    [Fact]
    public void AFetchMatchesOnlyItsWholeAddressAndPrompt()
    {
        var (alpha, bravo, screen) = (Ask("fetch-alpha"), Ask("fetch-bravo"), Screen("fetch-alpha-60x60"));
        var (url, prompt) = (alpha.Input.GetProperty("url").GetString()!, alpha.Input.GetProperty("prompt").GetString()!);

        Assert.Equal("", Why(screen, alpha));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, bravo));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(Screen("fetch-bravo-60x60"), alpha));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, With(alpha, new { url = url[..^1], prompt })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, With(alpha, new { url, prompt = prompt + " Also this." })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, With(alpha, new { url })));            // a prompt it was not asked with
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(alpha, new { url, prompt, method = "POST" })));
        Assert.True(TeammateDialog.FetchShown([" url: https://example.com/a"], "https://example.com/a", "not drawn"));
        Assert.False(TeammateDialog.FetchShown([], "https://example.com/a", null));
    }

    [Theory]
    [InlineData("   3. No", "   3. Yes, and don't ask again for touch\n   4. No", "4")]     // not captured: four options
    [InlineData("   2. Yes, and switch to auto mode · auto mode handles these prompts for you\n   3. No", "   2. No", "2")]   // nor two
    public void NoIsTheNumberTheDialogGivesItWhateverThatIs(string was, string now, string key) =>
        Assert.Equal(key, TeammateDialog.Read(Screen("bash-short-110x50").Replace(was, now), Ask("bash-short"), Cwd).Shown!.NoKey);

    [Theory]
    [InlineData("   3. No", "   3. No way")]
    [InlineData("   3. No", "   4. No")]
    [InlineData(" ❯ 1. Yes", " ❯ 1. Yes, and always allow")]
    [InlineData("   2. Yes, and", "   2. Maybe, and")]
    [InlineData("   3. No", " ❯ 3. No")]                       // two highlights
    [InlineData("   2. Yes, and switch to auto mode · auto mode handles these prompts for you\n   3. No", "")]
    public void OptionsThatAreNotAPlainYesFirstAndAPlainNoLastAreRefused(string was, string now)
    {
        var screen = Screen("bash-short-110x50");
        Assert.Contains(was, screen);
        Assert.Equal(AskKeyAnswer.OptionsDiffer, Why(screen.Replace(was, now), Ask("bash-short")));
    }

    [Theory]
    [InlineData("\n   1. Yes\n   2. No")]
    [InlineData("\n────────────────────")]
    [InlineData("\n╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌╌")]
    [InlineData("\n ↑ 3 more lines")]
    public void AnythingButTheFooterUnderTheOptionsMeansTheyAreNotTheLiveOnes(string below) =>
        Assert.NotEqual("", Why(Screen("bash-short-110x50").TrimEnd() + below, Ask("bash-short")));

    [Theory]
    [InlineData(false, true, AskKeyAnswer.Unreadable)]      // one rule where there should be two
    [InlineData(false, false, AskKeyAnswer.InputNotShown)]  // none: a dialog drawn like that has no command in it
    public void ADialogWithoutItsRulesIsNotMatched(bool upper, bool lower, string why)
    {
        var lines = Screen("bash-short-110x50").Split('\n').ToList();
        if (!lower) lines.RemoveAt(lines.FindLastIndex(l => l.StartsWith('╌')));
        if (!upper) lines.RemoveAt(lines.FindIndex(l => l.StartsWith('╌')));
        Assert.Equal(why, Why(string.Join("\n", lines), Ask("bash-short")));
    }

    [Fact]
    public void AnotherQuestionThanTheRequestsIsNotMatched()
    {
        var screen = Screen("bash-short-110x50");
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen.Replace("want to proceed?", "want to overwrite it?"), Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(screen.Replace(" Do you want to proceed?", " Shall we?"), Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(screen.Replace("\n Do you want", "\n a row that does not belong\n Do you want"), Ask("bash-short")));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(string.Join("\n", screen.Split('\n').Where(l => !l.StartsWith('╌') && !l.StartsWith(" Do you"))), Ask("bash-short")));
    }

    // A command that draws a whole dialog of its own inside itself is still only a command.
    [Fact]
    public void ACommandHoldingADrawnDialogIsNotReadAsTheDialog()
    {
        var fake = "cat <<E\n" + new string('─', 20) + "\nBash command · from the omar agent\n" + new string('╌', 20) + "\nls\n" + new string('╌', 20) + "\nDo you want to proceed?\n❯ 1. Yes\n2. No\nE";
        var rows = string.Join("\n", fake.Split('\n').Select(l => " │ " + l));
        var screen = Screen("bash-short-110x50").Replace(" touch /private/tmp/cb568/dlg/proj/short.txt", rows);

        Assert.Equal("", Why(screen, With(Ask("bash-short"), new { command = fake })));
        Assert.Equal(AskKeyAnswer.NotFirst, Why(screen, With(Ask("bash-short", agent: "omar"), new { command = "ls" })));
    }

    // ---- the command, whole ----

    [Theory]
    [InlineData(20), InlineData(21), InlineData(24), InlineData(26), InlineData(27), InlineData(30), InlineData(33), InlineData(42)]
    [InlineData(45), InlineData(60), InlineData(81), InlineData(101), InlineData(110), InlineData(130), InlineData(150)]
    public void ASpaceHiddenAtARowsEndIsForgivenOnlyWithTheNameOnScreen(int width)
    {
        var command = Ask("spaces").Input.GetProperty("command").GetString()!;
        var lines = Screen($"spaces-{width}x139").Split('\n').ToList();
        var close = lines.FindLastIndex(l => l.StartsWith('╌'));
        var open = lines.FindLastIndex(close - 1, l => l.StartsWith('╌'));
        var rows = lines[(open + 1)..close];

        // Every character but the spaces dropped at row ends is there, so the rows hold all of it or it is refused.
        var whole = string.Concat(rows.Select(r => r[3..])) == command;

        Assert.Equal(command.Replace(" ", ""), string.Concat(rows.Select(r => r[3..])).Replace(" ", ""));
        Assert.Equal(whole, TeammateDialog.CommandShown(rows, width, command));
        Assert.True(TeammateDialog.CommandShown(rows, width, command, named: true));
        Assert.False(TeammateDialog.CommandShown(rows, width, command + "x", named: true));
        Assert.False(TeammateDialog.CommandShown(rows, width, command[..^1], named: true));
    }

    // Rows as drawn at 24 columns: 22 for the text of a short command.
    [Theory]
    [InlineData("echo one two three four five", " echo one two three", "  four five", true)]
    [InlineData("echo one two three\n four five", " echo one two three", "  four five", true)]        // the one case a screen cannot settle
    [InlineData("echo ok # rm x", " echo ok #", "  rm x", false)]                                    // would have fitted: that is a line break
    [InlineData("echo ok #\n rm x", " echo ok #", "  rm x", true)]                                   // and here it is one
    [InlineData("echo ok #\nrm x", " echo ok #", "  rm x", false)]
    [InlineData("touch /private/tmp/cb568", " touch /private/tmp/cb5", " 68", true)]                  // a word cut where the row ends
    [InlineData("touch /private/tmp/cb568", " touch /private/tmp/cb", " 568", false)]                 // and cut where it does not
    [InlineData("touch /a-very-long-path/of-words", " touch", "  /a-very-long-path/of-", false)]      // wider than a row: it fills, it does not move
    [InlineData("echo one two three four five", " echo one two three", "  four fiv", false)]
    [InlineData("echo one two three four fiv", " echo one two three", "  four five", false)]
    [InlineData("écho one two three four five", " écho one two three", "  four five", true)]
    [InlineData("echo 日本 two three four five", " echo 日本 two three", "  four five", false)]          // wide characters: the column is not known
    [InlineData("echo one two three 日本日本", " echo one two three", "  日本日本", false)]
    public void ARowBreakIsAcceptedOnlyWhereThisCommandWouldWrap(string command, string first, string second, bool shown) =>
        Assert.Equal((shown, shown), (TeammateDialog.CommandShown([first, second], 24, command), TeammateDialog.CommandShown([first, second], 24, command, named: true)));

    private static string Ran(string command, string row) =>
        Why(Screen("bash-short-110x50").Replace(" touch /private/tmp/cb568/dlg/proj/short.txt", row), With(Ask("bash-short"), new { command }));

    [Fact]
    public void ASpaceMissingAtARowsEndNeedsTheNameAndOneMissingAnywhereElseIsNeverForgiven()
    {
        string[] rows = [" echo one two three", "  four five"];

        Assert.False(TeammateDialog.CommandShown(rows, 24, "echo one two three  four five"));
        Assert.True(TeammateDialog.CommandShown(rows, 24, "echo one two three  four five", named: true));
        Assert.False(TeammateDialog.CommandShown(rows, 24, "echo  one two three four five", named: true));
        Assert.False(TeammateDialog.CommandShown([" echo ok #", "  rm x"], 24, "echo ok #  rm x", named: true));     // it would all have fitted
    }

    [Theory]
    [InlineData("echo a\u00a0b", " echo a\u00a0b")]
    [InlineData("echo a\u200bb", " echo a\u200bb")]
    [InlineData("echo \u001b[31m", " echo \u001b[31m")]
    [InlineData("echo \ue000", " echo \ue000")]
    [InlineData("echo a\u2028b", " echo a\u2028b")]
    [InlineData("", " ")]
    public void ACommandACaptureCannotShowIsNeverMatched(string command, string row)
    {
        Assert.Equal(AskKeyAnswer.InputNotShown, Ran(command, row));
        Assert.Equal("", Ran("echo a b", " echo a b"));
        Assert.False(TeammateDialog.CommandShown([], 80, "echo a b"));
    }

    // With the name on screen a tab may be drawn as a run of spaces and the spaces at a line's end may be missing.
    // Nothing else is loosened, and without the name nothing is.
    [Theory]
    [InlineData("echo a\tb", " echo a        b", "")]
    [InlineData("echo a\tb", " echo a  b", "")]
    [InlineData("echo a\tb", " echo a b", AskKeyAnswer.InputNotShown)]
    [InlineData("echo a\tb", " echo ab", AskKeyAnswer.InputNotShown)]
    [InlineData("echo a\tb", " echo a        c", AskKeyAnswer.InputNotShown)]
    [InlineData("echo a  ", " echo a", "")]
    [InlineData("echo a  ", " echo b", AskKeyAnswer.InputNotShown)]
    [InlineData("echo  a", " echo a", AskKeyAnswer.InputNotShown)]
    public void ATabAndTheSpacesAtALinesEndAreAllTheWhitespaceThatMayDiffer(string command, string row, string why) =>
        Assert.Equal(why, Ran(command, row));

    [Fact]
    public void WithoutTheNameATabIsNotForgiven()
    {
        var split = Screen("bash-tab-110x139").Replace(" Bash command · from the omar agent", " Bash    · from the omar\n command   agent");

        Assert.Equal("", Why(Screen("bash-tab-110x139"), Ask("bash-tab")));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(split, Ask("bash-tab")));
        Assert.Equal("", Why(split, With(Ask("bash-tab"), new { command = Ask("bash-tab").Input.GetProperty("command").GetString()!.Replace("\t", "        ") })));
    }

    [Fact]
    public void AFieldTheDialogMayNotShowIsNotAMatch()
    {
        var screen = Screen("bash-short-110x50");
        var ask = Ask("bash-short");
        const string command = "touch /private/tmp/cb568/dlg/proj/short.txt";

        Assert.Equal("", Why(screen, With(ask, new { command, timeout = 5000, run_in_background = true })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { command, dangerouslyDisableSandbox = true })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { command = 5 })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { description = "no command" })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, ask with { Tool = "PowerShell" }));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, ask with { Tool = "Write" }));
    }

    // ---- files ----

    [Fact]
    public void AWriteMatchesOnlyThisFileAndThisWholeContent()
    {
        var screen = Screen("write-new-45x23");
        var ask = Ask("write-new");
        var path = ask.Input.GetProperty("file_path").GetString()!;
        var content = ask.Input.GetProperty("content").GetString()!;
        string With_(string p, string c) => Why(screen, With(ask, new { file_path = p, content = c }));

        Assert.Equal("", With_(path, content));
        Assert.Equal(AskKeyAnswer.InputNotShown, With_("/private/tmp/cb568/other/notes.md", content));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, ask, cwd: "/private/tmp/cb568/other"));
        Assert.Equal(AskKeyAnswer.InputNotShown, With_(path, content + "more\n"));
        Assert.Equal(AskKeyAnswer.InputNotShown, With_(path, content.Replace("two spaces", "two  spaces")));
        Assert.Equal(AskKeyAnswer.InputNotShown, With_(path, content.Replace("pane is", "paneis")));   // at the row's end
        Assert.Equal("", With_(path, content.Replace("last", "last ")));                              // not drawn, and forgiven by name
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { file_path = path })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { content })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { file_path = path, content, mode = "x" })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen.Replace(" notes.md\n", " notes.md\n and more\n"), ask));
    }

    [Fact]
    public void AFileWithWideCharactersMatchesOnlyWhileNoLineCouldBeCut()
    {
        Assert.True(TeammateDialog.CreateShown(["  1 日本"], 24, "日本\n"));
        Assert.False(TeammateDialog.CreateShown(["  1 日本日本日本日本日本"], 24, "日本日本日本日本日本\n"));
        Assert.False(TeammateDialog.CreateShown(["  1 a"], 5, "a"));   // no room for text at all
        Assert.True(TeammateDialog.CreateShown(["  1 a", "  2", "  3 b"], 24, "a\n\nb"));
    }

    [Fact]
    public void AnOverwriteMatchesOnlyWhenEveryLineOfTheNewFileIsThere()
    {
        var screen = Screen("write-over-110x139");
        var ask = Ask("write-over");
        string Content(string c) => Why(screen, With(ask, new { file_path = ask.Input.GetProperty("file_path").GetString(), content = c }));

        Assert.Equal("", Content("# Notes\nonly this now\n"));
        Assert.Equal(AskKeyAnswer.InputNotShown, Content("# Notes\nonly this now\nand this\n"));
        Assert.Equal(AskKeyAnswer.InputNotShown, Content("# Notes\nlast\n"));                      // a line being removed is not a line kept
        Assert.Equal(AskKeyAnswer.InputNotShown, Content("only this now\n"));
        Assert.Equal(AskKeyAnswer.InputNotShown, Content("# Notes\n\tonly this now\n"));
        Assert.False(TeammateDialog.OverwriteShown(["  1  a", "  9 +b"], 60, "a\nb"));             // lines between them were left out
        Assert.True(TeammateDialog.OverwriteShown(["  1  a", "  2 +b"], 60, "a\nb"));
    }

    [Fact]
    public void AnEditMatchesOnlyTheReplacementItDraws()
    {
        var screen = Screen("edit-45x23");
        var ask = Ask("edit");
        var path = ask.Input.GetProperty("file_path").GetString();
        const string now = "the end, replaced by an edit";
        string Edit(string o, string n, bool all = false) => Why(screen, With(ask, new { file_path = path, old_string = o, new_string = n, replace_all = all }));

        Assert.Equal("", Edit("last", now));
        Assert.Equal("", Edit("or less\nlast", "or less\n" + now));   // the same change asked for with a line above it
        Assert.Equal(AskKeyAnswer.InputNotShown, Edit("last", now + "!"));
        Assert.Equal(AskKeyAnswer.InputNotShown, Edit("first", now));
        Assert.Equal(AskKeyAnswer.InputNotShown, Edit("", now));
        Assert.Equal(AskKeyAnswer.InputNotShown, Edit("la\tst", now));
        Assert.Equal(AskKeyAnswer.NotMeasured, Edit("last", now, all: true));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { file_path = path, old_string = "last" })));
        Assert.Equal(AskKeyAnswer.NotMeasured, Why(screen, With(ask, new { file_path = path, new_string = now })));
    }

    // Rows as drawn at 24 columns, 20 of them text.
    [Theory]
    [InlineData(new[] { " 1 -one", " 1 +two" }, "one", "two", true)]
    [InlineData(new[] { " 1 -one", " 1 +the end, replaced by", "   + an edit" }, "one", "the end, replaced by an edit", true)]
    [InlineData(new[] { " 1 -one", " 1 +the end, replaced", "   +an edit" }, "one", "the end, replaced   an edit", true)]     // a full row: its width says how many spaces the capture dropped
    [InlineData(new[] { " 1 -one", " 1 +the end, replaced", "   +an edit" }, "one", "the end, replaced an edit", false)]
    [InlineData(new[] { " 1 -one", " 1 +the end, replacedby", "   +an edit" }, "one", "the end, replacedby an edit", true)]
    [InlineData(new[] { " 1 -one", "   …", " 9 +two" }, "one", "two", false)]
    [InlineData(new[] { " 1 -one", "   +two" }, "one", "two", false)]
    [InlineData(new[] { "   +two" }, "one", "two", false)]
    [InlineData(new[] { " 1 -日本", "   -x" }, "日本", "", false)]
    [InlineData(new[] { " 1  a", " 2 -b", " 3  a" }, "b\n", "", true)]
    [InlineData(new[] { " 1  b", " 2 -b", " 2 +c" }, "b", "c", true)]                                                          // the second "b" of two
    [InlineData(new string[0], "one", "two", false)]
    [InlineData(new[] { " 1 -x = foo + 1", " 1 +x = bar + 1" }, "foo", "bar", true)]                                             // a piece of a line
    [InlineData(new[] { " 1 -x = foo + 1", " 1 +x = bar + 2" }, "foo", "bar", false)]                                            // and a change beside it
    [InlineData(new[] { " 1 -x = foo + 1", " 1 +x =  + 1" }, "foo", "", true)]
    [InlineData(new[] { " 1  a", " 2 -b", " 2 +c", " 3  d" }, "a\nb\nd", "a\nc\nd", true)]                                       // unchanged lines around the change
    [InlineData(new[] { " 1 -same", " 1 +same", " 2 -b", " 2 +c" }, "b", "c", false)]                                             // a row redrawn that the edit does not touch
    [InlineData(new[] { " 1 -a", " 3 -b", " 1 +c" }, "a\nb", "c", false)]                                                        // line 2 is left out
    [InlineData(new[] { "   x", " 1 -a", " 1 +c" }, "a", "c", false)]                                                            // no start to the first row
    public void ADiffIsReadBackRowByRow(string[] rows, string old, string now, bool shown) =>
        Assert.Equal(shown, TeammateDialog.EditShown(rows, 24, old, now));

    private static readonly string[] Old = Enumerable.Range(1, 12).Select(i => $"old {i}").ToArray(), New = Enumerable.Range(1, 12).Select(i => $"new {i}").ToArray();

    // Not captured: an edit taller than the pane. The rows are drawn as the whole ones are, and the top ones taken
    // off. 24 columns, 12 lines for 12, two lines of the file around them.
    private static List<string> EditRows(int show) =>
        new[] { "  1  before" }.Concat(Old.Select((l, i) => $" {i + 2,2} -{l}")).Concat(New.Select((l, i) => $" {i + 2,2} +{l}")).Append(" 14  after").TakeLast(show).ToList();

    [Theory]
    [InlineData(26, true)]
    [InlineData(20, true)]       // some of what goes, all of what comes
    [InlineData(13, true)]       // none of what goes
    [InlineData(5, true)]        // four rows of it and one after
    [InlineData(4, false)]       // three
    public void ACutEditIsMatchedOnItsEnd(int show, bool shown)
    {
        var (old, now) = (string.Join("\n", Old), string.Join("\n", New));
        var rows = EditRows(show);

        Assert.Equal(shown, TeammateDialog.EditShown(rows, 24, old, now, cut: true));
        Assert.Equal(show == 26, TeammateDialog.EditShown(rows, 24, old, now));
        Assert.False(TeammateDialog.EditShown(rows, 24, old, now + "x", cut: true));
        Assert.False(TeammateDialog.EditShown(rows, 24, old, "new 12", cut: true));                       // rows above it that it does not make
        if (show > 13) Assert.False(TeammateDialog.EditShown(rows, 24, old.Replace("old 12", "old twelve"), now, cut: true));
    }

    [Fact]
    public void TheLinesAroundACutEditHaveToBeTheSameOnBothSides()
    {
        // The request's own text is c to "new": one line of it unchanged and on screen, then the changed one, twice.
        var old = "a\nb\nc\nold";
        string[] rows = ["  2  b", "  3  c", "  4 -old y", "  4 +new y", "  5  i"];
        var now = old.Replace("\nold", "\nnew");

        Assert.True(TeammateDialog.EditShown(rows, 24, old, now, cut: true));
        Assert.False(TeammateDialog.EditShown(rows[1..], 24, old, now, cut: true));                       // three rows of it
        Assert.False(TeammateDialog.EditShown(rows, 24, "old", "new", cut: true));                        // two: the others are the file's
        Assert.False(TeammateDialog.EditShown(rows, 24, old.Replace("c", "x"), now.Replace("c", "x"), cut: true));
        Assert.False(TeammateDialog.EditShown([.. rows[..3], "  4 +new z", rows[4]], 24, old, now, cut: true));      // what follows on the line differs
        Assert.False(TeammateDialog.EditShown(["  2  }", .. rows[1..]], 24, old.Replace("b", "}"), now.Replace("b", "}"), cut: true));
        Assert.False(TeammateDialog.EditShown(["   x", "   y"], 24, "old", "new", cut: true));
    }

    // The first row shown may be the middle of a long line: no number, its sign and the rest of its text.
    [Fact]
    public void ACutDiffMayStartInTheMiddleOfALine()
    {
        var last = Enumerable.Range(2, 9).Select(i => $"line {i}").ToList();
        var rows = new[] { "    +end of the first" }.Concat(last.Select((l, i) => $" {i + 2,2} +{l}")).ToList();
        var content = "a long start and the end of the first\n" + string.Join("\n", last);

        Assert.True(TeammateDialog.OverwriteShown(rows, 24, content, cut: true));
        Assert.False(TeammateDialog.OverwriteShown(rows, 24, content));
        Assert.False(TeammateDialog.OverwriteShown(rows, 24, content.Replace("the first", "another"), cut: true));
        Assert.False(TeammateDialog.OverwriteShown(rows, 24, content + "\nmore", cut: true));
        Assert.False(TeammateDialog.OverwriteShown(rows, 24, string.Join("\n", last), cut: true));                 // more rows than the file has lines
        string[] end = ["  1  x", "  2 +a", "  3 +b", "  4 +c"];
        Assert.True(TeammateDialog.OverwriteShown(end, 24, "x\na\nb\nc", cut: true));
        Assert.False(TeammateDialog.OverwriteShown(end[1..], 24, "x\na\nb\nc", cut: true));                       // three rows
        Assert.False(TeammateDialog.OverwriteShown(["  1  }", .. end[1..]], 24, "}\na\nb\nc", cut: true));       // and three that say something
        Assert.False(TeammateDialog.OverwriteShown(rows.Prepend("     x").ToList(), 24, content, cut: true));
        Assert.True(TeammateDialog.EditShown(rows, 24, "gone", content, cut: true));
    }

    [Theory]
    [InlineData("notes.md", "/a/b/notes.md")]
    [InlineData("../c/./o.txt", "/a/c/o.txt")]
    [InlineData("/x/y.txt", "/x/y.txt")]
    [InlineData("../../../../z", "/z")]
    public void AShownPathIsResolvedFromTheSessionsFolder(string shown, string path) => Assert.Equal(path, TeammateDialog.Resolve("/a/b", shown));

    // ---- MCP ----

    [Fact]
    public void AnMcpDialogMatchesOnlyThisToolAndThisInput()
    {
        var screen = Screen("mcp-args-110x139");
        var ask = Ask("mcp-args");

        Assert.Equal("", Why(screen, ask));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, ask with { Tool = "mcp__playwright__browser_navigate_back" }));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, With(ask, new { url = "about:blank#2" })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen, With(ask, new { })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen.Replace(" url: \"about:blank\"", " about:blank"), ask));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(Screen("mcp-noargs-110x139"), With(Ask("mcp-noargs"), new { id = 1 })));
        Assert.Equal(AskKeyAnswer.InputNotShown, Why(screen.Replace(" About the", new string('╌', 20) + "\n About the"), ask));
        Assert.Equal(AskKeyAnswer.Unreadable, Why(screen, ask with { Tool = "Bash" }));      // what a tool says about itself is no part of a command's dialog
    }

    [Fact]
    public void ARequestThatNamesNobodyOrHoldsNoInputCannotBeLookedFor()
    {
        var request = AskKeyAnswerTeammateTests.Request("bash-short");

        Assert.Equal(("tm-bash-short", "tina", "Bash"), (TeammateAsk.Of(request)!.Id, TeammateAsk.Of(request)!.Agent, TeammateAsk.Of(request)!.Tool));
        Assert.Null(TeammateAsk.Of(request with { Teammate = null }));
        Assert.Null(TeammateAsk.Of(request with { ToolInput = null }));
        Assert.Null(TeammateAsk.Of(request with { ToolInput = JsonSerializer.SerializeToElement("text") }));
    }
}
