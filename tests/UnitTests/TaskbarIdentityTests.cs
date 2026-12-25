using Avalonia.Media;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-601: the decisions behind giving each Claude Desktop profile its own Windows taskbar button. Every
/// rule is pure, and the watcher runs against a fake shell, so none of this needs a desktop.
/// </summary>
public class TaskbarIdentityRulesTests
{
    private static readonly IReadOnlySet<int> Mains = new HashSet<int> { 10, 20 };

    [Theory]
    [InlineData("Chrome_WidgetWin_1", true, 10, true)]
    [InlineData("Chrome_WidgetWin_1", false, 10, false)]   // hidden helper or tray window
    [InlineData("Chrome_WidgetWin_0", true, 10, false)]    // another Chromium class
    [InlineData("Chrome_WidgetWin_1", true, 99, false)]    // not a Claude Desktop main process
    public void A_claude_window_is_a_visible_chromium_window_of_a_main_process(
        string cls, bool visible, int pid, bool expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.IsClaudeWindow(new TaskbarWindow(1, pid, cls, visible), Mains));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(@"C:\Users\x\AppData\Roaming\Claude", null)]          // explicit default
    [InlineData(@"C:\Users\x\AppData\Roaming\claude\", null)]         // trailing slash, any case
    [InlineData(@"C:\Users\x\AppData\Roaming\Claude-Work", "Claude-Work")]
    [InlineData("/data/Claude-Two/", "Claude-Two")]
    [InlineData("Claude-Bare", "Claude-Bare")]
    [InlineData(@"\", null)]
    public void The_profile_is_the_last_folder_and_the_default_has_none(string? dir, string? expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.ProfileFolder(dir));

    [Fact]
    public void The_id_is_prefixed_cleaned_and_capped()
    {
        Assert.Equal("Orbweaver.Claude.Claude-Work", TaskbarIdentityRules.Aumid("Claude-Work"));
        Assert.Equal("Orbweaver.Claude.My_Profile_1", TaskbarIdentityRules.Aumid("My Profile!1"));
        Assert.Equal(128, TaskbarIdentityRules.Aumid(new string('a', 300)).Length);
    }

    [Fact]
    public void Build_names_the_button_and_relaunches_the_same_profile()
    {
        var id = TaskbarIdentityRules.Build("Claude-Work", @"D:\p\Claude-Work", "Work", @"C:\i\w.ico", @"C:\a\claude-desktop.exe");

        Assert.Equal("Orbweaver.Claude.Claude-Work", id.Aumid);
        Assert.Equal("Claude (Work)", id.DisplayName);
        Assert.Equal(@"C:\i\w.ico", id.IconPath);
        Assert.Equal("\"C:\\a\\claude-desktop.exe\" --user-data-dir=\"D:\\p\\Claude-Work\"", id.RelaunchCommand);
    }

    private static TaskbarIdentity Id(string name = "Claude (Work)", string? icon = @"C:\i\w.ico") =>
        new("Orbweaver.Claude.Claude-Work", name, icon, "cmd");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Claude_pzs8sxrjxfjjc!Claude")]
    [InlineData("Orbweaver.Claude.Other")]
    public void A_window_not_reading_back_our_id_is_written_whatever_we_remember(string? readBack)
    {
        Assert.Equal(TaskbarIdentityRules.Action.Write, TaskbarIdentityRules.Decide(readBack, Id(), null));
        Assert.Equal(TaskbarIdentityRules.Action.Write,
            TaskbarIdentityRules.Decide(readBack, Id(), new TaskbarIdentityRules.Applied(Id(), true)));
    }

    [Fact]
    public void A_window_with_our_id_and_nothing_changed_is_left_alone()
    {
        var same = new TaskbarIdentityRules.Applied(Id(), true);
        Assert.Equal(TaskbarIdentityRules.Action.Skip,
            TaskbarIdentityRules.Decide("Orbweaver.Claude.Claude-Work", Id(), same));
        // No icon to send is also a settled state.
        Assert.Equal(TaskbarIdentityRules.Action.Skip,
            TaskbarIdentityRules.Decide("Orbweaver.Claude.Claude-Work", Id(icon: null),
                new TaskbarIdentityRules.Applied(Id(icon: null), true)));
    }

    [Fact]
    public void A_changed_name_or_icon_or_no_memory_writes_again_and_a_refused_icon_is_resent()
    {
        const string id = "Orbweaver.Claude.Claude-Work";
        var last = new TaskbarIdentityRules.Applied(Id(), true);

        Assert.Equal(TaskbarIdentityRules.Action.Write, TaskbarIdentityRules.Decide(id, Id(name: "Claude (New)"), last));
        Assert.Equal(TaskbarIdentityRules.Action.Write, TaskbarIdentityRules.Decide(id, Id(icon: @"C:\i\new.ico"), last));
        Assert.Equal(TaskbarIdentityRules.Action.Write, TaskbarIdentityRules.Decide(id, Id(), null));
        Assert.Equal(TaskbarIdentityRules.Action.SendIcon,
            TaskbarIdentityRules.Decide(id, Id(), new TaskbarIdentityRules.Applied(Id(), false)));
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Claude_1_x64__abc\app\claude.exe", @"C:\Program Files\WindowsApps\Claude_1_x64__abc\assets")]
    [InlineData(@"C:\Program Files\WindowsApps\Claude_1_x64__abc\app\claude.exe\", @"C:\Program Files\WindowsApps\Claude_1_x64__abc\assets")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("claude.exe", null)]
    [InlineData(@"app\claude.exe", null)]
    public void Artwork_sits_beside_the_app_folder(string? exe, string? expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.AssetsDirectory(exe));

    [Fact]
    public void Artwork_lookup_keeps_the_separator_the_path_used() =>
        Assert.Equal("/pkg/assets", TaskbarIdentityRules.AssetsDirectory("/pkg/app/claude.exe"));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("off", false)]
    [InlineData(" False ", false)]
    [InlineData("no", false)]
    public void The_switch_is_on_unless_explicitly_off(string? value, bool expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.EnabledFrom(value));
}

public class TaskbarIdentityStartAndLogTests
{
    [Theory]
    [InlineData(true, null, false, true)]
    [InlineData(true, "1", false, true)]
    [InlineData(false, null, false, false)]   // macOS and Linux start nothing
    [InlineData(true, "0", false, false)]     // switched off
    [InlineData(true, null, true, false)]     // already running
    public void It_starts_only_on_windows_when_on_and_not_already_running(
        bool windows, string? env, bool running, bool expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.ShouldStart(windows, env, running));

    [Fact]
    public void A_persistent_failure_is_logged_once_and_again_only_after_it_clears()
    {
        var lines = new List<string>();
        var log = new TaskbarIdentityLog(lines.Add);
        var failing = new TaskbarIdentityWatcher.Result(0, 2);

        log.Report(failing, []);
        log.Report(failing, []);
        log.Report(failing, []);
        Assert.Single(lines);

        log.Report(new TaskbarIdentityWatcher.Result(1, 0), []);   // recovered
        Assert.Single(lines);
        log.Report(failing, []);
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public void A_healthy_tick_says_nothing()
    {
        var lines = new List<string>();

        new TaskbarIdentityLog(lines.Add).Report(new TaskbarIdentityWatcher.Result(3, 0), []);

        Assert.Empty(lines);
    }

    [Fact]
    public void Each_distinct_error_is_said_once_and_the_count_is_capped()
    {
        var lines = new List<string>();
        var log = new TaskbarIdentityLog(lines.Add);

        log.Report(new TaskbarIdentityWatcher.Result(0, 0), ["A: x", "A: x", "B: y"]);
        log.Report(new TaskbarIdentityWatcher.Result(0, 0), ["A: x"]);
        Assert.Equal(["taskbar identity: A: x", "taskbar identity: B: y"], lines);

        for (var i = 0; i < 100; i++) log.Crashed(new InvalidOperationException("n" + i));
        Assert.Equal(TaskbarIdentityLog.MaxDistinctErrors, lines.Count);
    }

    [Fact]
    public void A_tick_that_throws_is_logged_with_its_type_and_message_once()
    {
        var lines = new List<string>();
        var log = new TaskbarIdentityLog(lines.Add);

        log.Crashed(new InvalidOperationException("boom"));
        log.Crashed(new InvalidOperationException("boom"));

        Assert.Equal(["taskbar identity: tick threw InvalidOperationException: boom"], lines);
    }

    [Fact]
    public void The_watcher_hands_back_why_a_window_failed()
    {
        var shell = new TaskbarIdentityWatcherTests.FakeShellForLog();
        var watcher = new TaskbarIdentityWatcher();

        watcher.Tick(shell, new TaskbarIdentityWatcherTests.ThrowingLook(), new TaskbarIdentityWatcherTests.NoIcons(), @"C:\a.exe");

        Assert.Equal(["InvalidOperationException: no name"], watcher.LastErrors);
    }

    [Fact]
    public void Two_profiles_with_one_folder_name_share_an_id_today()
    {
        // The id is keyed on the last folder segment only, the same as the
        // settings. Pinned so a change to that is a decision, not an accident.
        Assert.Equal(
            TaskbarIdentityRules.Aumid(TaskbarIdentityRules.ProfileFolder(@"C:\one\Claude-Work")!),
            TaskbarIdentityRules.Aumid(TaskbarIdentityRules.ProfileFolder(@"D:\other\Claude-Work")!));
        Assert.Equal(TaskbarIdentityRules.Aumid("a b"), TaskbarIdentityRules.Aumid("a_b"));
    }
}

public class TaskbarIdentityWatcherTests
{
    internal sealed class FakeShellForLog : ITaskbarShell
    {
        public IReadOnlyList<ClaudeInstance> Instances() => [new ClaudeInstance(10, @"D:\p\Claude-Boom")];
        public IReadOnlyList<TaskbarWindow> TopLevelWindows() => [new TaskbarWindow(1, 10, "Chrome_WidgetWin_1", true)];
        public string? ExecutablePath(int pid) => null;
        public string? ReadAumid(long handle) => null;
        public string? ReadIconResource(long handle) => null;
        public bool RefreshButton(long handle) => true;
        public bool WriteIdentity(long handle, TaskbarIdentity identity) => true;
        public bool SetIcon(long handle, string iconPath) => true;
    }

    internal sealed class ThrowingLook : IProfileLook
    {
        public (string, Color) Look(string profileFolder) => throw new InvalidOperationException("no name");
    }

    internal sealed class NoIcons : ITaskbarIconStore
    {
        public string? Ensure(string profileFolder, Color colour, string? exe) => null;
    }

    private sealed class FakeShell : ITaskbarShell
    {
        public List<ClaudeInstance> Running = [];
        public List<TaskbarWindow> Windows = [];
        public Dictionary<long, string?> Aumids = [];
        public List<(long Handle, TaskbarIdentity Identity)> Written = [];
        public List<(long Handle, string Icon)> Icons = [];
        public bool WriteOk = true;
        public bool ThrowOnRead;
        public bool IconOk = true;
        public Dictionary<long, string?> IconResources = [];
        public List<string> Calls = [];
        public List<long> Refreshed = [];

        public IReadOnlyList<ClaudeInstance> Instances() => Running;
        public IReadOnlyList<TaskbarWindow> TopLevelWindows() => Windows;
        public string? ExecutablePath(int pid) => $@"C:\pkg\app\claude{pid}.exe";

        public string? ReadAumid(long handle) =>
            ThrowOnRead ? throw new InvalidOperationException("gone") : Aumids.GetValueOrDefault(handle);

        public string? ReadIconResource(long handle) => IconResources.GetValueOrDefault(handle);

        public bool RefreshButton(long handle)
        {
            Calls.Add("refresh");
            Refreshed.Add(handle);
            return true;
        }

        public bool WriteIdentity(long handle, TaskbarIdentity identity)
        {
            if (!WriteOk) return false;
            Calls.Add("write");
            Written.Add((handle, identity));
            Aumids[handle] = identity.Aumid;
            IconResources[handle] = identity.IconPath is { } icon ? TaskbarIdentityRules.IconResource(icon) : null;
            return true;
        }

        public bool SetIcon(long handle, string iconPath)
        {
            Calls.Add("icon");
            Icons.Add((handle, iconPath));
            return IconOk;
        }
    }

    private sealed class FakeLook : IProfileLook
    {
        public (string, Color) Look(string profileFolder) =>
            profileFolder == "Claude-Boom" ? throw new InvalidOperationException("no name") : (profileFolder + "!", Colors.Red);
    }

    private sealed class FakeIcons(bool available = true) : ITaskbarIconStore
    {
        public readonly List<(string Folder, Color Colour, string? Exe)> Asked = [];

        public string? Ensure(string profileFolder, Color colour, string? claudeExecutablePath)
        {
            Asked.Add((profileFolder, colour, claudeExecutablePath));
            return available ? $@"C:\icons\{profileFolder}.ico" : null;
        }
    }

    private sealed class ChangingLook : IProfileLook
    {
        public string Name = "Work";
        public Color Colour = Colors.Red;

        public (string, Color) Look(string profileFolder) => (Name, Colour);
    }

    private sealed class ColourNamedIcons : ITaskbarIconStore
    {
        public string? Ensure(string profileFolder, Color colour, string? claudeExecutablePath) =>
            $@"C:\icons\{profileFolder}-{colour.R:x2}{colour.G:x2}{colour.B:x2}.ico";
    }

    private static (FakeShell Shell, ChangingLook Look, TaskbarIdentityWatcher Watcher) OneAppliedWindow()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)]
        };
        var look = new ChangingLook();
        var watcher = new TaskbarIdentityWatcher();
        watcher.Tick(shell, look, new ColourNamedIcons(), Alias);
        return (shell, look, watcher);
    }

    [Fact]
    public void First_sight_of_a_window_never_rebuilds_its_button()
    {
        var (shell, _, _) = OneAppliedWindow();

        Assert.Equal(["write", "icon"], shell.Calls);
        Assert.Empty(shell.Refreshed);
    }

    [Fact]
    public void A_steady_window_is_neither_rewritten_nor_rebuilt()
    {
        var (shell, look, watcher) = OneAppliedWindow();
        shell.Calls.Clear();

        watcher.Tick(shell, look, new ColourNamedIcons(), Alias);
        watcher.Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Empty(shell.Calls);
    }

    [Fact]
    public void A_changed_colour_on_a_window_that_has_our_id_rebuilds_its_button_after_the_icon_is_sent()
    {
        var (shell, look, watcher) = OneAppliedWindow();
        shell.Calls.Clear();
        look.Colour = Colors.Blue;

        var result = watcher.Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 0), result);
        Assert.Equal(["write", "icon", "refresh"], shell.Calls);
        Assert.Equal([100L], shell.Refreshed);

        shell.Calls.Clear();
        watcher.Tick(shell, look, new ColourNamedIcons(), Alias);
        Assert.Empty(shell.Calls);
    }

    [Fact]
    public void A_changed_colour_is_rebuilt_after_Orbweaver_restarts_under_the_open_window()
    {
        var (shell, look, _) = OneAppliedWindow();
        shell.Calls.Clear();
        look.Colour = Colors.Blue;

        new TaskbarIdentityWatcher().Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Equal(["write", "icon", "refresh"], shell.Calls);
    }

    [Fact]
    public void A_restart_with_the_same_colour_rewrites_but_does_not_rebuild()
    {
        var (shell, look, _) = OneAppliedWindow();
        shell.Calls.Clear();

        new TaskbarIdentityWatcher().Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Equal(["write", "icon"], shell.Calls);
    }

    [Fact]
    public void A_name_only_change_rewrites_the_identity_without_rebuilding_the_button()
    {
        var (shell, look, watcher) = OneAppliedWindow();
        shell.Calls.Clear();
        look.Name = "Renamed";

        watcher.Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Equal(["write", "icon"], shell.Calls);
        Assert.Empty(shell.Refreshed);
    }

    [Fact]
    public void A_refused_icon_on_a_colour_change_does_not_rebuild_the_button()
    {
        var (shell, look, watcher) = OneAppliedWindow();
        shell.Calls.Clear();
        shell.IconOk = false;
        look.Colour = Colors.Blue;

        var result = watcher.Tick(shell, look, new ColourNamedIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 1), result);
        Assert.DoesNotContain("refresh", shell.Calls);
    }

    [Fact]
    public void A_window_that_throws_does_not_stop_the_rest_of_the_tick()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Boom"), new ClaudeInstance(11, @"D:\p\Claude-Fine")],
            Windows = [Win(100, 10), Win(101, 11)]
        };

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 1), result);
        Assert.Equal(101, Assert.Single(shell.Written).Handle);
    }

    private const string Alias = @"C:\a\claude-desktop.exe";

    private static TaskbarWindow Win(long handle, int pid) => new(handle, pid, "Chrome_WidgetWin_1", true);

    [Fact]
    public void A_new_window_of_a_named_profile_gets_its_identity_then_its_icon()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)]
        };
        var icons = new FakeIcons();

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), icons, Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 0), result);
        var (handle, identity) = Assert.Single(shell.Written);
        Assert.Equal(100, handle);
        Assert.Equal("Orbweaver.Claude.Claude-Work", identity.Aumid);
        Assert.Equal("Claude (Claude-Work!)", identity.DisplayName);
        Assert.Equal(@"C:\icons\Claude-Work.ico", identity.IconPath);
        Assert.Contains("--user-data-dir=\"D:\\p\\Claude-Work\"", identity.RelaunchCommand);
        Assert.Equal([(100L, @"C:\icons\Claude-Work.ico")], shell.Icons);
        Assert.Equal(@"C:\pkg\app\claude10.exe", Assert.Single(icons.Asked).Exe);
    }

    [Fact]
    public void A_window_that_reads_back_its_id_and_matches_what_was_applied_is_left_alone()
    {
        var shell = One();
        var w = new TaskbarIdentityWatcher();
        w.Tick(shell, new FakeLook(), new FakeIcons(), Alias);
        shell.Written.Clear();

        var result = w.Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 0), result);
        Assert.Empty(shell.Written);
    }

    [Fact]
    public void A_restarted_profile_comes_back_with_a_new_handle_and_is_applied_again()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)]
        };
        var look = new FakeLook();
        var icons = new FakeIcons();
        var watcher = new TaskbarIdentityWatcher();

        watcher.Tick(shell, look, icons, Alias);
        watcher.Tick(shell, look, icons, Alias);
        Assert.Single(shell.Written);

        shell.Running = [new ClaudeInstance(11, @"D:\p\Claude-Work")];
        shell.Windows = [Win(200, 11)];
        watcher.Tick(shell, look, icons, Alias);
        Assert.Equal(1, watcher.Tracked);   // the old handle was forgotten

        Assert.Equal([100L, 200L], shell.Written.Select(w => w.Handle).ToArray());
    }

    private sealed class MutableLook : IProfileLook
    {
        public string Name = "Work";
        public Color Colour = Colors.Red;
        public (string, Color) Look(string profileFolder) => (Name, Colour);
    }

    private sealed class ColourIcons : ITaskbarIconStore
    {
        public bool Available = true;
        public string? Ensure(string profileFolder, Color colour, string? exe) =>
            Available ? $@"C:\icons\{profileFolder}-{colour.R:x2}.ico" : null;
    }

    private static FakeShell One() => new()
    {
        Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
        Windows = [Win(100, 10)]
    };

    [Fact]
    public void A_changed_name_is_written_on_the_next_tick_and_an_unchanged_one_is_not()
    {
        var shell = One(); var look = new MutableLook(); var icons = new ColourIcons(); var w = new TaskbarIdentityWatcher();

        w.Tick(shell, look, icons, Alias);
        w.Tick(shell, look, icons, Alias);
        Assert.Single(shell.Written);

        look.Name = "Renamed";
        w.Tick(shell, look, icons, Alias);

        Assert.Equal(2, shell.Written.Count);
        Assert.Equal("Claude (Renamed)", shell.Written[1].Identity.DisplayName);
    }

    [Fact]
    public void A_changed_colour_sends_the_new_icon_and_leaves_a_second_unchanged_profile_alone()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work"), new ClaudeInstance(20, @"D:\p\Claude-Other")],
            Windows = [Win(100, 10), Win(200, 20)]
        };
        var look = new ColourByFolder(); var icons = new ColourIcons(); var w = new TaskbarIdentityWatcher();

        w.Tick(shell, look, icons, Alias);
        shell.Icons.Clear(); shell.Written.Clear();

        look.Work = Colors.Blue;
        w.Tick(shell, look, icons, Alias);

        Assert.Equal(100, Assert.Single(shell.Written).Handle);
        Assert.Equal([(100L, @"C:\icons\Claude-Work-00.ico")], shell.Icons);
    }

    private sealed class ColourByFolder : IProfileLook
    {
        public Color Work = Colors.Red;
        public (string, Color) Look(string profileFolder) => (profileFolder, profileFolder.EndsWith("Work") ? Work : Colors.Green);
    }

    [Fact]
    public void A_refused_icon_is_retried_until_it_goes_on_and_then_not_resent()
    {
        var shell = One(); var look = new MutableLook(); var icons = new ColourIcons(); var w = new TaskbarIdentityWatcher();
        shell.IconOk = false;

        var first = w.Tick(shell, look, icons, Alias);
        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 1), first);

        shell.IconOk = true;
        var second = w.Tick(shell, look, icons, Alias);
        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 0), second);
        Assert.Single(shell.Written);               // identity not rewritten, only the icon
        Assert.Equal(2, shell.Icons.Count);

        shell.IconOk = false;                        // would fail if it were sent again
        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 0), w.Tick(shell, look, icons, Alias));
        Assert.Equal(2, shell.Icons.Count);
    }

    [Fact]
    public void A_retry_that_is_refused_again_counts_as_failed_and_keeps_trying()
    {
        var shell = One(); var look = new MutableLook(); var icons = new ColourIcons(); var w = new TaskbarIdentityWatcher();
        shell.IconOk = false;

        w.Tick(shell, look, icons, Alias);
        var again = w.Tick(shell, look, icons, Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 1), again);
    }

    [Fact]
    public void Artwork_that_arrives_late_is_sent_on_a_later_tick()
    {
        var shell = One(); var look = new MutableLook(); var icons = new ColourIcons { Available = false }; var w = new TaskbarIdentityWatcher();

        w.Tick(shell, look, icons, Alias);
        Assert.Empty(shell.Icons);

        icons.Available = true;
        w.Tick(shell, look, icons, Alias);
        Assert.Single(shell.Icons);
    }

    [Fact]
    public void A_window_that_already_carries_our_id_but_is_unknown_to_a_new_watcher_is_written_once()
    {
        var shell = One();
        shell.Aumids[100] = "Orbweaver.Claude.Claude-Work";
        var w = new TaskbarIdentityWatcher();

        w.Tick(shell, new MutableLook(), new ColourIcons(), Alias);
        w.Tick(shell, new MutableLook(), new ColourIcons(), Alias);

        Assert.Single(shell.Written);
    }

    [Fact]
    public void The_default_profile_and_foreign_windows_are_never_touched()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, null), new ClaudeInstance(20, @"D:\p\Claude")],
            Windows =
            [
                Win(100, 10),                                          // default, no flag
                Win(200, 20),                                          // default, explicit flag
                Win(300, 99),                                          // someone else's process
                new TaskbarWindow(400, 10, "Chrome_WidgetWin_1", false) // hidden
            ]
        };

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 0), result);
        Assert.Empty(shell.Written);
    }

    [Fact]
    public void With_no_claude_running_nothing_is_even_listed()
    {
        var shell = new FakeShell { Windows = [Win(100, 10)] };

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 0),
            new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias));
    }

    [Fact]
    public void Two_profiles_get_two_different_ids()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-A"), new ClaudeInstance(20, @"D:\p\Claude-B")],
            Windows = [Win(100, 10), Win(200, 20)]
        };

        new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(
            ["Orbweaver.Claude.Claude-A", "Orbweaver.Claude.Claude-B"],
            shell.Written.Select(w => w.Identity.Aumid).ToArray());
    }

    [Fact]
    public void Without_artwork_the_id_and_name_are_still_written_and_no_icon_is_sent()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)]
        };

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(available: false), Alias);

        Assert.Equal(1, result.Applied);
        Assert.Null(shell.Written[0].Identity.IconPath);
        Assert.Empty(shell.Icons);
    }

    [Fact]
    public void A_refused_write_counts_as_failed_and_sends_no_icon()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)],
            WriteOk = false
        };

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 1), result);
        Assert.Empty(shell.Icons);
    }

    [Fact]
    public void One_window_failing_does_not_stop_the_others()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Boom"), new ClaudeInstance(20, @"D:\p\Claude-Ok")],
            Windows = [Win(100, 10), Win(200, 20)]
        };

        var result = new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias);

        Assert.Equal(new TaskbarIdentityWatcher.Result(1, 1), result);
        Assert.Equal(200, Assert.Single(shell.Written).Handle);
    }

    [Fact]
    public void A_window_that_vanishes_mid_read_is_a_failure_not_a_crash()
    {
        var shell = new FakeShell
        {
            Running = [new ClaudeInstance(10, @"D:\p\Claude-Work")],
            Windows = [Win(100, 10)],
            ThrowOnRead = true
        };

        Assert.Equal(new TaskbarIdentityWatcher.Result(0, 1),
            new TaskbarIdentityWatcher().Tick(shell, new FakeLook(), new FakeIcons(), Alias));
    }
}

