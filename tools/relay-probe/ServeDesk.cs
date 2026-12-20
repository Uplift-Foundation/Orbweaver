using System.Text.Json;

namespace Orbweaver
{
    // CB-363: a stand-in desk for pairing a simulator or emulator with a session that has a real transcript, without
    // touching the installed app. A second real app on the same Mac would overwrite the installed app's Keychain
    // identity (and unpair the phone that is paired with it), and the single-instance mutex refuses a second app
    // anyway. So this is the shipped RelayClient, RelayRemote, TranscriptWatcher and RelayFileServe over a scratch
    // RelayIdentity on PlainSecretStore: no Keychain, no mutex, no settings file of the installed app, no status
    // directory scan.
    //
    //   dotnet run --project tools/relay-probe -- [relay] --serve-desk --status <file> --transcript <.jsonl>
    //       --root <browse root> [--cwd <session cwd>] [--session-id <id>] [--name <desk name>]
    //       [--qr-out <file>] [--identity <dir>]
    //
    // --status is a status file in the hook's JSON shape (OrbweaverHook.sh's printf); its state, title, cli and cwd
    // are used, and --transcript and --cwd replace what it says. The session id is --session-id, else the status
    // file's name without its extension, which is how the hook names them. --root is the one folder the phone may
    // browse and open files from (plus the session's own cwd, as on a real desk); on a Mac it must not be under a
    // system folder, which /private/tmp is — use a folder under the home directory. The desk advertises
    // `open_file`, allows every pair request while it runs (a simulator and an emulator can both pair), and writes
    // each pairing QR to --qr-out. stdin: `pair` makes a fresh offer, `quit` stops.
    //
    // What it will NOT do, by construction: type into a terminal (input is untypeable), launch or resume a session,
    // press a key, or serve Paperclip, Muse, accounts or usage. It shows a transcript and serves files.
    internal sealed class ServeDesk : IAsyncDisposable
    {
        internal sealed record Options(
            Uri Relay, string StatusFile, string Transcript, string Root, string? Cwd, string? SessionId,
            string Name, string? QrOut, string IdentityDir);

        internal static Options? Parse(Uri relay, string[] args, out string error)
        {
            string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            error = "";
            var status = Arg("--status");
            var transcript = Arg("--transcript");
            var root = Arg("--root");
            if (status is null || transcript is null || root is null)
            {
                error = "--serve-desk needs --status <file> --transcript <.jsonl> --root <folder>";
                return null;
            }
            return new Options(relay, status, transcript, root, Arg("--cwd"), Arg("--session-id"),
                Arg("--name") ?? (OperatingSystem.IsWindows() ? "Stand-in PC" : "Stand-in Mac"), Arg("--qr-out"),
                Arg("--identity") ?? Path.Combine(Path.GetTempPath(), "relay-probe-serve-desk-" + Guid.NewGuid().ToString("N")[..8]));
        }

        // The session as the hook wrote it, with the run's own transcript and cwd. Source follows `cli`, as the scan
        // derives it.
        internal static (string Id, SessionStatus Status) Session(Options o)
        {
            var status = JsonSerializer.Deserialize<SessionStatus>(File.ReadAllText(o.StatusFile)) ?? new SessionStatus();
            status.TranscriptPath = o.Transcript;
            if (o.Cwd is { Length: > 0 } cwd) status.Cwd = cwd;
            status.Source = status.Cli switch { "codex" => SessionSource.Codex, "grok" => SessionSource.Grok, _ => SessionSource.ClaudeCode };
            var id = o.SessionId ?? Path.GetFileNameWithoutExtension(o.StatusFile);
            status.SessionId = id;
            return (id, status);
        }

        internal static RelaySession Row(string id, SessionStatus s) =>
            new(id,
                s.Source switch { SessionSource.Codex => "codex", SessionSource.Grok => "grok", _ => "claude" },
                string.IsNullOrEmpty(s.Title) ? "stand-in" : s.Title,
                s.Cwd ?? "",
                string.IsNullOrEmpty(s.State) ? "idle" : s.State,
                null, null);

        // Show and serve only. Typing has no route (so input is untypeable before anything reads or types), launching
        // finds no CLI and no folder, and everything optional is left null. Named, so a test can ask each one.
        internal static readonly RelayInput.Seams NoTyping = new(_ => TerminalTyping.Route.None,
            _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult(false), Task.Delay);

        internal static readonly RelayRemote.LaunchSeams NoLaunch = new(OperatingSystem.IsWindows(),
            _ => null, _ => false, () => "", (_, _) => (null, null), _ => null);

