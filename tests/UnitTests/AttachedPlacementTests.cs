using Xunit;
using static Orbweaver.AttachedPlacement;

namespace Orbweaver.Tests;

// CB-514: a launch goes into an attached client's tmux server only when that server can
// reach the login keychain. Probe result in, placement out.
public class AttachedPlacementTests
{
    [Fact]
    public void The_probe_runs_in_the_server_and_reads_the_keychain_settings_only()
    {
        Assert.Equal("run-shell", ProbeArgs()[0]);
        Assert.Contains("show-keychain-info", ProbeScript);
        Assert.DoesNotContain("find-generic-password", ProbeScript);   // never an item, never a secret
        Assert.DoesNotContain("-w", ProbeScript.Split(' '));
        Assert.Contains("probe-rc=$?", ProbeScript);
    }

    [Theory]
    [InlineData(true, "probe-rc=0\n", true)]
    [InlineData(true, "probe-rc=0", true)]
    [InlineData(true, "noise\nprobe-rc=0\n", true)]
    [InlineData(true, "probe-rc=36\n", false)]     // the ssh-started server, measured
    [InlineData(true, "probe-rc=1\n", false)]
    [InlineData(true, "probe-rc=00\n", false)]     // only the exact marker is a yes
    [InlineData(true, "", false)]                  // no marker
    [InlineData(true, "probe-rc=\n", false)]
    [InlineData(true, null, false)]
    [InlineData(false, "probe-rc=0\n", false)]     // tmux failed or timed out: a hung probe is a no
    [InlineData(false, null, false)]
    public void Only_a_clear_yes_is_reachable(bool ran, string? stdout, bool reachable) =>
        Assert.Equal(reachable ? Keychain.Reachable : Keychain.Unreachable, Read(ran, stdout));

    [Fact]
    public void With_no_client_attached_the_probe_never_runs_and_the_desks_server_is_used()
    {
        var calls = 0;
        Assert.Equal(Route.Detached, Decide(onMac: true, clientAttached: false, () => { calls++; return Keychain.Reachable; }));
        Assert.Equal(Route.Detached, Decide(onMac: false, clientAttached: false, () => { calls++; return Keychain.Reachable; }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Off_a_mac_the_attached_path_is_used_as_before_and_the_probe_never_runs()
    {
        var calls = 0;
        Assert.Equal(Route.Attached, Decide(onMac: false, clientAttached: true, () => { calls++; return Keychain.Unreachable; }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void On_a_mac_with_a_client_attached_the_probe_decides_and_runs_once()
    {
        var calls = 0;
        Assert.Equal(Route.Attached, Decide(true, true, () => { calls++; return Keychain.Reachable; }));
        Assert.Equal(1, calls);
        Assert.Equal(Route.Detached, Decide(true, true, () => { calls++; return Keychain.Unreachable; }));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void The_probe_is_bounded_so_a_hung_one_cannot_hold_the_launch()
    {
        Assert.InRange(ProbeTimeoutMs, 500, 5000);
    }

    [Fact]
    public void An_existing_desk_server_is_reused_only_on_a_clear_yes_and_off_a_mac_without_asking()
    {
        var calls = 0;
        Assert.True(CanReuse(true, () => { calls++; return Keychain.Reachable; }));
        Assert.False(CanReuse(true, () => { calls++; return Keychain.Unreachable; }));
        Assert.Equal(2, calls);
        Assert.True(CanReuse(false, () => { calls++; return Keychain.Unreachable; }));
        Assert.Equal(2, calls);   // not asked off a Mac
    }

    [Fact]
    public void The_desk_probe_is_the_same_script_aimed_at_the_desks_socket_and_the_refusal_says_what_to_run()
    {
        Assert.Equal(["-L", "orbweaver", .. ProbeArgs()], DeskProbeArgs());
        Assert.Contains("tmux -L orbweaver kill-server", StaleDeskServerWhy);
        Assert.DoesNotContain("probe-rc", StaleDeskServerWhy);
    }
}
