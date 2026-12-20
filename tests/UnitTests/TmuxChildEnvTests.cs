using System.Diagnostics;
using Xunit;

namespace Orbweaver.Tests;

// CB-514: the per-flow environment the real-tmux tests hand to the tmux the app starts.
public class TmuxChildEnvTests
{
    [Fact]
    public void With_no_scope_open_nothing_changes()
    {
        var psi = new ProcessStartInfo("x");
        psi.Environment["KEEP"] = "1";
        var before = psi.Environment.Count;
        TmuxChildEnv.Apply(psi);
        Assert.Equal(before, psi.Environment.Count);
        Assert.Equal("1", psi.Environment["KEEP"]);
    }

    [Fact]
    public void A_scope_sets_and_removes_for_its_flow_and_restores_on_dispose()
    {
        var psi = new ProcessStartInfo("x");
        psi.Environment["TMUX"] = "inherited";
        psi.Environment["TMUX_TMPDIR"] = "real";
        using (TmuxChildEnv.Use(new Dictionary<string, string?> { ["TMUX_TMPDIR"] = "/scratch", ["TMUX"] = null }))
        {
            TmuxChildEnv.Apply(psi);
            Assert.Equal("/scratch", psi.Environment["TMUX_TMPDIR"]);
            Assert.False(psi.Environment.ContainsKey("TMUX"));
        }

        var after = new ProcessStartInfo("x");
        after.Environment["TMUX_TMPDIR"] = "real";
        TmuxChildEnv.Apply(after);
        Assert.Equal("real", after.Environment["TMUX_TMPDIR"]);
    }

    [Fact]
    public async Task A_scope_does_not_leak_to_a_flow_that_did_not_open_it_and_does_reach_its_own_awaits()
    {
        var mine = new ProcessStartInfo("x");
        using (TmuxChildEnv.Use(new Dictionary<string, string?> { ["SCOPED"] = "yes" }))
        {
            await Task.Run(() => TmuxChildEnv.Apply(mine));   // its own Task.Run sees it
            // a flow started without the scope's execution context (what another test class's
            // thread is) does not see it
            var other = new ProcessStartInfo("x");
            Task detached;
            using (ExecutionContext.SuppressFlow())
                detached = Task.Run(() => TmuxChildEnv.Apply(other));
            await detached;
            Assert.False(other.Environment.ContainsKey("SCOPED"));
        }
        Assert.Equal("yes", mine.Environment["SCOPED"]);
    }

    [Fact]
    public void Scopes_nest_and_each_restores_the_one_outside_it()
    {
        using var outer = TmuxChildEnv.Use(new Dictionary<string, string?> { ["LEVEL"] = "outer" });
        using (TmuxChildEnv.Use(new Dictionary<string, string?> { ["LEVEL"] = "inner" }))
        {
            var inner = new ProcessStartInfo("x");
            TmuxChildEnv.Apply(inner);
            Assert.Equal("inner", inner.Environment["LEVEL"]);
        }
        var back = new ProcessStartInfo("x");
        TmuxChildEnv.Apply(back);
        Assert.Equal("outer", back.Environment["LEVEL"]);
    }
}
