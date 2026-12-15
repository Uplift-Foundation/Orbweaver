using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-560: a second machine answering a real Claude Code session through the hook, with nobody at a screen.
//
// Off unless ORBWEAVER_ASK_LIVE=1 (same variable as the panel proof in tests/UiTests/AskRequestLiveProofTests.cs). Needs
// tmux and `claude` on PATH and a signed-in Claude Code; it spends a few haiku turns:
//
//   ORBWEAVER_ASK_LIVE=1 dotnet test tests/IntegrationTests -- --filter "FullyQualifiedName~MirrorRoundTripTests.ARealClaudeSession"
//
// WHAT IS REAL: a claude (haiku) in a 12-column tmux pane on a socket of its own, in a scratch folder, with the repo's hook
// and answer-helper entries passed through --settings; the real AskRequests store over a scratch status folder; the real
// RemoteMirrorServer and RemoteMirrorClient and the wire protocol between them (PROMPT / ANSWER frames). The answer is read back
// out of Claude's own transcript, or out of the file a command was told to create.
//
// WHAT IS NOT: the transport. The Harness joins client and server with in-process send delegates, as every test in this
// class does, so there is no socket and no relay, and this is not a second machine, it is the second machine's code path.
// The identities are the harness's scratch "acct"; no second copy of the app is started and no Keychain is touched.
public partial class MirrorRoundTripTests
{
    private const string LiveTmux = "/opt/homebrew/bin/tmux";

    private sealed class LiveClaude : IDisposable
    {
        public readonly string Scratch = Directory.CreateTempSubdirectory("cb560-mirror-live-").FullName;
        public string Root => Path.Combine(Scratch, "status");
        public string StatusDir => Path.Combine(Root, "orbweaver");
        public string Socket => Path.Combine(Scratch, "tmux.sock");
        public readonly List<string> Log = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly string? _oldRoot = Environment.GetEnvironmentVariable("ORBWEAVER_STATUS_ROOT");
        public SessionStatus Status = new();
        public int Pid;

        public LiveClaude()
        {
            Directory.CreateDirectory(StatusDir);
            Environment.SetEnvironmentVariable("ORBWEAVER_STATUS_ROOT", Root);
        }

        public void Say(string line)
        {
            var s = $"[{_clock.Elapsed.TotalSeconds,6:F1}s] {line}";
            Log.Add(s);
            Console.WriteLine(s);
        }

        public string Sh(params string[] args)
        {
            var psi = new ProcessStartInfo(LiveTmux) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-S"); psi.ArgumentList.Add(Socket);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(20_000);
            return o;
        }

        public string Screen() => Sh("capture-pane", "-p", "-t", "live");