public class TaskbarIconStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ow-taskbar-" + Guid.NewGuid().ToString("N"));
    private readonly string _package;
    private readonly string _exe;
    private int _tints;

    public TaskbarIconStoreTests()
    {
        _package = Path.Combine(_root, "pkg");
        Directory.CreateDirectory(Path.Combine(_package, "app"));
        Directory.CreateDirectory(Path.Combine(_package, "assets"));
        _exe = Path.Combine(_package, "app", "claude.exe");
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    internal static byte[] Png(int size)
    {
        var png = new byte[33];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 0);
        png[18] = (byte)(size >> 8); png[19] = (byte)size; png[22] = (byte)(size >> 8); png[23] = (byte)size;
        return png;
    }

    private void Asset(int size) =>
        File.WriteAllBytes(Path.Combine(_package, "assets", $"Square44x44Logo.targetsize-{size}.png"), Png(size));

    // Stands in for the real tint (covered by IconTintTests against real Skia): copies the file.
    private void FakeTint(string from, string to, Color colour) { _tints++; File.Copy(from, to, true); }

    private TaskbarIconStore Store() => new(Path.Combine(_root, "icons"), FakeTint);

    [Fact]
    public void The_file_name_carries_the_colour_so_a_recolour_is_a_new_file()
    {
        Assert.Equal("Claude-Work-ff0000.ico", TaskbarIconStore.FileNameFor("Claude-Work", Color.FromRgb(255, 0, 0)));
        Assert.Equal("My_Profile-0000ff.ico", TaskbarIconStore.FileNameFor("My Profile", Color.FromRgb(0, 0, 255)));
    }

    [Fact]
    public void It_builds_one_ico_from_every_size_the_package_ships()
    {
        foreach (var size in new[] { 16, 32, 256 }) Asset(size);

        var path = Store().Ensure("Claude-Work", Colors.Red, _exe);

        Assert.NotNull(path);
        var bytes = File.ReadAllBytes(path!);
        Assert.Equal(3, BitConverter.ToUInt16(bytes, 4));       // three frames, the sizes that exist
        Assert.Equal(3, _tints);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(path)!));  // scratch removed
    }

    [Fact]
    public void A_second_ask_reuses_the_file()
    {
        Asset(32);
        var store = Store();

        var first = store.Ensure("Claude-Work", Colors.Red, _exe);
        var second = store.Ensure("Claude-Work", Colors.Red, _exe);

        Assert.Equal(first, second);
        Assert.Equal(1, _tints);
    }

    [Fact]
    public void No_executable_or_no_artwork_means_no_icon()
    {
        Assert.Null(Store().Ensure("Claude-Work", Colors.Red, null));
        Assert.Null(Store().Ensure("Claude-Work", Colors.Red, _exe));   // assets folder is empty
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "icons")));
    }
}

