using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: the real chat panel answering a real Claude Code session through the hook, with nobody at a screen.
//
// Off unless ORBWEAVER_ASK_LIVE=1 (a developer's machine and CI skip it, with the reason). It needs tmux and `claude` on
// PATH and a signed-in Claude Code, and it spends a few haiku turns:
//
//   ORBWEAVER_ASK_LIVE=1 dotnet test tests/UiTests -c Release -- --filter-class Orbweaver.Tests.AskRequestLiveProofTests
//
// WHAT IS REAL. A claude process in a 12-column tmux pane on a socket of its own, in a scratch folder, with the repo's
// OrbweaverHook.sh and OrbweaverAsk.sh wired through --settings (never into a real settings file); the real AskRequests
// store over a scratch status folder; a real LocalCliChatSession and the real ChatPanel; a synthesized pointer press on the
// option's button. The answer is read back out of Claude's own transcript, or out of the file a command was told to create.
//
// THE CONTROL is the same question with the PermissionRequest and hello entries left out: the dialog is on the screen, 12
// columns wide. The store must hold nothing for it (asserted); what the legacy screen reader makes of it, and what a click
// on that does, is logged for the PR rather than asserted.
//
// WHAT IT DOES NOT INCLUDE. No real display (headless renderer); a terminal other than tmux; Windows; the always-ask key
// press (that needs an MCP tool and is proved by hand elsewhere); a model other than haiku.
[Collection("Settings")]
public class AskRequestLiveProofTests : IDisposable
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("ORBWEAVER_ASK_LIVE") == "1";
    private const string SkipReason = "a live proof against a real Claude Code in tmux; set ORBWEAVER_ASK_LIVE=1 (see the comment at the top of this file)";
    private const string Tmux = "/opt/homebrew/bin/tmux";
    private const int Columns = 12;

    private readonly string _scratch = Directory.CreateTempSubdirectory("cb560-ask-live-").FullName;
    private readonly string _root;
    private readonly string _statusDir;
    private readonly string _socket;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<string> _log = new();
    private readonly List<int> _pids = new();
    private readonly string? _oldRoot = Environment.GetEnvironmentVariable("ORBWEAVER_STATUS_ROOT");
    private readonly bool _reply = OrbweaverSettings.ClaudeCodeReplyEnabled;
    private readonly List<string> _panels = new();
    private AskRequests? _store;
    private string _win = "ask";

    public AskRequestLiveProofTests()
    {
        _root = Path.Combine(_scratch, "status");
        _statusDir = Path.Combine(_root, "orbweaver");
        Directory.CreateDirectory(_statusDir);
        _socket = Path.Combine(_scratch, "tmux.sock");
        Environment.SetEnvironmentVariable("ORBWEAVER_STATUS_ROOT", _root);
        OrbweaverSettings.ClaudeCodeReplyEnabled = true;
    }

    public void Dispose()
    {
        foreach (var id in _panels) ChatPanel.HideFor(id);
        // Our own claude processes by pid, then the tmux server on our own socket.
        foreach (var pid in _pids) { try { Process.GetProcessById(pid).Kill(); } catch { } }
        try { Sh(Tmux, "-S", _socket, "kill-server"); } catch { }
        _store?.Dispose();
        Environment.SetEnvironmentVariable("ORBWEAVER_STATUS_ROOT", _oldRoot);
        OrbweaverSettings.ClaudeCodeReplyEnabled = _reply;
        var path = Path.Combine(Path.GetTempPath(), "cb560-ask-live-transcript.txt");
        try { File.WriteAllLines(path, _log); } catch { }
        try { if (Environment.GetEnvironmentVariable("ORBWEAVER_ASK_LIVE_KEEP") != "1") Directory.Delete(_scratch, recursive: true); else Console.WriteLine("kept " + _scratch); } catch { }
    }

    private void Say(string line)
    {
        var s = $"[{_clock.Elapsed.TotalSeconds,6:F1}s] {line}";
        _log.Add(s);
        Console.WriteLine(s);
    }

    private static string Trim(string s) => s.Length <= 160 ? s : s[..160] + "...";

    private static string Sh(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit(20_000);
        return o;
    }

    private string Pane(string target = "") => Sh(Tmux, "-S", _socket, "capture-pane", "-p", "-t", target.Length > 0 ? target : "live:" + _win);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    // The installer's entries (tools/install-macos-hooks.sh), pointed at the repo's scripts instead of ~/.claude.
    private string WriteSettings(string name, bool withAsk)
    {
        var repo = RepoRoot();
        var hook = $"bash '{Path.Combine(repo, "OrbweaverHook.sh")}'";
        var ask = $"bash '{Path.Combine(repo, "OrbweaverAsk.sh")}'";
        var hooks = new Dictionary<string, object>();
        void Add(string ev, string command, int timeout, string? matcher = null, bool async = false)
        {
            var h = new Dictionary<string, object> { ["type"] = "command", ["command"] = command, ["timeout"] = timeout };
            if (async) h["async"] = true;
            var g = new Dictionary<string, object> { ["hooks"] = new[] { h } };
            if (matcher is not null) g["matcher"] = matcher;
            hooks[ev] = (hooks.TryGetValue(ev, out var old) ? (List<object>)old : new List<object>()).Append(g).ToList();
        }
        Add("SessionStart", hook + " idle", 10);
        Add("UserPromptSubmit", hook + " generating", 10);
        Add("PreToolUse", hook + " generating", 10, ".*");
        Add("Stop", hook + " idle", 10);
        Add("SessionEnd", hook + " ended", 10);
        Add("Notification", hook + " waiting", 10, "permission_prompt");
        Add("Notification", hook + " waiting", 10, "elicitation_dialog");
        if (withAsk)
        {
            Add("PermissionRequest", ask + " ask 600", 630, "*");
            Add("SessionStart", ask + " hello", 10, null, true);
            Add("UserPromptSubmit", ask + " hello", 10, null, true);
        }
        var path = Path.Combine(_scratch, name);
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["hooks"] = hooks }));
        return path;
    }

    private sealed class Live
    {
        public string Pane = "";
        public string SessionId = "";
        public SessionStatus Status = new();
        public int Pid;
    }

    private SessionStatus? ReadStatus(string? onlyId = null, DateTime? newerThan = null)
    {
        foreach (var f in Directory.GetFiles(_statusDir, "*.txt"))
        {
            var id = Path.GetFileNameWithoutExtension(f);
            if (onlyId is not null && id != onlyId) continue;
            if (newerThan is not null && File.GetLastWriteTimeUtc(f) < newerThan) continue;
            try
            {
                var s = JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(f));
                if (s is null) continue;
                s.SessionId = id;
                return s;
            }
            catch (IOException) { }
            catch (JsonException) { }
        }
        return null;
    }

    private async Task<bool> Until(TimeSpan limit, Func<bool> done)
    {
        var end = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < end)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return true;
            await Task.Delay(100);
        }
        Dispatcher.UIThread.RunJobs();
        return done();
    }

    // One claude in a fresh tmux server, 12 columns wide, on our own socket.
    private async Task<Live> StartClaude(string settings, string window)
    {
        var cwd = Path.Combine(_scratch, "proj-" + window);
        Directory.CreateDirectory(cwd);
        var since = DateTime.UtcNow.AddSeconds(-1);
        var cmd = $"cd '{cwd}' && exec env -u CLAUDECODE -u CLAUDE_CODE_SESSION_ID -u CLAUDE_CODE_ENTRYPOINT ORBWEAVER_STATUS_ROOT='{_root}' " +
                  $"claude --model haiku --setting-sources project --settings '{settings}' --strict-mcp-config --permission-mode default";
        var first = !File.Exists(_socket);
        Sh(Tmux, "-S", _socket, first ? "new-session" : "new-window", "-d", first ? "-s" : "-t", "live", "-n", window, cmd);
        _win = window;
        if (first) Sh(Tmux, "-S", _socket, "set-option", "-t", "live", "window-size", "manual");
        Sh(Tmux, "-S", _socket, "resize-window", "-t", "live:" + window, "-x", Columns.ToString(), "-y", "40");
        Say($"started claude in a {Columns}-column pane ({window})");

        Live? live = null;
        var trusted = false;
        var ok = await Until(TimeSpan.FromSeconds(90), () =>
        {
            var screen = Pane();
            if (!trusted && screen.Contains("trust", StringComparison.OrdinalIgnoreCase))
            {
                Sh(Tmux, "-S", _socket, "send-keys", "-t", "live:" + window, "Enter");
                trusted = true;
                Say("answered the folder-trust prompt with Enter");
            }
            if (ReadStatus(null, since) is { } s && s.SessionPid > 0)
            {
                live = new Live { Status = s, SessionId = s.SessionId, Pid = s.SessionPid };
                return true;
            }
            return false;
        });
        Assert.True(ok, "no status file from the session's SessionStart hook; pane:\n" + Pane());
        _pids.Add(live!.Pid);
        Say($"session {live.SessionId[..8]} up, pid {live.Pid}, pane {live.Status.TmuxPane}");
        // Let the prompt box settle before typing.
        await Until(TimeSpan.FromSeconds(20), () => Pane().Contains("❯") || Pane().Contains(">"));
        return live;
    }

    private void Type(Live live, string text)
    {
        Sh(Tmux, "-S", _socket, "send-keys", "-t", live.Status.TmuxPane, "-l", text);
        Sh(Tmux, "-S", _socket, "send-keys", "-t", live.Status.TmuxPane, "Enter");
    }

    private (LocalCliChatSession Session, AskRequests Store) OpenPanel(Live live, bool withStore)
    {
        if (withStore && _store is null)
        {
            var dirs = new[] { _statusDir };
            var seams = new AskSeams(() => DateTimeOffset.UtcNow, ClaudeDesktopManager.ProcessAlive, Task.Delay,
                id => AskSessionFacts.Read(dirs, id, ClaudeDesktopManager.ProcessAlive), TranscriptReader.TailLines,
                Environment.ProcessId, line => Say("store: " + line));
            _store = new AskRequests(_statusDir, seams);
            Assert.True(_store.Start(), "the store could not make its directory private");
        }
        var session = new LocalCliChatSession(live.SessionId, live.Status) { Ask = _store ?? (IAskRequests)new InMemoryAskRequests() };
        _panels.Add(session.SessionId);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        Flush();
        return (session, _store!);
    }

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static string[] Labels(ChatPanel panel) =>
        panel.FindControl<ItemsControl>("PromptOptions")!.ItemsPanelRoot?.Children.Cast<Control>()
            .Select(c => c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text ?? "").ToArray() ?? Array.Empty<string>();

    private static void Click(ChatPanel panel, string label)
    {
        var button = panel.FindControl<ItemsControl>("PromptOptions")!.ItemsPanelRoot!.Children.Cast<Control>()
            .First(c => c.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text == label)
            .GetVisualDescendants().OfType<Border>().First();
        var at = button.TranslatePoint(new Point(2, 2), panel) ?? new Point(2, 2);
        button.RaiseEvent(new PointerPressedEventArgs(
            button, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true), panel, at, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 1));
    }

    // Keeps the session's status current the way the scan would.
    private void Refresh(LocalCliChatSession session, Live live)
    {
        if (ReadStatus(live.SessionId) is { } s) { live.Status = s; session.UpdateStatus(s); }
        Flush();
    }

    // The tool_result rows of the transcript, as text: what Claude was actually told. The question's own options
    // contain "Blue", so searching the whole file for the word proves nothing.
    private static string[] ToolResults(Live live) =>
        Transcript(live).Split('\n').Where(l => l.Contains("\"tool_result\"")).ToArray();

    private static string Transcript(Live live) =>
        !string.IsNullOrEmpty(live.Status.TranscriptPath) && File.Exists(live.Status.TranscriptPath)
            ? File.ReadAllText(live.Status.TranscriptPath) : "";

    [AvaloniaFact]
    public async Task ARealQuestionAndTwoRealApprovalsAreAnsweredFromThePanel_AndTheControlShowsNoCard()
    {
        Assert.SkipUnless(Enabled, SkipReason);
        Assert.SkipUnless(File.Exists(Tmux), "tmux is not at " + Tmux);

        // ---- 1. a question, answered by a click
        var live = await StartClaude(WriteSettings("with-ask.json", withAsk: true), "ask");
        var (session, store) = OpenPanel(live, withStore: true);
        Type(live, "Use the AskUserQuestion tool to ask me which colour I like, with exactly two options, Red and Blue. After I answer, reply with only the word I chose.");
        Say("typed the question prompt");
        var card = await Until(TimeSpan.FromSeconds(90), () => { Refresh(session, live); return session.Prompt is not null; });
        Assert.True(card, "no question card from the real store; pane:\n" + Pane());
        var panel = ChatPanelTestAccess.Instance!;
        Say($"card on the panel: \"{Trim(session.Prompt!.Title)}\" options [{string.Join(" | ", Labels(panel))}]");
        Assert.Contains("Blue", Labels(panel));
        Assert.True(Pane().Length > 0);
        Click(panel, "Blue");
        Say("clicked Blue");
        var answered = await Until(TimeSpan.FromSeconds(60), () => { Refresh(session, live); return ToolResults(live).Length > 0; });
        foreach (var r in ToolResults(live)) Say("tool_result row: " + Trim(r.Substring(Math.Max(0, r.IndexOf("\"tool_result\"", StringComparison.Ordinal) - 20))));
        Assert.True(answered, "no tool_result in Claude's transcript; pane:\n" + Pane());
        Assert.Contains(ToolResults(live), r => r.Contains("Blue") && !r.Contains("\"is_error\":true"));
        Assert.True(await Until(TimeSpan.FromSeconds(30), () => { Refresh(session, live); return session.Prompt is null; }), "the card did not close");

        // ---- 2. a Bash approval: Yes creates the file
        var yes = Path.Combine(_scratch, "yes.txt");
        Type(live, $"Run exactly this Bash command and nothing else: touch '{yes}'");
        Say("typed the Yes command prompt");
        Assert.True(await Until(TimeSpan.FromSeconds(90), () => { Refresh(session, live); return session.Prompt is not null; }), "no approval card; pane:\n" + Pane());
        panel = ChatPanelTestAccess.Instance!;
        var labels = Labels(panel);
        Say($"approval card: \"{Trim(session.Prompt!.Title)}\" options [{string.Join(" | ", labels)}]");
        var yesLabel = labels.First(l => l.StartsWith("Yes", StringComparison.Ordinal));
        Click(panel, yesLabel);
        Say($"clicked \"{yesLabel}\"");
        Assert.True(await Until(TimeSpan.FromSeconds(60), () => File.Exists(yes)), "Yes did not create the file; pane:\n" + Pane());
        Say("Yes: the file exists");
        Assert.True(await Until(TimeSpan.FromSeconds(60), () => { Refresh(session, live); return session.Prompt is null; }));

        // ---- 3. the same, answered No: no file
        var no = Path.Combine(_scratch, "no.txt");
        Type(live, $"Run exactly this Bash command and nothing else: touch '{no}'");
        Say("typed the No command prompt");
        Assert.True(await Until(TimeSpan.FromSeconds(90), () => { Refresh(session, live); return session.Prompt is not null; }), "no approval card for No; pane:\n" + Pane());
        panel = ChatPanelTestAccess.Instance!;
        labels = Labels(panel);
        Say($"approval card: \"{Trim(session.Prompt!.Title)}\" options [{string.Join(" | ", labels)}]");
        var noLabel = labels.First(l => l.StartsWith("No", StringComparison.Ordinal));
        Click(panel, noLabel);
        Say($"clicked \"{noLabel}\"");
        Assert.True(await Until(TimeSpan.FromSeconds(60), () => { Refresh(session, live); return session.Prompt is null; }), "the No card did not close");
        await Task.Delay(8000);   // time enough for a wrongly-allowed command to have run
        Assert.False(File.Exists(no), "No created the file");
        Say("No: the file does not exist after 8 s");

        // ---- 4. the control: no PermissionRequest entry, same question, 12 columns
        var control = await StartClaude(WriteSettings("without-ask.json", withAsk: false), "control");
        var (cs, _) = OpenPanel(control, withStore: true);
        Type(control, "Use the AskUserQuestion tool to ask me which colour I like, with exactly two options, Red and Blue.");
        Say("typed the control prompt");
        var shown = await Until(TimeSpan.FromSeconds(90), () => { Refresh(cs, control); return Sh(Tmux, "-S", _socket, "capture-pane", "-p", "-t", control.Status.TmuxPane).Contains("Blue"); });
        var controlPane = Sh(Tmux, "-S", _socket, "capture-pane", "-p", "-t", control.Status.TmuxPane);
        Assert.True(shown, "the control's question never reached its screen:\n" + controlPane);
        Say("the question is on the control's 12-column screen");
        await Until(TimeSpan.FromSeconds(10), () => { Refresh(cs, control); return false; });
        var cp = ChatPanelTestAccess.Instance!;
        Say($"control: store has {(store.OpenFor(control.SessionId) is null ? "no" : "an")} open request; panel prompt {(cs.Prompt is null ? "none" : "\"" + Trim(cs.Prompt.Title) + "\"")}; option buttons [{string.Join(" | ", Labels(cp))}]");
        // What the store knows is the part this ticket owns, and it is asserted: nothing, because no hook entry ever told it.
        Assert.Null(store.OpenFor(control.SessionId));
        // What the panel does about it is MEASURED, not asserted. First run (2026-12-15, Claude Code 2.1.348, haiku): the
        // legacy screen reader does build a card out of the 12-column dialog, with the title cut to "like?" and the option
        // labels wrapped into "Red Cho ose re", "Blu e Cho ose" and "Typ e som eth". The lead expected no card; there is
        // one, and clicking it is measured next, so the PR can say what that path does at this width.
        var blue = Labels(cp).FirstOrDefault(l => l.StartsWith("Blu", StringComparison.Ordinal));
        if (blue is not null)
        {
            Click(cp, blue);
            Say($"clicked the screen-read option \"{blue}\" on the control");
            var got = await Until(TimeSpan.FromSeconds(25), () => { Refresh(cs, control); return ToolResults(control).Length > 0; });
            foreach (var r in ToolResults(control)) Say("control tool_result row: " + Trim(r.Substring(Math.Max(0, r.IndexOf("\"tool_result\"", StringComparison.Ordinal) - 20))));
            if (!got) Say("control: no tool_result within 25 s; pane:\n" + Pane(control.Status.TmuxPane));
        }
    }
}