        internal static RelayRemote.Seams Seams(Options o, IBrowseFileSystem fs, Action<string> log) =>
            new(() => DateTimeOffset.UtcNow, Task.Delay, TranscriptWatcher.For, new RelayInput(NoTyping), NoLaunch, log)
            {
                Browse = new RelayRemote.BrowseSeams(fs, () => new BrowseSettings([Path.GetFullPath(o.Root)], false), TimeSpan.FromSeconds(8)),
            };

        internal static readonly string Caps = BrowseFrames.CapsFor(false, openFile: true);

        private readonly Options _o;
        private readonly Action<string> _log;
        private readonly (string Id, SessionStatus Status) _session;

        internal ServeDesk(Options o, IRelayTransport transport, Action<string> log, IBrowseFileSystem? fs = null)
        {
            _o = o;
            _log = log;
            _session = Session(o);
            Identity = new RelayIdentity(o.IdentityDir, PlainSecretStore.Instance);
            Client = new RelayClient(Identity, new RelayClient.Options(o.Relay, OperatingSystem.IsWindows() ? "win" : "mac", "probe", o.Name),
                transport, remoteSeams: Seams(o, fs ?? new BrowseFileSystem(), log), paperclipAgents: () => []);
            Client.PairRequested += r =>
            {
                _log($"pair request from {r.PhoneId} check code {r.CheckCodeDisplay}: allow sent={Client.Allow(r)}");
                _ = Task.Run(Publish);
            };
        }

        internal RelayIdentity Identity { get; }
        internal RelayClient Client { get; }
        internal string SessionId => _session.Id;

        internal async Task StartAsync(TimeSpan timeout)
        {
            Client.Start();
            var until = DateTime.UtcNow + timeout;
            while (Client.State != RelayClient.Status.Connected)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException($"relay not connected: {Client.LastError}");
                await Task.Delay(50).ConfigureAwait(false);
            }
            _log($"desk {Identity.DeviceId} connected to {_o.Relay}; session {_session.Id} transcript {(File.Exists(_o.Transcript) ? "found" : "MISSING")}");
            await Publish().ConfigureAwait(false);
        }

        // A fresh pairing offer, written to --qr-out (the whole QR text, nothing else) and printed.
        internal async Task<string> OfferAsync()
        {
            var offer = await Client.BeginPairingAsync().ConfigureAwait(false);
            if (_o.QrOut is { Length: > 0 } path) await File.WriteAllTextAsync(path, offer.QrText).ConfigureAwait(false);
            _log($"QR {offer.QrText}");
            _log($"offer {offer.OfferId} expires {offer.ExpiresAt:O}{(_o.QrOut is { Length: > 0 } p ? " written to " + p : "")}");
            return offer.QrText;
        }

        // The roster row, the session for the watch and file requests, and the caps, every tick, as RelayService does
        // on each scan. An unchanged caps frame or roster is dropped by the link.
        internal async Task Publish()
        {
            Client.OnScanned([Row(_session.Id, _session.Status)]);
            await Client.OnStatuses([(_session.Id, _session.Status)]).ConfigureAwait(false);
            Client.OnCaps(Caps);
        }

        internal async Task<int> RunAsync(TextReader stdin, CancellationToken stop)
        {
            await StartAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            await OfferAsync().ConfigureAwait(false);
            // `quit` and a stop both end the ticker, so nothing publishes on a client that is being disposed.
            using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var ticker = Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    await Task.Delay(1000, done.Token).ContinueWith(_ => { }).ConfigureAwait(false);
                    if (!done.IsCancellationRequested) await Publish().ConfigureAwait(false);
                }
            });
            var quit = false;
            try
            {
                string? line;
                while (!quit && (line = await stdin.ReadLineAsync(stop).ConfigureAwait(false)) is not null)
                {
                    quit = line.Trim() == "quit";
                    if (line.Trim() == "pair") await OfferAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            // Run in the background with no stdin and it reads EOF at once: that is not `quit`, so the desk keeps
            // serving until it is stopped.
            if (!quit) await Task.Delay(Timeout.Infinite, stop).ContinueWith(_ => { }).ConfigureAwait(false);
            done.Cancel();
            await ticker.ConfigureAwait(false);
            return 0;
        }

        public async ValueTask DisposeAsync()
        {
            await Client.StopAsync().ConfigureAwait(false);
            Client.Dispose();
        }
    }
}