        public void Type(string text)
        {
            Sh("send-keys", "-t", "live", "-l", text);
            Sh("send-keys", "-t", "live", "Enter");
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OrbweaverAsk.sh"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }

        public async Task StartAsync()
        {
            var repo = RepoRoot();
            var hook = $"bash '{Path.Combine(repo, "OrbweaverHook.sh")}'";
            var ask = $"bash '{Path.Combine(repo, "OrbweaverAsk.sh")}'";
            var hooks = new Dictionary<string, List<object>>();
            void Add(string ev, string command, int timeout, string? matcher = null, bool async = false)
            {
                var h = new Dictionary<string, object> { ["type"] = "command", ["command"] = command, ["timeout"] = timeout };
                if (async) h["async"] = true;
                var g = new Dictionary<string, object> { ["hooks"] = new[] { h } };
                if (matcher is not null) g["matcher"] = matcher;
                if (!hooks.TryGetValue(ev, out var list)) hooks[ev] = list = new();
                list.Add(g);
            }
            Add("SessionStart", hook + " idle", 10);
            Add("UserPromptSubmit", hook + " generating", 10);
            Add("PreToolUse", hook + " generating", 10, ".*");
            Add("Stop", hook + " idle", 10);
            Add("SessionEnd", hook + " ended", 10);
            Add("Notification", hook + " waiting", 10, "permission_prompt");
            Add("Notification", hook + " waiting", 10, "elicitation_dialog");
            Add("PermissionRequest", ask + " ask 600", 630, "*");
            Add("SessionStart", ask + " hello", 10, null, true);
            Add("UserPromptSubmit", ask + " hello", 10, null, true);
            var settings = Path.Combine(Scratch, "settings.json");
            File.WriteAllText(settings, JsonSerializer.Serialize(new { hooks }));

            var cwd = Path.Combine(Scratch, "proj");
            Directory.CreateDirectory(cwd);
            var since = DateTime.UtcNow.AddSeconds(-1);
            var cmd = $"cd '{cwd}' && exec env -u CLAUDECODE -u CLAUDE_CODE_SESSION_ID -u CLAUDE_CODE_ENTRYPOINT ORBWEAVER_STATUS_ROOT='{Root}' " +
                      $"claude --model haiku --setting-sources project --settings '{settings}' --strict-mcp-config --permission-mode default";
            Sh("new-session", "-d", "-s", "live", "-x", "12", "-y", "40", cmd);
            Say("started claude in a 12-column pane");

            var trusted = false;
            var end = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < end)
            {
                if (!trusted && Screen().Contains("trust", StringComparison.OrdinalIgnoreCase))
                {
                    Sh("send-keys", "-t", "live", "Enter");
                    trusted = true;
                    Say("answered the folder-trust prompt");
                }
                foreach (var f in Directory.GetFiles(StatusDir, "*.txt"))
                {
                    if (File.GetLastWriteTimeUtc(f) < since) continue;
                    try
                    {
                        var s = JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(f));
                        if (s is { SessionPid: > 0 }) { s.SessionId = Path.GetFileNameWithoutExtension(f); Status = s; Pid = s.SessionPid; }
                    }
                    catch (IOException) { }
                    catch (JsonException) { }
                }
                if (Pid > 0) break;
                await Task.Delay(100);
            }
            Assert.True(Pid > 0, "no status file from SessionStart; screen:\n" + Screen());
            Say($"session {Status.SessionId[..8]} up, pid {Pid}");
            for (var i = 0; i < 200 && !Screen().Contains("❯") && !Screen().Contains('>'); i++) await Task.Delay(100);
        }

