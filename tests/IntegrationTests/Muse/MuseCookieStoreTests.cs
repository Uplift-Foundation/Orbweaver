using Xunit;

namespace Orbweaver.Tests.Muse;

public sealed class MuseCookieStoreTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private const string Secret = "synthetic-hatch-sess-value-not-real";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "muse-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string FilePath => Path.Combine(_dir, "muse-signin.json");
    private MuseCookieStore Store(IMuseSecretWrap? wrap = null) => new(_dir, wrap ?? new MusePlainWrap(), () => Now);
    private static MuseSignIn SignIn(DateTime? exp = null, string value = Secret) => new(value, exp, "paste", Now);

    private sealed class FakeWrap(string kind, Func<string, string?> wrap, Func<string, string?> unwrap) : IMuseSecretWrap
    {
        public string Kind => kind;
        public string? Wrap(string plain) => wrap(plain);
        public string? Unwrap(string wrapped) => unwrap(wrapped);
    }

    [Fact]
    public void NothingStored_LoadsNull() => Assert.Null(Store().Load());

    [Fact]
    public void RoundTrip_KeepsEveryField_AndAFreshStoreReadsIt()
    {
        var exp = Now.AddDays(30);
        Assert.Equal(MuseSaveOutcome.Saved, Store().Save(new MuseSignIn(Secret, exp, "cookies file", Now)));
        var s = Store().Load()!;
        Assert.Equal(Secret, s.HatchSess);
        Assert.Equal(exp, s.ExpiresUtc);
        Assert.Equal("cookies file", s.Source);
        Assert.Equal(Now, s.ImportedUtc);
    }

    [Fact]
    public void SessionCookie_NullExpiryRoundTrips()
    {
        Store().Save(SignIn(null));
        Assert.Null(Store().Load()!.ExpiresUtc);
    }

    [Fact]
    public void File_IsOwnerOnly_OnUnix()
    {
        if (OperatingSystem.IsWindows()) return;
        Store().Save(SignIn());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public void ReplacingAWiderFile_DoesNotKeepItsMode()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "old");
        File.SetUnixFileMode(FilePath, (UnixFileMode)0b110_110_110);
        Store().Save(SignIn());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public void Save_RefusesEmptyAndExpired_AndLeavesTheStoredOneAlone()
    {
        Store().Save(SignIn(Now.AddDays(5)));
        Assert.Equal(MuseSaveOutcome.RefusedEmpty, Store().Save(SignIn(value: "  ")));
        Assert.Equal(MuseSaveOutcome.RefusedExpired, Store().Save(SignIn(Now)));
        Assert.Equal(MuseSaveOutcome.RefusedExpired, Store().Save(SignIn(Now.AddSeconds(-1))));
        Assert.Equal(Secret, Store().Load()!.HatchSess);
    }

    [Fact]
    public void Save_ReplacesAnEarlierSignIn()
    {
        Store().Save(SignIn(value: "first"));
        Store().Save(SignIn(value: "second"));
        Assert.Equal("second", Store().Load()!.HatchSess);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Clear_RemovesIt_AndIsHarmlessWhenNothingIsThere()
    {
        Store().Clear();
        Store().Save(SignIn());
        Store().Clear();
        Assert.Null(Store().Load());
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void Clear_SwallowsAnUndeletableFile()
    {
        // A directory where the file should be: File.Delete throws UnauthorizedAccess or IO.
        Directory.CreateDirectory(FilePath);
        Store().Clear();
        Assert.True(Directory.Exists(FilePath));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"Version\":2,\"Wrap\":\"plain\",\"Value\":\"x\",\"Source\":\"s\"}")]
    [InlineData("{\"Version\":1,\"Wrap\":\"plain\",\"Value\":\"\",\"Source\":\"s\"}")]
    public void CorruptOrUnusableFile_LoadsNull(string text)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, text);
        Assert.Null(Store().Load());
    }

    [Fact]
    public void FileWrittenUnderAnotherWrap_LoadsNull()
    {
        Store(new FakeWrap("dpapi", p => "blob:" + p, w => w[5..])).Save(SignIn());
        Assert.Null(Store().Load());
        Assert.Equal(Secret, Store(new FakeWrap("dpapi", p => "blob:" + p, w => w[5..])).Load()!.HatchSess);
    }

    [Fact]
    public void WrapThatCannotUnwrap_LoadsNull()
    {
        Store(new FakeWrap("plain", p => p, w => null)).Save(SignIn());
        Assert.Null(Store(new FakeWrap("plain", p => p, w => null)).Load());
    }

    [Fact]
    public void WrapThatCannotWrap_SavesNothing()
    {
        Assert.Equal(MuseSaveOutcome.RefusedEmpty, Store(new FakeWrap("plain", p => null, w => w)).Save(SignIn()));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public void UnreadableFile_LoadsNull()
    {
        if (OperatingSystem.IsWindows()) return;
        Store().Save(SignIn());
        File.SetUnixFileMode(FilePath, UnixFileMode.None);
        try { Assert.Null(Store().Load()); }
        finally { File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void WrapIsApplied_SoTheValueIsNotInTheFileInClear()
    {
        Store(new FakeWrap("x", p => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(p)), w => null)).Save(SignIn());
        Assert.DoesNotContain(Secret, File.ReadAllText(FilePath));
    }

    [Fact]
    public void PlainWrap_Roundtrips()
    {
        var w = new MusePlainWrap();
        Assert.Equal("plain", w.Kind);
        Assert.Equal("v", w.Unwrap(w.Wrap("v")!));
    }

    [Fact]
    public void Dpapi_RoundTrips_AndTheFileHoldsNoClearValue_OnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var wrap = new MuseDpapiWrap();
        Assert.Equal("dpapi", wrap.Kind);
        var store = Store(wrap);
        Assert.Equal(MuseSaveOutcome.Saved, store.Save(SignIn()));
        Assert.DoesNotContain(Secret, File.ReadAllText(FilePath));
        Assert.Equal(Secret, store.Load()!.HatchSess);
        Assert.Null(wrap.Unwrap("not base64 !!"));
        Assert.Null(wrap.Unwrap(Convert.ToBase64String(new byte[] { 1, 2, 3 })));
        // A blob protected under other entropy must not unwrap: only this purpose can read it.
        var foreign = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(Secret), "someone-else"u8.ToArray(), System.Security.Cryptography.DataProtectionScope.CurrentUser));
        Assert.Null(wrap.Unwrap(foreign));
        Assert.NotNull(wrap.Wrap(Secret));
    }

    [Fact]
    public void Save_IntoADirectoryThatCannotBeWritten_IsRefusedNotThrown()
    {
        // The settings "directory" is a file, so the write fails with an IOException on every OS.
        var blocker = Path.Combine(Path.GetTempPath(), "muse-block-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "x");
        try
        {
            var store = new MuseCookieStore(blocker, new MusePlainWrap(), () => Now);
            Assert.Equal(MuseSaveOutcome.RefusedUnwritable, store.Save(SignIn()));
        }
        finally { File.Delete(blocker); }
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("new\nline")]
    public void Save_RefusesAValueThatCouldNotBeSentInAHeader(string value) =>
        Assert.Equal(MuseSaveOutcome.RefusedEmpty, Store().Save(SignIn(value: value)));

    [Fact]
    public void HasSignIn_FalseWhenNothingStored_TrueAfterSave_FalseAfterClear()
    {
        var store = Store();
        Assert.False(store.HasSignIn());
        store.Save(SignIn());
        Assert.True(store.HasSignIn());
        store.Clear();
        Assert.False(store.HasSignIn());
    }

    [Fact]
    public void HasSignIn_DoesNotUnwrapTheSecret()
    {
        Store().Save(SignIn());
        var unwraps = 0;
        var counting = new FakeWrap("plain", p => p, w => { unwraps++; return w; });
        Assert.True(Store(counting).HasSignIn());
        Assert.Equal(0, unwraps);
    }

    [Fact]
    public void HasSignIn_FalseForAFileWrittenUnderAnotherWrap_ACorruptFile_AndAnEmptyValue()
    {
        Store().Save(SignIn());
        Assert.False(Store(new FakeWrap("other", p => p, w => w)).HasSignIn());
        File.WriteAllText(FilePath, "{not json");
        Assert.False(Store().HasSignIn());
        File.WriteAllText(FilePath, "{\"Version\":1,\"Wrap\":\"plain\",\"Value\":\"\"}");
        Assert.False(Store().HasSignIn());
    }

    [Fact]
    public void HasSignIn_FalseWhenTheFileCannotBeRead()
    {
        // A directory where the file should be: reading it throws, and the answer is "no", not a crash.
        Directory.CreateDirectory(FilePath);
        Assert.False(Store().HasSignIn());
    }

    [Fact]
    public void Peek_ReturnsExpiryImportAndSource_NeverTheValue_AndDoesNotUnwrap()
    {
        var exp = Now.AddDays(30);
        Store().Save(new MuseSignIn(Secret, exp, "email code", Now));
        var unwraps = 0;
        var counting = new FakeWrap("plain", p => p, w => { unwraps++; return w; });
        var info = Store(counting).Peek()!;
        Assert.Equal(new MuseSignInInfo(exp, Now, "email code"), info);
        Assert.DoesNotContain(Secret, info.ToString());
        Assert.Equal(0, unwraps);
    }

    [Fact]
    public void Peek_NullWhenNothingStoredOrUnreadableOrFromAnotherWrap()
    {
        Assert.Null(Store().Peek());
        Store().Save(SignIn());
        Assert.Null(Store(new FakeWrap("other", p => p, w => w)).Peek());
        File.WriteAllText(FilePath, "{not json");
        Assert.Null(Store().Peek());
        File.Delete(FilePath);
        Directory.CreateDirectory(FilePath);
        Assert.Null(Store().Peek());
    }
}