public class IcoWriterTests
{
    [Fact]
    public void It_lays_out_a_header_a_directory_entry_per_frame_and_the_frames()
    {
        var a = TaskbarIconStoreTests.Png(16);
        var b = TaskbarIconStoreTests.Png(256);

        var ico = IcoWriter.Build([a, b]);

        Assert.Equal(0, BitConverter.ToUInt16(ico, 0));
        Assert.Equal(1, BitConverter.ToUInt16(ico, 2));
        Assert.Equal(2, BitConverter.ToUInt16(ico, 4));
        Assert.Equal(16, ico[6]);                                  // 16 wide
        Assert.Equal(0, ico[6 + 16]);                              // 256 is written as 0
        Assert.Equal(a.Length, BitConverter.ToInt32(ico, 6 + 8));
        Assert.Equal(38, BitConverter.ToInt32(ico, 6 + 12));       // 6 + two 16-byte entries
        Assert.Equal(38 + a.Length, BitConverter.ToInt32(ico, 6 + 16 + 12));
        Assert.Equal(38 + a.Length + b.Length, ico.Length);
        Assert.Equal(a, ico[38..(38 + a.Length)]);
    }

    [Fact]
    public void It_reads_a_png_size_from_its_header_and_refuses_anything_else()
    {
        Assert.Equal((48, 48), IcoWriter.PngSize(TaskbarIconStoreTests.Png(48)));
        Assert.Throws<ArgumentException>(() => IcoWriter.PngSize(new byte[40]));
        Assert.Throws<ArgumentException>(() => IcoWriter.PngSize([1, 2, 3]));
    }
}

