using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// Covers the JSON shape of SessionStatus (SessionManager.cs ~11-145) against
// the exact literal OrbweaverHook.sh writes. Per this repo's fixture rule
// (CLAUDE.md, Testing section), a fixture should come from real output, not
// memory. There's no live hook run to capture here, so instead the fixture
// is derived from the hook script's own printf — the line that writes $FILE:
//
//   printf '{"state":"%s","cli":"%s","entrypoint":"%s","host_session_id":"%s","cwd":"%s","title":"%s","color":"%s",
//   "term_program":"%s","term_id":"%s","tty":"%s","tmux_socket":"%s",
//   "tmux_pane":"%s","tmux_bin":"%s","tmux_missing":%s,"session_pid":%s,"transcript_path":"%s"}'
//
// (OrbweaverHook.sh, near the end). That field list and order is the real,
// load-bearing contract — just as authoritative as a captured file, since it
// is literally what every macOS hook write produces.
public class SessionStatusJsonTests
{
    // Mirrors the printf's field order and quoting exactly. session_pid is
    // the one unquoted field, because the shell script substitutes a bare
    // number there.
    private const string HookProducedJson =
        "{\"state\":\"generating\",\"cli\":\"codex\",\"entrypoint\":\"\",\"host_session_id\":\"\",\"cwd\":\"/Users/user/project\"," +
        "\"title\":\"Fix the login bug\",\"color\":\"green\"," +
        "\"term_program\":\"vscode\",\"term_id\":\"term-1\",\"tty\":\"/dev/ttys002\"," +
        "\"tmux_socket\":\"default\",\"tmux_pane\":\"%3\",\"tmux_bin\":\"/opt/homebrew/bin/tmux\",\"tmux_missing\":false," +
        "\"session_pid\":12345,\"transcript_path\":\"/Users/user/.codex/sessions/2026/08/21/rollout.jsonl\"}";

    // CB-556: the hook's own answer to "can this session find tmux", with an
    // empty bin beside a pane (which on its own already means "the app's guess").
    [Fact]
    public void TmuxMissing_ParsesTrue_AndAnOlderFileWithoutTheKeyReadsFalse()
    {
        var missing = JsonSerializer.Deserialize<SessionStatus>(
            "{\"tmux_pane\":\"%3\",\"tmux_bin\":\"\",\"tmux_missing\":true}")!;
        var older = JsonSerializer.Deserialize<SessionStatus>("{\"tmux_pane\":\"%3\",\"tmux_bin\":\"\"}")!;

        Assert.True(missing.TmuxMissing);
        Assert.False(older.TmuxMissing);
        Assert.False(JsonSerializer.Deserialize<SessionStatus>(HookProducedJson)!.TmuxMissing);
    }

    [Fact]
    public void Deserialize_MapsEveryHookWrittenFieldOntoItsProperty()
    {
        var status = JsonSerializer.Deserialize<SessionStatus>(HookProducedJson);

        Assert.NotNull(status);
        Assert.Equal("generating", status!.State);
        Assert.Equal("codex", status.Cli);
        Assert.Equal("", status.Entrypoint);
        Assert.Equal("/Users/user/project", status.Cwd);
        Assert.Equal("Fix the login bug", status.Title);
        Assert.Equal("green", status.Color);
        Assert.Equal("vscode", status.TermProgram);
        Assert.Equal("term-1", status.TermId);
        Assert.Equal("/dev/ttys002", status.Tty);
        Assert.Equal("default", status.TmuxSocket);
        Assert.Equal("%3", status.TmuxPane);
        Assert.Equal("/opt/homebrew/bin/tmux", status.TmuxBin);
        Assert.Equal(12345, status.SessionPid);
        Assert.Equal("/Users/user/.codex/sessions/2026/08/21/rollout.jsonl", status.TranscriptPath);

        // Cli deserializes ("cli" is [JsonPropertyName], not [JsonIgnore]) but
        // Source does not derive itself — SourceOf is a separate step every
        // caller must remember to run. Deserializing alone leaves Source at
        // its default, even for a file that plainly says "codex".
        Assert.Equal(SessionSource.ClaudeCode, status.Source);

        // Never written by the hook, and [JsonIgnore] besides — these stay at
        // their defaults regardless of what's in the file.
        Assert.Equal("", status.Lead);
        Assert.Equal("", status.Agent);
        Assert.Equal(SessionKind.Unknown, status.Kind);
        Assert.False(status.IsRoom);
        // term_pid is Windows-hook-only and absent from this macOS-shaped
        // fixture; missing keys leave the property at its default.
        Assert.Equal(0, status.TermPid);
    }

    [Fact]
    public void Serialize_OmitsLeadAndAgentButKeepsCli()
    {
        var status = new SessionStatus
        {
            State = "idle",
            Cli = "codex",
            Lead = "lead-session-id",
            Agent = "MenuUX"
        };

        var json = JsonSerializer.Serialize(status);

        // [JsonIgnore] on Lead/Agent/Source/Kind/IsRoom means a round trip
        // through ResetSessionToIdle (read a status file, flip the state,
        // write the object back) can never leak an app-derived field into a
        // hook-owned file.
        Assert.DoesNotContain("\"Lead\"", json);
        Assert.DoesNotContain("lead-session-id", json);
        Assert.DoesNotContain("\"Agent\"", json);
        Assert.DoesNotContain("MenuUX", json);

        // Cli is the hook's own field and is not ignored.
        Assert.Contains("\"cli\":\"codex\"", json);
    }

