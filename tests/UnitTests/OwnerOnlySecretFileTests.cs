using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-423: every file that holds a secret is written through OwnerOnlyFile, so on
// Windows it has an explicit owner-only ACL with inheritance off, and a wider
// file already on disk does not hand its ACL to the rewrite. Each test writes one
// file through the real code path that owns it and reads the permissions back:
// the ACL on Windows, mode 0600 elsewhere.
[Collection("Settings")]
public sealed class OwnerOnlySecretFileTests : IDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb423-" + Guid.NewGuid().ToString("N"));

    public OwnerOnlySecretFileTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _dir);
        OpenClawIdentity.ResetForTests();
        PeerIdentity.ForgetForTests();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", _previous);
        OpenClawIdentity.ResetForTests();
        PeerIdentity.ForgetForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void OpenClawIdentityFile() =>
        WriteOverWiderFile(Path.Combine(_dir, "openclaw-identity.json"), () => OpenClawIdentity.Current());

    [Fact]
    public void OpenClawDeviceTokensFile() =>
        WriteOverWiderFile(Path.Combine(_dir, "openclaw-devices.json"), () => OpenClawIdentity.SetTokenFor("host-a", "tok"));

    [Fact]
    public void PeerIdentityFile() =>
        WriteOverWiderFile(Path.Combine(_dir, "peer-identity.json"), () => PeerIdentity.Remember(new PeerIdentity.Peer("ab", "m")));

    [Fact]
    public void RelayIdentityFile() =>
        WriteOverWiderFile(Path.Combine(_dir, RelayIdentity.FileName),
            () => new RelayIdentity(_dir, PlainSecretStore.Instance).Keys());

    [Fact]
    public void ClaudeCredentialCacheFile()
    {
        var source = new KeychainCredentialSource("cb423-service");
        var path = Path.Combine(_dir, "credential-cache", "cb423-service.json");
        WriteOverWiderFile(path, () => source.WriteDiskCache("stamp", "{}"));
    }

    // CB-521: the Muse sign-in file, written by the real store (DPAPI-wrapped on Windows).
    private MuseCookieStore MuseStore() => new(_dir,
        OperatingSystem.IsWindows() ? new MuseDpapiWrap() : new MusePlainWrap(),
        () => new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));

    private static MuseSignIn MuseSignInValue() =>
        new("synthetic-value-not-real", null, "paste", new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));

    [Fact]
    public void MuseSignInFile_OverAWiderFile() =>
        WriteOverWiderFile(Path.Combine(_dir, "muse-signin.json"), () =>
            Assert.Equal(MuseSaveOutcome.Saved, MuseStore().Save(MuseSignInValue())));

    [Fact]
    public void MuseSignInFile_WrittenFresh_IsOwnerOnlyFromTheFirstWrite()
    {
        var path = Path.Combine(_dir, "muse-signin.json");
        Assert.Equal(MuseSaveOutcome.Saved, MuseStore().Save(MuseSignInValue()));
        AssertOwnerOnly(path);
        Assert.Equal("synthetic-value-not-real", MuseStore().Load()!.HatchSess);
    }

    [Fact]
    public void TheWriterKeepsTheContentAndLeavesNoTempFile()
    {
        var path = Path.Combine(_dir, "sub", "f.json");
        OwnerOnlyFile.WriteAllText(path, "{\"a\":1}");
        OwnerOnlyFile.WriteAllText(path, "{\"a\":2}");
        Assert.Equal("{\"a\":2}", File.ReadAllText(path));
        Assert.Equal(new[] { "f.json" }, Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName).ToArray());
        AssertOwnerOnly(path);
    }

    // CB-423 round 1: files written before the fix keep the folder's wide ACL
    // until something rewrites them. The launch step brings each one to
    // owner-only without touching its content.
    [Fact]
    public void LaunchTightensExistingSecretFiles_KeepingTheirContent()
    {
        var paths = SecretFiles.Paths(_dir).ToList();
        Assert.Contains(Path.Combine(_dir, "openclaw-identity.json"), paths);
        Assert.Contains(Path.Combine(_dir, "openclaw-devices.json"), paths);
        Assert.Contains(Path.Combine(_dir, "peer-identity.json"), paths);
        Assert.Contains(Path.Combine(_dir, RelayIdentity.FileName), paths);
        Assert.Contains(Path.Combine(_dir, "paperclip-credentials.json"), paths);
        Assert.Contains(Path.Combine(_dir, "muse-signin.json"), paths);

        var cache = Path.Combine(_dir, "credential-cache", "svc.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "cache-body");
        var existing = paths.Where(p => !p.EndsWith("muse-signin.json")).Append(cache).ToList();
        foreach (var p in existing)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "body-of-" + Path.GetFileName(p));
            Widen(p);
        }

        SecretFiles.TightenExisting(_dir); // muse-signin.json is missing: must not throw

        foreach (var p in existing)
        {
            Assert.Equal("body-of-" + Path.GetFileName(p), File.ReadAllText(p).Replace("cache-body", "body-of-svc.json"));
            if (OperatingSystem.IsWindows()) AssertOwnerOnly(p);
        }
        Assert.False(File.Exists(Path.Combine(_dir, "muse-signin.json")));
    }

    // The Claude Desktop config.json holds a profile's login cache; the rewrite
    // goes through a temp file and a rename, so neither may be wider than owner-only.
    [Fact]
    public void ClaudeDesktopConfigRewrite_IsNotWiderThanOwnerOnly()
    {
        var profile = Path.Combine(_dir, "claude-profile");
        Directory.CreateDirectory(profile);
        var path = Path.Combine(profile, "config.json");
        File.WriteAllText(path, "{\"oauth:tokenCache\":\"x\"}");
        Widen(path);

        Assert.Null(ClaudeDesktopManager.WriteThemeMode(profile, "dark"));

        Assert.Contains("oauth:tokenCache", File.ReadAllText(path));
        Assert.Contains("dark", File.ReadAllText(path));
        AssertOwnerOnly(path);
    }

    private static void WriteOverWiderFile(string path, Action write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        Widen(path);

        write();

        Assert.True(File.Exists(path));
        AssertOwnerOnly(path);
    }

    private static void Widen(string path)
    {
        if (OperatingSystem.IsWindows()) WidenWindows(path);
        else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WidenWindows(string path)
    {
        var wide = new FileInfo(path).GetAccessControl();
        wide.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(wide);
    }

    private static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows()) AssertOwnerOnlyWindows(path);
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertOwnerOnlyWindows(string path)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected, "inheritance must be off");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var only = Assert.Single(rules);
        Assert.Equal(me, only.IdentityReference);
        Assert.Equal(AccessControlType.Allow, only.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, only.FileSystemRights);
        Assert.False(only.IsInherited);
    }
}
