using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using static Orbweaver.RelayCrypto;

namespace Orbweaver.Tests;

/// <summary>
/// CB-363 (frames-v24) over a real socket against RelayStub, on a real disk: a paired phone fetches a file a chat
/// linked to, batch by batch, holding every window to the phone's own checks (PhoneFileTransfer, the stand-in phone's
/// code), and the desk's refusals on a real tree — traversal, a link out of a root, a system folder, an executable,
/// a FIFO, a sparse file one byte over the cap, a file rewritten between batches, and on Windows an 8.3 short name.
/// Every refusal runs on the pairing and session that just served the control. The relay, the sealing, the handler,
/// the policy, BrowseFileSystem and PeerFileSource are the shipped code.
///
/// The tree lives under the user's profile rather than the temp dir, for BrowseAdversarialTests' reason: on macOS the
/// temp dir is under /private/var, a system folder, so a tree there is refused for the right reason and tests nothing.
/// </summary>
public class RelayFileTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb-relay-file-" + Guid.NewGuid());
    private readonly string _root = Path.Combine(
        OperatingSystem.IsWindows() ? Path.GetTempPath() : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "cb363-relay-" + Guid.NewGuid().ToString("N"));
    private RelayStub _stub = null!;
    private RelayClient? _client;
    private RelayIdentity _identity = null!;
    private Phone _phone = null!;
    private ulong _counter;
    private int _refs;

    private string Home => Path.Combine(_root, "home");
    private string Project => Path.Combine(Home, "proj");
    private string Outside => Path.Combine(_root, "outside");
    private string Denied => Path.Combine(Project, "denied");

    private sealed class MemoryStore : IRelaySecretStore
    {
        private readonly Dictionary<string, byte[]> _items = new();
        public string? Protect(string name, byte[] secret) { lock (_items) _items[name] = secret; return "mem:" + name; }
        public byte[]? Unprotect(string reference) { lock (_items) return _items.TryGetValue(reference[4..], out var v) ? v : null; }
        public void Forget(string reference) { }
    }

    private sealed record Phone(string Id, KeyPair IdKey, KeyPair KaKey);

    public Task InitializeAsync()
    {
        _stub = new RelayStub();
        foreach (var d in new[] { Project, Outside, Denied }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "outside everything");
        File.WriteAllText(Path.Combine(Denied, "x.txt"), "in a system folder");
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "notes");
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try { if (_client is not null) await RelayClientTests.StopBounded(_client); }
        finally { _client?.Dispose(); await _stub.DisposeAsync(); }
        try { Directory.Delete(_dir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task StartAsync()
    {
        var fs = new BrowseFileSystem(Home, deniedExact: [], deniedTrees: [Denied]);
        var remoteSeams = RelayClient.DefaultRemoteSeams(() => DateTimeOffset.UtcNow) with
        {
            Browse = new RelayRemote.BrowseSeams(fs, () => new BrowseSettings([], false), TimeSpan.FromSeconds(8)),
        };
        _identity = new RelayIdentity(_dir, new MemoryStore());
        _identity.Keys();
        _phone = new Phone("ph_00000000000000f1", GenerateKeyPair(), GenerateKeyPair());
        _identity.AddPhone(_phone.Id, "Test iPhone", _phone.IdKey.Public, _phone.KaKey.Public);
        _stub.LinkPhone(_phone.Id);
        var options = new RelayClient.Options(_stub.Base, "mac", "9.9.9", "Test Mac")
        {
            PingInterval = TimeSpan.FromMinutes(5), Silence = TimeSpan.FromMinutes(5),
            MinBackoff = TimeSpan.FromMilliseconds(20), MaxBackoff = TimeSpan.FromMilliseconds(100),
        };
        _client = new RelayClient(_identity, options, new WebSocketRelayTransport(), remoteSeams: remoteSeams);
        _client.Start();
        await _stub.NextT("hello");
        var until = DateTime.UtcNow.AddSeconds(10);
        while (_client.State != RelayClient.Status.Connected) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }
        await _stub.Send(JsonSerializer.Serialize(new { t = "presence", device_id = _phone.Id, online = true, last_seen = 1 }));
        until = DateTime.UtcNow.AddSeconds(10);
        while (!_client.IsOnline(_phone.Id)) { if (DateTime.UtcNow > until) throw new TimeoutException(); await Task.Delay(20); }

        _client.OnScanned([new RelaySession("s1", "claude", "proj", Project, "idle", null, null)]);
        await _client.OnStatuses([("s1", new SessionStatus { Cwd = Project })]);
    }

    private JsonElement Open(JsonElement envelope)
    {
        var ct = envelope.GetProperty("ct").GetString()!;
        var desktopId = envelope.GetProperty("from").GetString()!;
        var basis = SessionBase(SharedSecret(_phone.KaKey, _identity.Keys().Agreement.Public), desktopId, _phone.Id);
        var plain = RelayCrypto.Open(EpochKey(basis, PeekNonce(ct)!.Value.Epoch), ct, Aad(desktopId, _phone.Id, envelope.GetProperty("class").GetString()!), DesktopToPhone);
        Assert.NotNull(plain);
        return JsonDocument.Parse(Encoding.UTF8.GetString(plain!)).RootElement.Clone();
    }

    private Task SendAction(string id, string plaintext)
    {
        var desktopId = _stub.DeviceId;
        var basis = SessionBase(SharedSecret(_phone.KaKey, _identity.Keys().Agreement.Public), desktopId, _phone.Id);
        var ct = Seal(EpochKey(basis, 0), Nonce(PhoneToDesktop, 0, _counter++), Encoding.UTF8.GetBytes(plaintext), Aad(_phone.Id, desktopId, "action"));
        return _stub.Send(JsonSerializer.Serialize(new { v = 2, id, from = _phone.Id, to = desktopId, ts = 0, @class = "action", push = "none", ck = "", ct }));
    }

    // The stand-in phone's loop: ask, hold each window to the phone's checks, ask for the next batch with the stamp.
    private async Task<(PhoneFileTransfer Transfer, PhoneFileTransfer.Step Step)> Fetch(string path, string? stamp = null, Action<int>? betweenBatches = null)
    {
        var transfer = new PhoneFileTransfer("s1", path, 0, stamp);
        var step = PhoneFileTransfer.Step.BatchDone;
        while (step == PhoneFileTransfer.Step.BatchDone)
        {
            if (transfer.Batches > 0) betweenBatches?.Invoke(transfer.Batches);
            // The phone's bucket is real here (burst 8, one per 250 ms), and these tests ask more than eight times.
            await Task.Delay(BrowseLimits.RateIntervalMs);
            var id = "01HZFILE" + Interlocked.Increment(ref _refs).ToString("D6");
            await SendAction(id, transfer.NextRequest());
            transfer.Sent(id);
            do
            {
                var env = await _stub.Next(e => e.TryGetProperty("v", out _) && Open(e).TryGetProperty("ref", out var r) && r.GetString() == id, 15);
                step = transfer.Accept(Open(env));
            } while (step == PhoneFileTransfer.Step.Continue);
        }
        return (transfer, step);
    }

    private async Task<string?> CodeOf(string path)
    {
        var (t, step) = await Fetch(path);
        Assert.Equal(PhoneFileTransfer.Step.Refused, step);
        return t.Code;
    }

    [Fact]
    public async Task A_pdf_spanning_several_batches_arrives_byte_identical_and_a_held_copy_is_file_same()
    {
        await StartAsync();
        var bytes = RandomNumberGenerator.GetBytes(700_000);
        var pdf = Path.Combine(Project, "proof.pdf");
        File.WriteAllBytes(pdf, bytes);

        var (t, step) = await Fetch(pdf);
        Assert.Equal(PhoneFileTransfer.Step.Complete, step);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), t.Sha256);
        Assert.Equal(3, t.Batches);

        var (same, sameStep) = await Fetch(pdf, t.Stamp);
        Assert.Equal(PhoneFileTransfer.Step.Same, sameStep);
        Assert.Equal(0, same.Windows);

        var (notes, notesStep) = await Fetch(Path.Combine(Project, "notes.txt"));
        Assert.Equal(PhoneFileTransfer.Step.Complete, notesStep);
        Assert.Equal("notes"u8.ToArray(), notes.Bytes);
    }

    [Fact]
    public async Task Everything_outside_the_roots_and_everything_not_a_document_is_refused_on_the_pairing_that_serves_the_control()
    {
        await StartAsync();
        var control = Path.Combine(Project, "notes.txt");
        Assert.Equal(PhoneFileTransfer.Step.Complete, (await Fetch(control)).Step);

        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(Path.Combine(Outside, "secret.txt")));
        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(Project + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + ".."
            + Path.DirectorySeparatorChar + "outside" + Path.DirectorySeparatorChar + "secret.txt"));
        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(Path.Combine(Denied, "x.txt")));
        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(Path.Combine(Outside, "missing.pdf")));
        Assert.Equal(FileFrames.NotFound, await CodeOf(Path.Combine(Project, "missing.pdf")));
        Assert.Equal(FileFrames.NotFound, await CodeOf(Project));

        File.WriteAllText(Path.Combine(Project, "proof.command"), "echo hi");
        File.WriteAllText(Path.Combine(Project, "proof.bat"), "echo hi");
        Assert.Equal(FileFrames.NotOpenable, await CodeOf(Path.Combine(Project, "proof.command")));
        Assert.Equal(FileFrames.NotOpenable, await CodeOf(Path.Combine(Project, "proof.bat")));

        // One byte over the cap, sparse so the test writes nothing; refused by stat before a byte is read.
        var big = Path.Combine(Project, "big.pdf");
        using (var f = new FileStream(big, FileMode.Create)) f.SetLength(FileFrames.MaxBytes + 1);
        Assert.Equal(FileFrames.TooLarge, await CodeOf(big));

        Assert.Equal(PhoneFileTransfer.Step.Complete, (await Fetch(control)).Step);
    }

    [UnixFact]
    public async Task A_link_out_of_the_root_an_executable_pdf_and_a_fifo_are_refused_and_a_link_inside_is_served()
    {
        await StartAsync();
        var outLink = Path.Combine(Project, "out.txt");
        var inLink = Path.Combine(Project, "in.txt");
        File.CreateSymbolicLink(outLink, Path.Combine(Outside, "secret.txt"));
        File.CreateSymbolicLink(inLink, Path.Combine(Project, "notes.txt"));
        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(outLink));
        Assert.Equal("notes"u8.ToArray(), (await Fetch(inLink)).Transfer.Bytes);

        var exec = Path.Combine(Project, "exec.pdf");
        File.WriteAllText(exec, "%PDF");
        Assert.Equal(PhoneFileTransfer.Step.Complete, (await Fetch(exec)).Step);
        File.SetUnixFileMode(exec, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var (t, step) = await Fetch(exec);
        Assert.Equal((PhoneFileTransfer.Step.Refused, FileFrames.NotOpenable, FileFrames.ExecutableWhy), (step, t.Code, t.Why));

        var fifo = Path.Combine(Project, "pipe.txt");
        Assert.Equal(0, mkfifo(fifo, 0x1A4));
        Assert.Equal(FileFrames.NotFound, await CodeOf(fifo));
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(string path, uint mode);

    [Fact]
    public async Task A_file_rewritten_between_batches_is_changed_and_a_fresh_fetch_gets_the_new_version()
    {
        await StartAsync();
        var pdf = Path.Combine(Project, "moving.pdf");
        File.WriteAllBytes(pdf, new byte[700_000]);

        var (t, step) = await Fetch(pdf, betweenBatches: _ =>
        {
            File.WriteAllBytes(pdf, new byte[700_001]);
            File.SetLastWriteTimeUtc(pdf, DateTime.UtcNow.AddMinutes(1));
        });
        Assert.Equal((PhoneFileTransfer.Step.Refused, FileFrames.Changed), (step, t.Code));

        var (again, againStep) = await Fetch(pdf);
        Assert.Equal(PhoneFileTransfer.Step.Complete, againStep);
        Assert.Equal(700_001, again.Received);
    }

    [WindowsFact]
    public async Task A_short_name_is_judged_as_the_long_name_it_stands_for()
    {
        await StartAsync();
        var outsideLong = Path.Combine(Outside, "a-long-outside-name.txt");
        var insideLong = Path.Combine(Project, "a-long-inside-name.txt");
        File.WriteAllText(outsideLong, "o");
        File.WriteAllText(insideLong, "i");
        var outsideShort = ShortName(outsideLong);
        var insideShort = ShortName(insideLong);
        Assert.NotNull(outsideShort);   // short names disabled on the volume fails loudly rather than passing for the wrong reason
        Assert.NotEqual(outsideLong, outsideShort);

        Assert.Equal(RelayReplies.ForbiddenPath, await CodeOf(outsideShort!));
        Assert.Equal("i"u8.ToArray(), (await Fetch(insideShort!)).Transfer.Bytes);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint len);

    private static string? ShortName(string p)
    {
        var sb = new StringBuilder(260);
        return GetShortPathName(p, sb, 260) == 0 ? null : sb.ToString();
    }
}