        public void Refresh()
        {
            var f = Path.Combine(StatusDir, Status.SessionId + ".txt");
            try
            {
                if (JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(f)) is { } s) { s.SessionId = Status.SessionId; Status = s; }
            }
            catch (IOException) { }
            catch (JsonException) { }
        }

        // What Claude was actually told: the question's own options contain "Blue", so the whole file proves nothing.
        public string[] ToolResults()
        {
            Refresh();
            var path = Status.TranscriptPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Array.Empty<string>();
            return File.ReadAllText(path).Split('\n').Where(l => l.Contains("\"tool_result\"")).ToArray();
        }

        public void Dispose()
        {
            if (Pid > 0) { try { Process.GetProcessById(Pid).Kill(); } catch { } }
            try { Sh("kill-server"); } catch { }
            Environment.SetEnvironmentVariable("ORBWEAVER_STATUS_ROOT", _oldRoot);
            try { File.WriteAllLines(Path.Combine(Path.GetTempPath(), "cb560-mirror-live-transcript.txt"), Log); } catch { }
            if (Environment.GetEnvironmentVariable("ORBWEAVER_ASK_LIVE_KEEP") != "1") { try { Directory.Delete(Scratch, recursive: true); } catch { } }
        }
    }

    private static async Task<bool> LiveUntil(int seconds, Func<Task<bool>> done)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (await done()) return true;
            await Task.Delay(150);
        }
        return await done();
    }

    [AskLiveFact]
    public async Task ARealClaudeSessionIsAnsweredFromThePeerSide_QuestionApprovalYesAndApprovalNo()
    {
        using var live = new LiveClaude();
        await live.StartAsync();

        var dirs = new[] { live.StatusDir };
        var seams = new AskSeams(() => DateTimeOffset.UtcNow, ClaudeDesktopManager.ProcessAlive, Task.Delay,
            id => AskSessionFacts.Read(dirs, id, ClaudeDesktopManager.ProcessAlive), TranscriptReader.TailLines,
            Environment.ProcessId, line => live.Say("store: " + line));
        using var store = new AskRequests(live.StatusDir, seams);
        Assert.True(store.Start(), "the store could not make its directory private");

        var harness = new Harness(_dir);
        var answerLog = new List<string>();
        harness.Server.AnswerLog = (_, detail) => answerLog.Add(detail);
        harness.Server.Ask = store;
        harness.AddSession("live", live.Status.TranscriptPath ?? "", s =>
        {
            s.SessionId = live.Status.SessionId; s.State = "waiting"; s.SessionPid = live.Pid;
            s.TmuxSocket = live.Status.TmuxSocket; s.TmuxPane = live.Status.TmuxPane; s.Cwd = live.Status.Cwd;
        });
        await harness.HandshakeAsync("live");

        async Task<MirrorProtocol.WirePrompt?> WaitForPrompt(string what)
        {
            MirrorProtocol.WirePrompt? got = null;
            var ok = await LiveUntil(90, async () => { var (p, _) = await harness.Client.FetchPromptAsync("live"); got = p; return p is not null; });
            Assert.True(ok, $"the peer never got {what}; screen:\n" + live.Screen());
            live.Say($"peer fetched: \"{got!.Title.Replace('\n', ' ')[..Math.Min(60, got.Title.Replace('\n', ' ').Length)]}\" options [{string.Join(" | ", got.Options.Select(o => o.Label))}]");
            return got;
        }

        // 1. a question, answered from the client side
        live.Type("Use the AskUserQuestion tool to ask me which colour I like, with exactly two options, Red and Blue. After I answer, reply with only the word I chose.");
        live.Say("typed the question prompt");
        var q = (await WaitForPrompt("the question"))!;
        var blue = q.Options.First(o => o.Label == "Blue");
        Assert.Null(await harness.Client.AnswerPromptAsync("live", blue.Key, q.Fingerprint));
        live.Say("peer answered Blue");
        Assert.True(await LiveUntil(60, () => Task.FromResult(live.ToolResults().Length > 0)), "no tool_result; screen:\n" + live.Screen());
        foreach (var r in live.ToolResults()) live.Say("tool_result row: " + r[Math.Max(0, r.IndexOf("\"tool_result\"", StringComparison.Ordinal) - 20)..][..Math.Min(150, r.Length - Math.Max(0, r.IndexOf("\"tool_result\"", StringComparison.Ordinal) - 20))]);
        Assert.Contains(live.ToolResults(), r => r.Contains("answered") && r.Contains("Blue"));
        Assert.True(await LiveUntil(30, async () => (await harness.Client.FetchPromptAsync("live")).Prompt is null), "the question stayed offered");

        // 2. a Bash approval, answered Yes
        var yes = Path.Combine(live.Scratch, "yes.txt");
        live.Type($"Run exactly this Bash command and nothing else: touch '{yes}'");
        live.Say("typed the Yes command prompt");
        var a1 = (await WaitForPrompt("the approval"))!;
        Assert.Null(await harness.Client.AnswerPromptAsync("live", a1.Options.First(o => o.Label.StartsWith("Yes", StringComparison.Ordinal)).Key, a1.Fingerprint));
        live.Say("peer answered Yes");
        Assert.True(await LiveUntil(60, () => Task.FromResult(File.Exists(yes))), "Yes did not create the file; screen:\n" + live.Screen());
        live.Say("Yes: the file exists");
        Assert.True(await LiveUntil(60, async () => (await harness.Client.FetchPromptAsync("live")).Prompt is null));

        // 3. the same, answered No
        var no = Path.Combine(live.Scratch, "no.txt");
        live.Type($"Run exactly this Bash command and nothing else: touch '{no}'");
        live.Say("typed the No command prompt");
        var a2 = (await WaitForPrompt("the second approval"))!;
        Assert.Null(await harness.Client.AnswerPromptAsync("live", a2.Options.First(o => o.Label == "No").Key, a2.Fingerprint));
        live.Say("peer answered No");
        Assert.True(await LiveUntil(60, async () => (await harness.Client.FetchPromptAsync("live")).Prompt is null));
        await Task.Delay(8000);
        Assert.False(File.Exists(no), "No created the file");
        live.Say("No: the file does not exist after 8 s");
        Assert.Empty(harness.Pressed);
        Assert.Empty(harness.Literal);
        live.Say($"answer log: {string.Join(" / ", answerLog.Where(l => l.Contains("-> ")))}");
    }
}

public sealed class AskLiveFactAttribute : FactAttribute
{
    public AskLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ORBWEAVER_ASK_LIVE") != "1")
            Skip = "a live proof against a real Claude Code in tmux; set ORBWEAVER_ASK_LIVE=1 (see the comment at the top of MirrorRoundTripTests.AskLive.cs)";
        else if (!File.Exists("/opt/homebrew/bin/tmux"))
            Skip = "tmux is not at /opt/homebrew/bin/tmux";
    }
}