    [Fact]
    public void Deserialize_ToleratesAnUnknownExtraKeyWithoutThrowing()
    {
        // Independent of OrbweaverSettings' own _unknownKeys mechanism —
        // this is System.Text.Json's default tolerance for a future hook
        // writing a key this build has never heard of.
        const string withExtraKey =
            "{\"state\":\"idle\",\"cli\":\"codex\",\"cwd\":\"/tmp\",\"a_future_field\":\"surprise\"}";

        var status = JsonSerializer.Deserialize<SessionStatus>(withExtraKey);

        Assert.NotNull(status);
        Assert.Equal("idle", status!.State);
        Assert.Equal("codex", status.Cli);
    }

    // CB-265 -----------------------------------------------------------------

    // A status file from a hook older than the "entrypoint" key has none; that
    // must read as "" and as not Desktop-hosted, not throw or guess.
    [Fact]
    public void Deserialize_LegacyFileWithoutEntrypoint_ReadsAsEmptyAndNotDesktop()
    {
        const string legacy = "{\"state\":\"idle\",\"cli\":\"claude\",\"cwd\":\"/tmp\"}";

        var status = JsonSerializer.Deserialize<SessionStatus>(legacy);

        Assert.NotNull(status);
        Assert.Equal("", status!.Entrypoint);
        Assert.False(status.IsDesktopHosted);
    }

    [Fact]
    public void Serialize_KeepsEntrypointSoAResetRoundTripCannotEraseIt()
    {
        var json = JsonSerializer.Serialize(new SessionStatus { State = "idle", Entrypoint = "claude-desktop" });

        Assert.Contains("\"entrypoint\":\"claude-desktop\"", json);
        Assert.True(JsonSerializer.Deserialize<SessionStatus>(json)!.IsDesktopHosted);
        // IsDesktopHosted is derived and [JsonIgnore]: never written to a hook-owned file.
        Assert.DoesNotContain("IsDesktopHosted", json);
    }

    // CB-266 -----------------------------------------------------------------

    // Invented id; a real one names a real chat.
    private const string HostId = "local_00000000-aaaa-bbbb-cccc-000000000030";

    [Fact]
    public void Deserialize_ReadsHostSessionIdAndALegacyFileReadsEmpty()
    {
        var status = JsonSerializer.Deserialize<SessionStatus>(
            "{\"state\":\"idle\",\"cli\":\"claude\",\"entrypoint\":\"claude-desktop\",\"host_session_id\":\""
            + HostId + "\",\"cwd\":\"/tmp\"}");
        var legacy = JsonSerializer.Deserialize<SessionStatus>("{\"state\":\"idle\",\"cwd\":\"/tmp\"}");

        Assert.Equal(HostId, status!.HostSessionId);
        Assert.Equal("", legacy!.HostSessionId);
    }

    // Hook-owned, so it is serialized (a reset round trip must not erase it);
    // the bridge is app-derived, so it must never reach a hook-owned file.
    [Fact]
    public void Serialize_KeepsHostSessionIdButNeverTheBridge()
    {
        var json = JsonSerializer.Serialize(new SessionStatus
        {
            State = "idle",
            Entrypoint = "claude-desktop",
            HostSessionId = HostId,
            BridgeSessionId = "session_01InventedBridgeEEEE",
        });

        Assert.Contains("\"host_session_id\":\"" + HostId + "\"", json);
        Assert.DoesNotContain("session_01InventedBridgeEEEE", json);
        Assert.DoesNotContain("BridgeSessionId", json);
        Assert.DoesNotContain("IsBridgedDesktop", json);
        Assert.Equal("", JsonSerializer.Deserialize<SessionStatus>(json)!.BridgeSessionId);
    }

    [Theory]
    [InlineData("claude-desktop", SessionSource.ClaudeCode, "session_01X", true)]
    [InlineData("claude-desktop", SessionSource.ClaudeCode, "", false)]
    [InlineData("cli", SessionSource.ClaudeCode, "session_01X", false)]
    [InlineData("claude-desktop", SessionSource.Codex, "session_01X", false)]
    [InlineData("", SessionSource.ClaudeCode, "", false)]
    public void IsBridgedDesktop_NeedsADesktopChatAndABridgeId(
        string entrypoint, SessionSource source, string bridge, bool expected)
    {
        var status = new SessionStatus { Entrypoint = entrypoint, Source = source, BridgeSessionId = bridge };

        Assert.Equal(expected, status.IsBridgedDesktop);
    }

    [Theory]
    [InlineData("claude-desktop", SessionSource.ClaudeCode, true)]
    [InlineData("Claude-Desktop", SessionSource.ClaudeCode, true)]
    [InlineData("CLAUDE-DESKTOP", SessionSource.ClaudeCode, true)]
    [InlineData("claude-desktop", SessionSource.Codex, false)]
    [InlineData("claude-desktop", SessionSource.Grok, false)]
    [InlineData("cli", SessionSource.ClaudeCode, false)]
    [InlineData("sdk-cli", SessionSource.ClaudeCode, false)]
    [InlineData("", SessionSource.ClaudeCode, false)]
    public void IsDesktopHosted_NeedsClaudeCodeAndTheDesktopEntrypoint(
        string entrypoint, SessionSource source, bool expected)
    {
        var status = new SessionStatus { Entrypoint = entrypoint, Source = source };

        Assert.Equal(expected, status.IsDesktopHosted);
    }
}