[Collection("Settings")]
public class ButtonRefreshRuleTests
{
    private static TaskbarIdentity Wants(string? icon) =>
        new(TaskbarIdentityRules.Aumid("Claude-Work"), "Claude (Work)", icon, "cmd");

    [Theory]
    [InlineData("Orbweaver.Claude.Claude-Work", @"C:\i\old.ico,0", true)]
    [InlineData("Orbweaver.Claude.Claude-Work", @"C:\i\new.ico,0", false)]
    [InlineData("Orbweaver.Claude.Claude-Work", @"C:\I\NEW.ICO,0", false)]
    [InlineData("Orbweaver.Claude.Claude-Work", null, false)]
    [InlineData("Orbweaver.Claude.Claude-Work", "", false)]
    [InlineData(null, @"C:\i\old.ico,0", false)]
    [InlineData("Claude_pzs8sxrjxfjjc!Claude", @"C:\i\old.ico,0", false)]
    public void A_button_is_rebuilt_only_for_our_id_with_a_different_icon_file(string? aumid, string? carried, bool expected) =>
        Assert.Equal(expected, TaskbarIdentityRules.NeedsButtonRefresh(aumid, carried, Wants(@"C:\i\new.ico")));

    [Fact]
    public void With_no_icon_wanted_nothing_is_rebuilt() =>
        Assert.False(TaskbarIdentityRules.NeedsButtonRefresh(
            "Orbweaver.Claude.Claude-Work", @"C:\i\old.ico,0", Wants(null)));
}

