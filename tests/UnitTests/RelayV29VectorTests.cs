using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-556 (frames-v29): a roster row may carry `warn`, a code (today only `tmux_unreachable`), after `host`. The vectors
/// are Orbweaver-Mobile's (contracts/frames-v29-vectors.json); the desktop has no generator for them. Every row the desktop
/// could write is rebuilt through the shipped RelayRoster.RosterJson and must match byte for byte; the rows a phone
/// must drop (an unknown or empty code) are rows this desktop never writes, so the test shows its own filter
/// (TmuxReach.Known) refuses the same strings. The words are the contract's, compared to TmuxReach.
/// </summary>
public class RelayV29VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v29-vectors.json"))).RootElement;

    private static string? Opt(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static IEnumerable<JsonElement> Cases => V.GetProperty("cases").EnumerateArray();

    private static RelaySession SessionOf(JsonElement row) => new(
        row.GetProperty("session_id").GetString()!, row.GetProperty("cli").GetString()!, row.GetProperty("title").GetString()!,
        row.GetProperty("cwd").GetString()!, row.GetProperty("state").GetString()!, Opt(row, "parent_session_id"), null,
        Host: Opt(row, "host"), Warn: Opt(row, "warn"))
    {
        Since = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("since").GetInt64()),
    };

    private static string RowBytes(RelaySession s) =>
        JsonDocument.Parse(RelayRoster.RosterJson(1, [s])).RootElement.GetProperty("sessions")[0].GetRawText();

    [Fact]
    public void The_vectors_are_version_29_with_the_five_cases_the_contract_names()
    {
        Assert.Equal(29, V.GetProperty("version").GetInt32());
        Assert.Equal(
            ["warn_tmux_unreachable_is_kept", "absent_is_the_old_row", "unknown_code_is_dropped", "empty_is_dropped",
             "warn_after_host_in_key_order"],
            Cases.Select(c => c.GetProperty("name").GetString()).ToArray());
    }

    [Fact]
    public void Every_row_the_desktop_can_write_is_written_byte_for_byte()
    {
        var written = 0;
        foreach (var c in Cases)
        {
            var row = c.GetProperty("row");
            if (c.GetProperty("phone_warn").ValueKind == JsonValueKind.Null && row.TryGetProperty("warn", out _)) continue;
            Assert.Equal(JsonSerializer.Serialize(row), RowBytes(SessionOf(row)));
            written++;
        }
        Assert.Equal(3, written);
    }

    [Fact]
    public void A_code_the_desktop_would_not_write_is_a_code_it_does_not_know_either()
    {
        foreach (var c in Cases)
        {
            var row = c.GetProperty("row");
            var phone = c.GetProperty("phone_warn");
            Assert.Equal(phone.ValueKind == JsonValueKind.Null ? null : phone.GetString(), TmuxReach.Known(Opt(row, "warn")));
        }
    }

    [Fact]
    public void Warn_is_part_of_the_shape_so_a_change_resends_the_roster_and_it_is_never_a_delta()
    {
        var bare = SessionOf(Cases.First(c => c.GetProperty("name").GetString() == "absent_is_the_old_row").GetProperty("row"));
        var warned = bare with { Warn = TmuxReach.Unreachable };

        Assert.False(bare.SameShape(warned));
        Assert.True(warned.SameShape(warned with { State = "generating" }));
        Assert.DoesNotContain("warn", Encoding.UTF8.GetString(
            RelayRoster.DeltaJson(2, new RelayDelta("claude:s1", "generating", null, null, false))));
    }

    [Fact]
    public void The_words_are_the_contracts_words()
    {
        Assert.Equal("Can't find tmux, so teammates won't start", TmuxReach.Headline);
        Assert.Equal(
            "This session started without tmux on its PATH. Start it again from a login shell, or turn on "
            + "\"Let SSH commands find tmux\" in Orbweaver's Settings on {machine} and start it again.",
            TmuxReach.FixTemplate.Replace("{on}", " on {machine}"));
        Assert.Equal(
            "This session started without tmux on its PATH. Start it again from a login shell, or turn on "
            + "\"Let SSH commands find tmux\" in Orbweaver's Settings and start it again.",
            TmuxReach.Fix(null));
    }

    private static (string, SessionStatus) Pane(string id, SessionSource source, bool missing, string pane) =>
        (id, new SessionStatus { Source = source, TmuxMissing = missing, TmuxPane = pane, Cwd = "/c", State = "idle" });

    [Fact]
    public void Project_sets_warn_only_on_a_claude_code_session_in_a_pane_that_cannot_find_tmux()
    {
        var rows = RelayRoster.Project([
            Pane("a", SessionSource.ClaudeCode, true, "%3"),
            Pane("b", SessionSource.ClaudeCode, false, "%3"),
            Pane("c", SessionSource.ClaudeCode, true, ""),
            Pane("d", SessionSource.Codex, true, "%3"),
        ]).ToDictionary(r => r.SessionId);

        Assert.Equal("tmux_unreachable", rows["a"].Warn);
        Assert.Null(rows["b"].Warn);
        Assert.Null(rows["c"].Warn);
        Assert.Null(rows["d"].Warn);
    }
}
