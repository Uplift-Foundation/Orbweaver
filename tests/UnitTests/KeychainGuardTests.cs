using System.Reflection;
using Orbweaver.TestSupport;
using Xunit;
using Xunit.Sdk;

namespace Orbweaver.UnitTests;

// CB-559: the guard that fails a test run which creates a temporary keychain on
// macOS. It is pinned here three ways: the matching rule on a scratch
// directory, the failure itself with a stand-in file (an empty file with a
// keychain's name registers with nothing, so no securityd, and it is in a
// scratch directory so no other test's guard can find it), and that the unit suite is wearing it at all.
public class KeychainGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb559-guard-" + Guid.NewGuid());

    private readonly KeychainWatch _watch;

    public KeychainGuardTests()
    {
        Directory.CreateDirectory(_dir);
        _watch = new KeychainWatch(_dir);
    }

    public void Dispose()
    {
        _watch.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private string Touch(string name, DateTime? created = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "");
        if (created is { } at) File.SetCreationTimeUtc(path, at);
        return path;
    }

    [Fact]
    public void A_keychain_made_since_the_start_is_found_once()
    {
        var since = DateTime.UtcNow.AddMinutes(-1);
        Touch("0f0e.keychain");
        Touch("1a1b.keychain-db");
        var seen = new HashSet<string>();

        Assert.Equal(["0f0e.keychain", "1a1b.keychain-db"], KeychainGuard.NewIn(_dir, since, seen).Order());
        Assert.Empty(KeychainGuard.NewIn(_dir, since, seen));   // already charged to a test
    }

    [Fact]
    public void An_older_keychain_and_unrelated_files_are_not_charged()
    {
        var since = DateTime.UtcNow.AddMinutes(-1);
        Touch("old.keychain", created: since.AddHours(-3));
        Touch("notes.txt");
        Touch("keychain-notes.md");

        Assert.Empty(KeychainGuard.NewIn(_dir, since, new HashSet<string>()));
    }

    // The control for the two above: the same directory with a keychain added
    // later does produce a finding, so an empty result is not the rule being
    // blind.
    [Fact]
    public void A_keychain_that_appears_after_a_clean_look_is_found()
    {
        var since = DateTime.UtcNow.AddMinutes(-1);
        var seen = new HashSet<string>();
        Assert.Empty(KeychainGuard.NewIn(_dir, since, seen));

        Touch("late.keychain");

        Assert.Equal(["late.keychain"], KeychainGuard.NewIn(_dir, since, seen));
    }

    // The attribute in a scratch directory standing for the temp one. On macOS a keychain-named file
    // fails the test it appeared during, and names the file; anywhere else
    // nothing in this suite can make one and the attribute stays quiet.
    [Fact]
    public void The_attribute_fails_the_test_a_keychain_appeared_in_on_macOS_only()
    {
        var after = typeof(KeychainGuardTests).GetMethod(nameof(A_keychain_made_since_the_start_is_found_once))!;
        var name = $"cb559-{Guid.NewGuid():N}.keychain-db";
        Touch(name);
        var attribute = new NoTemporaryKeychainsAttribute(_dir, new HashSet<string>(), _watch);

        if (OperatingSystem.IsMacOS())
        {
            var failure = Assert.Throws<InvalidOperationException>(() => attribute.After(after));
            Assert.Contains(name, failure.Message);
            Assert.Contains("TestCert", failure.Message);
            attribute.After(after);   // reported once, so the next test is not blamed
        }
        else
        {
            attribute.After(after);
        }
    }

    // The case the scan alone missed: a keychain made and deleted inside one
    // test (`using var cert = CreateSelfSigned(...)`), gone before After runs.
    // On macOS the watcher has its name; elsewhere nothing can make one.
    [Fact]
    public void A_keychain_made_and_deleted_inside_the_test_is_still_found()
    {
        var after = typeof(KeychainGuardTests).GetMethod(nameof(A_keychain_made_since_the_start_is_found_once))!;
        var name = $"cb559-{Guid.NewGuid():N}.keychain";
        var attribute = new NoTemporaryKeychainsAttribute(_dir, new HashSet<string>(), _watch);

        File.WriteAllText(Path.Combine(_dir, name), "");
        File.Delete(Path.Combine(_dir, name));

        if (OperatingSystem.IsMacOS())
        {
            var failure = Assert.Throws<InvalidOperationException>(() => attribute.After(after));
            Assert.Contains(name, failure.Message);
        }
        else
        {
            attribute.After(after);
        }
    }

    // The flush: a keychain created and deleted just before After runs is in
    // the drain on the first call, with no retry loop, because After waits for
    // a sentinel's own event first. The sentinel itself is never a finding, and
    // is gone afterwards.
    [Fact]
    public void After_flushes_the_watcher_so_a_just_deleted_keychain_is_found_on_the_first_call()
    {
        var after = typeof(KeychainGuardTests).GetMethod(nameof(A_keychain_made_since_the_start_is_found_once))!;
        var attribute = new NoTemporaryKeychainsAttribute(_dir, new HashSet<string>(), _watch);

        // Clean: the sentinel alone is not a keychain.
        attribute.After(after);
        Assert.Empty(Directory.GetFiles(_dir, KeychainWatch.SentinelPrefix + "*"));

        var name = $"cb559-{Guid.NewGuid():N}.keychain";
        File.WriteAllText(Path.Combine(_dir, name), "");
        File.Delete(Path.Combine(_dir, name));

        if (OperatingSystem.IsMacOS())
        {
            var failure = Assert.Throws<InvalidOperationException>(() => attribute.After(after));
            Assert.Contains(name, failure.Message);
        }
        else
        {
            attribute.After(after);
        }

        Assert.Empty(Directory.GetFiles(_dir, KeychainWatch.SentinelPrefix + "*"));
    }

    [Fact]
    public void This_assembly_is_wearing_the_guard() =>
        Assert.NotNull(typeof(KeychainGuardTests).Assembly.GetCustomAttribute<NoTemporaryKeychainsAttribute>());
}
