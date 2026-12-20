using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-397: TrustPrompt over real captures (Claude Code 2.1.330, the mini's
/// tmux): plain and hooks-warning variants, marker on No and on Yes, at 100, 80
/// and 32 columns, plus controls where Claude showed its input box and asked
/// nothing. The other CLIs' dialogs are CB-313's.
/// </summary>
public class TrustPromptTests
{
    private static string Screens(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ScreenReadFixtures", name + ".txt"));

    private static TrustPrompt.Reading Read(string? screen, string cwd = TrustScreens.Folder, NewChatCli cli = NewChatCli.ClaudeCode, string? resolved = null) =>
        TrustPrompt.Read(screen, cwd, cli, resolved);

    public static TheoryData<string, string, string, bool> Real() => new()
    {
        { "plain-w100-no", TrustScreens.Folder, "No", false },
        { "plain-w100-yes", TrustScreens.Folder, "Yes", false },
        { "plain-w80-no", TrustScreens.Folder, "No", false },
        { "plain-w80-yes", TrustScreens.Folder, "Yes", false },
        { "plain-w32-no", TrustScreens.Folder, "No", false },
        { "hooks-w100-no", TrustScreens.HooksFolder, "No", true },
        { "hooks-w100-yes", TrustScreens.HooksFolder, "Yes", true },
        { "hooks-w80-no", TrustScreens.HooksFolder, "No", true },
        { "hooks-w80-yes", TrustScreens.HooksFolder, "Yes", true },
        { "hooks-w32-no", TrustScreens.HooksFolder, "No", true },
        { "conhost-home-w120-no", TrustScreens.WindowsHome, "No", true },
        { "conhost-home-w120-yes", TrustScreens.WindowsHome, "Yes", true },
        { "conhost-plain-w120-no", TrustScreens.WindowsPlain, "No", false },
        { "conhost-plain-w120-yes", TrustScreens.WindowsPlain, "Yes", false },
        { "conhost-unicode-home-w120-no", TrustScreens.WindowsHome, "No", true },
        { "conhost-unicode-home-w120-yes", TrustScreens.WindowsHome, "Yes", true },
    };

    // CB-476: a Windows folder binds however a launch spells it (case, either
    // slash, a trailing separator); a different folder never does.
    [Theory]
    [InlineData(@"C:\Users\warre")]
    [InlineData(@"c:\users\WARRE")]
    [InlineData(@"C:/Users/warre")]
    [InlineData(@"C:\Users\warre\")]
    [InlineData(@"c:/users/warre/")]
    public void A_windows_folder_binds_however_it_is_spelled(string cwd)
    {
        Assert.Equal(new TrustPrompt.Reading(TrustPrompt.Kind.Answerable, TrustPrompt.Option.No, true), Read(TrustScreens.ConsoleOnNo, cwd));
    }

    [Theory]
    [InlineData(@"C:\Users\warre2")]
    [InlineData(@"C:\Users\warre\sub")]
    [InlineData(@"C:\Users")]
    [InlineData(@"D:\Users\warre")]
    [InlineData(@"C:")]
    [InlineData("/Users/warre")]
    [InlineData(@"\\")]
    public void A_different_windows_folder_never_binds(string cwd)
    {
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.ConsoleOnNo, cwd).Kind);
    }

    // The macOS comparison is untouched: case and a backslash still matter there.
    [Fact]
    public void A_posix_folder_is_still_compared_exactly()
    {
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(TrustScreens.OnNo, TrustScreens.Folder + "/").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, TrustScreens.Folder.ToUpperInvariant()).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, TrustScreens.Folder + "\\").Kind);
    }

    [Theory]
    [MemberData(nameof(Real))]
    public void The_real_prompt_is_answerable_with_its_marker_and_whether_it_warns_of_hooks(string fixture, string folder, string marker, bool hooks)
    {
        Assert.Equal(new TrustPrompt.Reading(TrustPrompt.Kind.Answerable, Enum.Parse<TrustPrompt.Option>(marker), hooks), Read(TrustScreens.Read(fixture), folder));
    }

    // Claude showed its input box and asked nothing: a fresh folder that is not a git repository.
    [Theory]
    [InlineData("nongit-file-w80-no")]
    [InlineData("nongit-hooks-w80-no")]
    public void A_folder_that_did_not_ask_reads_nothing(string fixture)
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.Read(fixture), "/private/tmp/cb397-w/nongit-file"));
    }

    // CB-397 addendum 2: asked as /tmp/x, printed as /private/tmp/x.
    [Fact]
    public void A_folder_asked_through_a_link_binds_on_its_resolved_spelling_and_on_neither_alone()
    {
        var screen = TrustScreens.Read("tmpfolder-w100-no");
        const string asked = "/tmp/cb397-lnk";
        const string physical = "/private/tmp/cb397-lnk";

        Assert.Equal(TrustPrompt.Kind.Answerable, Read(screen, asked, resolved: physical).Kind);
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(screen, physical, resolved: asked).Kind);
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(screen, physical).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen, asked).Kind);
        // A third folder is refused whichever spellings are offered.
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen, "/tmp/other", resolved: "/private/tmp/other").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen, asked, resolved: "").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen, asked, resolved: null).Kind);
    }

    [Fact]
    public void Another_folder_does_not_bind_and_is_never_answered()
    {
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, "/private/tmp/cb397-w/other").Kind);
        // "/tmp/..." is inside "/private/tmp/...": containment must not bind.
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, "/tmp/cb397-w/git-plain").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, "").Kind);
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(TrustScreens.OnNo, TrustScreens.Folder + "/").Kind);
    }

    [Fact]
    public void Only_claude_code_is_answered()
    {
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, cli: NewChatCli.Codex).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo, cli: NewChatCli.Grok).Kind);
    }

    [Theory]
    [InlineData("tmux-grok-trustdialog")]
    [InlineData("wt-codex-trustdialog")]
    public void Grok_and_codex_trust_dialogs_are_reported_never_answered(string fixture)
    {
        Assert.Equal(new TrustPrompt.Reading(TrustPrompt.Kind.Unanswerable), Read(Screens(fixture), cli: NewChatCli.Grok));
    }

    [Theory]
    [InlineData("conhost-claude-none")]
    [InlineData("conhost-claude-prompt")]
    [InlineData("conhost-codex-updatedialog")]
    public void Other_screens_read_nothing(string fixture)
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(Screens(fixture)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void An_unreadable_pane_reads_nothing(string? screen)
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(screen));
    }

    [Fact]
    public void The_wording_followed_by_anything_but_the_footer_reads_nothing()
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.OnNo.TrimEnd() + "\n\n$ ls\n"));
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.OnNo.Replace("Is this a project you created or one you trust?", "Is this fine?")));
    }

    [Fact]
    public void Option_lines_must_be_exactly_two_with_exactly_one_marker()
    {
        var both = TrustScreens.OnNo.Replace("   Yes, I trust this folder", " ❯ Yes, I trust this folder");
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(both));
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.OnNo.Replace("❯ No, exit", "  No, exit")));
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.OnNo.Replace("   Yes, I trust this folder\n", "")));
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(TrustScreens.OnNo.Replace(" Security guide", " ❯ No, exit\n Security guide")));
    }

    [Fact]
    public void A_screen_with_the_heading_but_no_folder_line_does_not_bind()
    {
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(TrustScreens.OnNo.Replace("Quick safety check:", "Checking:")).Kind);
    }

    [Theory]
    [InlineData("plain-w100-no")]
    [InlineData("plain-w32-no")]
    [InlineData("hooks-w100-no")]
    [InlineData("hooks-w32-no")]
    public void The_claude_trust_screen_is_a_first_run_dialog(string fixture)
    {
        Assert.True(FirstRunDialogs.Is(TrustScreens.Read(fixture)));
    }

    // The question text ahead of the heading leaves no folder line between them to bind.
    [Fact]
    public void A_screen_whose_question_text_comes_before_the_heading_does_not_bind()
    {
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read("Quick safety check: earlier\n" + TrustScreens.OnNo).Kind);
    }

    // A launched folder of "/" alone keeps its slash: it is not trimmed to nothing.
    [Fact]
    public void A_launched_folder_of_just_a_slash_binds_to_a_prompt_for_it()
    {
        var root = TrustScreens.OnNo.Replace(TrustScreens.Folder, "/");
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(root, "/").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(root, "/tmp").Kind);
    }

    // CB-477: real captures (tmux and Windows Terminal) of the imports dialog a
    // fresh folder shows before hooks run. It is reported, never answered.
    [Theory]
    [InlineData("tmux-claude-importdialog")]
    [InlineData("wt-claude-importdialog")]
    public void The_imports_dialog_reads_as_answerable_on_the_option_it_marks(string fixture)
    {
        var reading = Read(Screens(fixture));
        Assert.Equal(TrustPrompt.Kind.Answerable, reading.Kind);
        Assert.Equal(TrustPrompt.Option.No, reading.Marker);
        Assert.False(reading.Hooks);
    }

    // CB-516: the same capture with the marker on the other line (what a Down leaves).
    [Fact]
    public void The_imports_dialog_with_the_marker_on_yes_reads_yes()
    {
        var screen = Screens("tmux-claude-importdialog")
            .Replace("❯ No, disable external imports", "  No, disable external imports")
            .Replace("  Yes, allow external imports", "❯ Yes, allow external imports");
        Assert.Equal(TrustPrompt.Option.Yes, Read(screen).Marker);
    }

    // Only Claude Code's own wording, drawn whole with one marker, is answered.
    [Fact]
    public void The_imports_dialog_is_not_answerable_for_another_cli_or_when_cut_off_or_unmarked()
    {
        var screen = Screens("tmux-claude-importdialog");
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen, cli: NewChatCli.Codex).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen.Replace("Enter to confirm · Esc to cancel", "")).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen.Replace("❯ No, disable external imports", "  No, disable external imports")).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(screen.Replace("  Yes, allow external imports", "❯ Yes, allow external imports")).Kind);
    }

    [Theory]
    [InlineData("tmux-claude-importdialog")]
    [InlineData("wt-claude-importdialog")]
    public void The_imports_dialog_is_named(string fixture)
    {
        var reading = Read(Screens(fixture));
        Assert.Equal("Allow external CLAUDE.md file imports?", reading.Dialog);
    }

    [Fact]
    public void Other_screens_are_unchanged_by_the_imports_wording()
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(Screens("conhost-claude-none")));
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(TrustScreens.OnNo).Kind);
        Assert.Null(Read(TrustScreens.OnNo).Dialog);
        Assert.Null(Read(Screens("tmux-grok-trustdialog"), cli: NewChatCli.Grok).Dialog);
    }

    // CB-516: the real pane of a pending imports dialog (claude 2.1.332), captured
    // on the mini by QA and committed as captured, only the home path scrubbed.
    // Its footer reads "Esc to disable", not "Esc to cancel".
    // It must read as a question the requester can answer, with the marker on
    // the option Claude Code draws it on.
    [Fact]
    public void The_live_imports_capture_reads_as_an_answerable_question()
    {
        var reading = Read(Screens("tmux-claude-importdialog-live"));
        Assert.Equal(TrustPrompt.Kind.Answerable, reading.Kind);
        Assert.Equal("Allow external CLAUDE.md file imports?", reading.Dialog);
        Assert.Equal(TrustPrompt.Option.No, reading.Marker);
    }

    // Negative control: a pane that is not the imports dialog gives no question.
    [Fact]
    public void A_pane_without_the_imports_dialog_gives_no_imports_question()
    {
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(Screens("conhost-claude-none")));
        Assert.Null(Read(Screens("tmux-claude-importdialog-live").Replace("Allow external CLAUDE.md file imports?", "Something else?")).Dialog);
    }

    // CB-569: Claude Code 2.1.353's layout (Captures/cb569), no "Accessing workspace:" line.
    private const string NewFolder = "/private/tmp/cb569cap.Fs2r/proj";
    private static string NewScreen => Cb569Captures.Screen("trust-v2.1.353");

    [Fact]
    public void The_2_1_353_layout_is_answerable_for_exactly_its_folder()
    {
        Assert.Equal(new TrustPrompt.Reading(TrustPrompt.Kind.Answerable, TrustPrompt.Option.No), Read(NewScreen, NewFolder));
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(NewScreen, "/tmp/x", resolved: NewFolder).Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(NewScreen, "/private/tmp/cb569cap.Fs2r").Kind);
        Assert.Equal(TrustPrompt.Kind.Unanswerable, Read(NewScreen, NewFolder, NewChatCli.Codex).Kind);
    }

    [Fact]
    public void The_2_1_353_layout_reads_the_marker_on_yes_and_nothing_when_cut_off()
    {
        var onYes = NewScreen.Replace("❯ No, exit", "  No, exit").Replace("  Yes, I trust", "❯ Yes, I trust");
        Assert.Equal(TrustPrompt.Option.Yes, Read(onYes, NewFolder).Marker);
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(NewScreen.Replace("enter to confirm", "enter to go on"), NewFolder));
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(NewScreen.Replace("❯ No, exit", "  No, exit"), NewFolder));
        // Without the warning line it is not the trust question.
        Assert.Equal(TrustPrompt.Reading.Nothing, Read(NewScreen.Replace("Files here can run code without asking", "Something else"), NewFolder));
    }

    [Fact]
    public void A_lowercase_footer_is_read_in_the_older_layout_and_the_imports_dialog_too()
    {
        var lower = TrustScreens.OnNo.Replace("Enter to confirm · Esc to cancel", "enter to confirm · esc to cancel");
        Assert.Contains("esc to cancel", lower);
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(lower).Kind);
        var imports = Screens("tmux-claude-importdialog-live").Replace("Enter to confirm · Esc to disable", "enter to confirm · esc to disable");
        Assert.Equal(TrustPrompt.Kind.Answerable, Read(imports).Kind);
    }

    [Fact]
    public void Mentions_finds_a_trust_question_in_any_wording_and_nothing_else()
    {
        Assert.True(TrustPrompt.Mentions(NewScreen));
        Assert.True(TrustPrompt.Mentions(TrustScreens.OnNo));
        Assert.True(TrustPrompt.Mentions("Do you trust the files in this folder?"));
        Assert.False(TrustPrompt.Mentions("$ \nenter to confirm · esc to cancel"));
        Assert.False(TrustPrompt.Mentions(" "));
        Assert.False(TrustPrompt.Mentions(null));
    }
}