[Collection("Settings")]
public class SettingsProfileLookTests
{
    // The live-Settings path is OrbweaverSettings.For(folder) and then
    // ClaudeDesktopColors.For, both read on every Look. These pin that a change
    // made in the same process is visible to the very next Look, so a cache
    // added inside SettingsProfileLook would turn them red even though the
    // watcher's own cases (which change a fake look) would stay green.
    [Fact]
    public void A_name_changed_in_settings_shows_in_the_next_look_and_only_for_that_folder()
    {
        const string folder = "Claude-Cb601LookName";
        const string control = "Claude-Cb601LookNameControl";
        var look = new SettingsProfileLook();

        try
        {
            Assert.Equal("Cb601LookName", look.Look(folder).DisplayName);
            var controlBefore = look.Look(control);

            OrbweaverSettings.Update(folder, p => p.Name = "Renamed in settings");

            Assert.Equal("Renamed in settings", look.Look(folder).DisplayName);
            Assert.Equal(controlBefore, look.Look(control));
        }
        finally { OrbweaverSettings.Update(folder, p => p.Name = ""); }
    }

    [Fact]
    public void A_colour_changed_in_settings_shows_in_the_next_look_and_only_for_that_folder()
    {
        const string folder = "Claude-Cb601LookColour";
        const string control = "Claude-Cb601LookColourControl";
        var look = new SettingsProfileLook();

        try
        {
            var before = look.Look(folder).Colour;
            var controlBefore = look.Look(control);
            var other = before == ClaudeDesktopColors.ByName("purple") ? "red" : "purple";

            OrbweaverSettings.Update(folder, p => p.Color = other);

            Assert.Equal(ClaudeDesktopColors.ByName(other), look.Look(folder).Colour);
            Assert.NotEqual(before, look.Look(folder).Colour);
            Assert.Equal(controlBefore, look.Look(control));
        }
        finally { OrbweaverSettings.Update(folder, p => p.Color = null); }
    }

