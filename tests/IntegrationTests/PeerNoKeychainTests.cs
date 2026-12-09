using System.Security.Cryptography.X509Certificates;
using Xunit;
using Xunit.Abstractions;

namespace Orbweaver.IntegrationTests;

// Nothing else in this assembly may run while TMPDIR and the settings
// directory point at this test's scratch directory: a parallel test's .NET
// import would drop its keychain file in here and be counted against us.
[CollectionDefinition("NoKeychain", DisableParallelization = true)]
public sealed class NoKeychainCollection { }

// CB-547's acceptance, measured the way the defect was: on macOS, .NET makes a
// temporary keychain file in the temp directory for every PKCS#12 import with a
// private key (and CreateSelfSigned holds one while its certificate lives), and
// signing with that key goes through securityd. The peer link must now make
// none: not on first run, not to pair, not to shake hands, not to sign a launch.
//
// **The control comes first.** TMPDIR is redirected in-process to a scratch
// directory, and a .NET import there must drop a `.keychain` file. If it does
// not, the redirect did not take or .NET no longer works that way, and a clean
// count afterwards would prove nothing, so the test fails instead.
//
// macOS only: the temporary keychain is a macOS mechanism. On Windows the test
// returns at once and passes, which says nothing about Windows.
[Collection("NoKeychain")]
public class PeerNoKeychainTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private static string[] Keychains(string root) =>
        Directory.GetFiles(root, "*.keychain*", SearchOption.AllDirectories);

    [Fact]
    public async Task FirstRunPairingAHandshakeAndALaunchSignatureMakeNoKeychain()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var previousTmp = Environment.GetEnvironmentVariable("TMPDIR");
        var previousSettings = Environment.GetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR");
        var scratch = Directory.CreateTempSubdirectory("cb547-nokeychain-").FullName;
        var settings = Path.Combine(scratch, "settings");

        Environment.SetEnvironmentVariable("TMPDIR", scratch + "/");
        Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", settings);
        PeerIdentity.ForgetForTests();

        try
        {
            Assert.Equal(Path.GetFullPath(scratch + "/"), Path.GetFullPath(Path.GetTempPath()));

            // --- control: what the app did before CB-547 drops a keychain here.
            using (var imported = X509CertificateLoader.LoadPkcs12(
                PeerIdentity.NewPkcs12("control"), null, X509KeyStorageFlags.Exportable))
            {
                Assert.True(imported.HasPrivateKey);
                var during = Keychains(scratch);
                output.WriteLine($"control: {during.Length} keychain file(s) while a .NET import is alive");
                Assert.NotEmpty(during);
            }

            var before = Keychains(scratch).ToHashSet();
            output.WriteLine($"after the control was disposed: {before.Count}");

            // --- first run: no identity on disk, so it is created.
            var identityFile = Path.Combine(settings, SecretFiles.PeerIdentity);
            Assert.False(File.Exists(identityFile));

            var own = await PeerIdentity.HandshakeCertificateAsync(CancellationToken.None).WaitAsync(Hang);
            Assert.True(File.Exists(identityFile));
            Assert.Equal(own.Pin, PeerIdentity.OwnPin());

            // --- pair, then a pinned handshake, on the app's own seams.
            PeerLink Link(List<string> got) => new(new PeerLink.Seams(
                Deliver: (_, m) => { lock (got) got.Add(m.Id); return Task.CompletedTask; },
                KnownPeer: PeerIdentity.PeerFor,
                OwnCertificate: PeerIdentity.HandshakeCertificateAsync));

            var onServer = new List<string>();
            using var server = Link(onServer);
            server.Listen(0);
            var code = server.OpenForPairing();

            using (var pairing = Link([]))
            {
                var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pairing.PeerConnected += m => announced.TrySetResult(m);

                Assert.True(await pairing.ConnectAsync("nokeychain-server", "127.0.0.1", server.BoundPort,
                    pairingCode: code).WaitAsync(Hang));
                Assert.Equal("nokeychain-server", await announced.Task.WaitAsync(Hang));
            }

            Assert.NotNull(PeerIdentity.PeerFor("nokeychain-server"));

            using var client = Link([]);
            var named = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.PeerConnected += m => named.TrySetResult(m);

            Assert.True(await client.ConnectAsync("nokeychain-server", "127.0.0.1", server.BoundPort).WaitAsync(Hang));
            Assert.True(await client.SendAsync("nokeychain-server", PeerProtocol.Message(PeerProtocol.Window, "nokeychain-frame")));
            await named.Task.WaitAsync(Hang);

            var until = DateTime.UtcNow + Hang;
            while (!onServer.Contains("nokeychain-frame") && DateTime.UtcNow < until) await Task.Delay(20);
            lock (onServer) Assert.Contains("nokeychain-frame", onServer);

            // --- a CB-357 launch signature, verified as a receiving desk does.
            var f = new LaunchFields("/w", "claude", "", "", "", "", RelayCrypto.Base64Url(new byte[16]),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120, "default");
            var receiver = new string('b', 64);
            var signed = await PeerIdentity.SignAsync(LaunchGate.PeerMessage(receiver, LaunchGate.Body(f)));
            Assert.True(new LaunchGate.PeerSigner(own.Pin, receiver, signed.CertificateDer).Signed(f, signed.Sig));

            // --- and nothing above made a keychain.
            var made = Keychains(scratch).Where(k => !before.Contains(k)).ToList();
            output.WriteLine($"after first run, pairing, a handshake and a signature: {made.Count} new keychain file(s)");
            Assert.Empty(made);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previousTmp);
            Environment.SetEnvironmentVariable("ORBWEAVER_SETTINGS_DIR", previousSettings);
            PeerIdentity.ForgetForTests();
            try { Directory.Delete(scratch, recursive: true); } catch { }
        }
    }
}