    [Theory]
    [InlineData("P1", null, "P1")]
    [InlineData("Claude-", null, "Claude-")]
    [InlineData("", null, "")]
    [InlineData("Claude-Work", null, "Work")]
    [InlineData("Claude-Work", "", "Work")]
    [InlineData("P1", "Chosen", "Chosen")]
    [InlineData("Claude-Work", "Chosen", "Chosen")]
    public void The_name_never_cuts_a_prefix_that_is_not_there(string folder, string? chosen, string expected) =>
        Assert.Equal(expected, SettingsProfileLook.NameFor(folder, chosen));

    [Theory]
    [InlineData("P1")]
    [InlineData("Claude-")]
    [InlineData("A")]
    public void The_real_look_source_answers_for_a_folder_that_is_not_named_Claude_dash(string folder)
    {
        var (name, colour) = new SettingsProfileLook().Look(folder);

        Assert.Equal(folder, name);
        Assert.Equal(ClaudeDesktopColors.For(folder, false), colour);
    }

    [Fact]
    public void An_unnamed_profile_is_named_for_its_folder_and_given_its_derived_colour()
    {
        var (name, colour) = new SettingsProfileLook().Look("Claude-Unlisted-CB601");

        Assert.Equal("Unlisted-CB601", name);
        Assert.Equal(ClaudeDesktopColors.For("Claude-Unlisted-CB601", false), colour);
    }
}
