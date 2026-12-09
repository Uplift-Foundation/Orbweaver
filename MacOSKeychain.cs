using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Orbweaver
{
    // Reading the Claude Code CLI's stored login out of the macOS login Keychain,
    // through `/usr/bin/security` in a child process (CB-547). **There is no
    // in-process Keychain call left on this path.**
    //
    // This file used to argue the opposite, and the argument deserves to be
    // answered rather than deleted. It was a P/Invoke into Security.framework
    // because the consent dialog names the *calling binary*: a shell-out would
    // put "security" on that screen, and an "Always Allow" would grant
    // `/usr/bin/security` to every script on the machine. That reasoning assumed
    // the read had to ask for consent. It does not:
    //
    // * **The CLI creates and rewrites the item through `/usr/bin/security`**, so
    //   that binary is already on the item's access list. Reading through it grants
    //   nothing new and needs no consent; no dialog is raised and none can be
    //   answered wrongly.
    // * **The native read is the one that prompts.** It names Orbweaver, which the
    //   CLI's rewrite drops from the list on every token refresh (CB-259), so every
    //   refresh turned the next native read into a consent dialog. On an unattended
    //   Mac that dialog is never answered and the call never returns.
    // * **A child that hangs can only wedge itself.** Measured on a Mac mini
    //   (1.0.17, CB-547): one thread sat in SecItemCopyMatching →
    //   SecKeychainItemCopyContent, a data read of this very item, and four peer TLS
    //   signatures and a certificate import queued behind it inside securityd, so
    //   the peer link was down for hours. A `security` child that parks is killed
    //   after Timeout, and it is a separate process with its own connection to
    //   securityd, so Orbweaver's own connection is never the one in the queue.
    //   **Whether killing the child also cancels the request it had queued, or
    //   dismisses a dialog it raised, is not measured.** CB-526 had narrowed this to
    //   timer-driven reads with kSecUseAuthenticationUIFail, which left every
    //   deliberate read free to prompt; with no read able to prompt the distinction
    //   no longer decides whether a dialog appears.
    //
    // **What was measured, on a real Mac, for this change** (and what was not):
    //
    // * Exit status is the low byte of the OSStatus: 0 success, 44 =
    //   errSecItemNotFound (−25300), 36 = errSecInteractionNotAllowed (−25308,
    //   seen from a locked keychain and from an SSH session). 51 and 128 follow from
    //   errSecAuthFailed (−25293) and errSecUserCanceled (−128) by the same rule and
    //   were *not* produced here; they are mapped because the rule is established,
    //   and any other status becomes Unreadable.
    // * `-w` prints the value and a newline, **but hex-encodes the value when it is
    //   not a single printable line**: multi-line text, non-ASCII text and raw bytes
    //   all came back as lowercase hex. The credential is JSON, which never starts
    //   with a hex digit, so DecodeOutput tells the two apart without guessing.
    // * Without `-w`, stdout carries the attributes, among them
    //   `"mdat"<timedate>=0x…  "20261209002134Z\000"`. It has one-second
    //   resolution where the old CFDate had sub-second, so two rewrites inside one
    //   second look like one. The CLI refreshes at most once an hour, and a missed
    //   change only delays picking up a token that the expiry check re-reads anyway.
    //
    // **The item's access list, read from securityd's kcacl log on the Mac mini
    // during CB-547** (item `Claude Code-credentials-1345574f`). The decrypt entry
    // is `ThresholdAclSubject(1 of 2)[CodeSignatureAclSubject path:/usr/bin/security
    // requirement:identifier "com.apple.security" and anchor apple]
    // [KeychainPromptAclSubject]`: a read by `/usr/bin/security` satisfies the first
    // subject and raises no prompt; every other caller, Orbweaver included, falls
    // to the prompt subject and gets the dialog.
    //
    // **That is also why a restart made it worse, not just a token refresh.** Each
    // new Orbweaver process starts with an empty in-memory cache, and the disk
    // cache is stale once the CLI has rewritten the item, so every launch went
    // straight to the data read and raised one dialog. Eight restarts that
    // afternoon (four installs plus relaunches) raised eight, none was answered,
    // and the read never finished, so the cache never refilled.
    //
    // **`security` has no option to fail instead of prompting** (`find-generic-password
    // -h` lists none), and QA measured on the mini what that costs: for an item
    // created with `-T ""`, the `-w` child raised a consent dialog (kcacl:
    // "displaying keychain prompt for /usr/bin/security") and the kill at the timeout
    // did **not** dismiss it (a SecurityAgent window was still on screen a minute
    // later). So the child is prompt-free only when the item's decrypt entry trusts
    // `/usr/bin/security`, and ReadGenericPassword **checks that first**
    // (ProbeAccess): one item's access list is read in-process (MacOSKeychainItemAcl;
    // metadata only, no data requested) behind a three-second bound and at most one
    // call in flight, and the verdict is kept per modification stamp. A whole-keychain
    // `dump-keychain -a` was the first design and was dropped: it took 14 s for 155
    // items on the mini's login keychain, so a gate on it would have starved every
    // read. The `-w` child runs only when a decrypt entry that does not require the
    // password lists `/usr/bin/security (OK)` or allows any application. A settled
    // WouldPrompt answers NoAnswer quietly (one mirror-log line, no UI) and waits for
    // the stamp to move. Anything that merely did not answer (a hung child, an
    // unreadable access list) answers CannotPrompt, retried with backoff (10 s,
    // doubling, capped at five minutes, reset by a good read or a moved stamp), never
    // latched on the stamp.
    //
    // **This is an in-process Keychain call on the read path**, so "no in-process
    // call" no longer holds. It reads no secret, runs only after the lock gate, and a
    // wedged securityd costs one parked thread and an Unknown, never the app. The lock
    // gate and the ACL read narrow the window in which the keychain could lock under
    // a `-w` read (milliseconds); they do not close it.
    //
    // **Measured in a GUI session (QA, mini, Aqua):** a locked keychain at an explicit
    // path made `security find-generic-password -w` exit **152** at once, with no
    // output and no dialog. The 36 seen earlier was from an SSH or Background shell;
    // the same lock reads differently by context. 152 was not decoded to an OSStatus,
    // so it is not named: it falls through to Unreadable, which is not latched and is
    // retried on every tick exactly as CannotPrompt is (ClaudeCloudApi handles the two
    // together), so a locked keychain costs nothing and clears itself on unlock.
    //
    // **Not measured on a desktop:** the lock probe (`SecKeychainGetStatus`) and the
    // per-item ACL read are measured only on CI's macOS runner (see
    // MacOSKeychainRealToolTests), and neither has been run against a locked login
    // keychain in a GUI session.
    //
    // **Custody.** The value crosses one pipe into one string and is handed
    // straight to ClaudeCliCredentials.ParseCredentials. Nothing here logs or
    // keeps it, no detail string carries any of it, and stderr is drained and
    // dropped unread. The argument vector holds the service and account names,
    // which are not secrets. See the custody rules in ClaudeCliCredentials for the
    // honest note that the string cannot be zeroed afterwards.

    // What one run of a command-line tool produced, without the means to produce it.
    internal sealed record SecurityCliResult(bool Started, bool TimedOut, int ExitCode, string Output)
    {
        internal static readonly SecurityCliResult NotStarted = new(false, false, -1, "");
        internal static readonly SecurityCliResult Hung = new(true, true, -1, "");
    }

    // Runs a command-line tool and reports what came back. A seam so the exit-code
    // mapping, the timeout path and the decoding are tested against a fake, and the
    // real child is covered by an integration test.
    internal interface ISecurityCli
    {
        SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout);
    }

    // The real child. Absolute path, ArgumentList (no shell, so a service name
    // can never be parsed as anything but one argument), stdin closed at once so
    // nothing waits on input, stdout captured, stderr drained. A child that is
    // still running at the timeout is killed with its whole tree.
    internal sealed class SecurityCliProcess : ISecurityCli
    {
        internal const string SecurityPath = "/usr/bin/security";

        // How long to wait for a killed child to be reaped, and for its pipe to
        // close, before giving up on both. A killed process is gone at once; this
        // only bounds a stray grandchild holding the pipe open.
        private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

        private readonly string _executable;

        internal SecurityCliProcess(string executable = SecurityPath) => _executable = executable;

        public SecurityCliResult Run(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            var start = new ProcessStartInfo(_executable)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);

            Process child;
            try
            {
                child = Process.Start(start)!;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                return SecurityCliResult.NotStarted;
            }

            using (child)
            {
                child.StandardInput.Close();
                var output = child.StandardOutput.ReadToEndAsync();
                _ = child.StandardError.ReadToEndAsync();

                if (!child.WaitForExit(timeout))
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(Grace);
                    return SecurityCliResult.Hung;
                }

                // WaitForExit(timeout) says the process ended, not that its pipe
                // drained; a bounded wait for the text keeps a stray holder of the
                // pipe from becoming a second way to hang.
                return new SecurityCliResult(true, false, child.ExitCode,
                    output.Wait(Grace) ? output.Result : "");
            }
        }
    }

    internal static class MacOSKeychain
    {
        // About five seconds, because the tool answers in milliseconds — the
        // incident's `security` processes each finished in single-digit
        // milliseconds, and a locked keychain answers 36 at once — so anything
        // still running after five seconds is waiting on something that will not
        // come. Short enough that a stuck read is reported on the next tick, long
        // enough that a heavily loaded Mac or a first read after unlock is not
        // mistaken for one. It is also well inside the caller's own budget, so the
        // child is killed by this, not by the caller walking away from it.
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        // The status the CLI's own exit code carries, named: the low byte of
        // the OSStatus in SecBase.h.
        private const int ExitSuccess = 0;
        private const int ExitItemNotFound = 44;          // errSecItemNotFound -25300
        private const int ExitInteractionNotAllowed = 36; // errSecInteractionNotAllowed -25308
        private const int ExitAuthFailed = 51;            // errSecAuthFailed -25293
        private const int ExitUserCanceled = 128;         // errSecUserCanceled -128

        private static readonly Regex Modified = new(
            "\"mdat\"<timedate>=(?:0x[0-9A-Fa-f]+\\s+)?\"(?<value>[^\"]*)\"", RegexOptions.Compiled);

        private static readonly Regex Hex = new("^(?:[0-9a-f]{2})+$", RegexOptions.Compiled);

        // Read the credential. Returns the stored blob verbatim; parsing is
        // ClaudeCliCredentials' job, so the process half and the parsing half stay
        // apart. `account` defaults to the signed-in user, which is what the CLI
        // writes the item under (read off a real machine).
        //
        // **A hang is retried with backoff, never latched.** A child (or ACL read)
        // that does not answer is reported as CannotPrompt, which the caller retries
        // every tick, and the attempts themselves are spaced by ItemAccessCache's
        // backoff so a wedged securityd is not poked every tick. Only a settled
        // WouldPrompt verdict waits for the stamp to move: an hour of silence on
        // usage, cloud sessions and Remote Control would be feature loss.
        internal static (CredentialOutcome Outcome, string? Json, string? Detail)
            ReadGenericPassword(string service, ISecurityCli? cli = null, string? account = null,
                ItemAccessCache? verdicts = null, string? stamp = null,
                IKeychainLockProbe? locks = null, IItemAclReader? acls = null,
                Func<DateTime>? now = null)
        {
            now ??= () => DateTime.UtcNow;
            if (verdicts is not null && verdicts.InBackoff(stamp, now()))
            {
                return (CredentialOutcome.CannotPrompt, null, BackingOffDetail);
            }

            var result = ReadOnce(service, cli, account, verdicts, stamp, locks, acls);

            if (verdicts is not null)
            {
                if (result.Outcome == CredentialOutcome.NoAnswer && result.Detail == HungDetail)
                {
                    verdicts.Failed(stamp, now());
                    return (CredentialOutcome.CannotPrompt, null, HungDetail);
                }

                if (result is { Outcome: CredentialOutcome.CannotPrompt, Detail: UnknownAccessDetail })
                {
                    verdicts.Failed(stamp, now());
                }
                else if (result.Outcome == CredentialOutcome.Found)
                {
                    verdicts.Recovered();
                }
            }
            else if (result.Outcome == CredentialOutcome.NoAnswer && result.Detail == HungDetail)
            {
                return (CredentialOutcome.CannotPrompt, null, HungDetail);
            }

            return result;
        }

        private const string HungDetail = "the security tool did not answer";
        private const string BackingOffDetail = "the Keychain did not answer a moment ago; trying again shortly";

        private static (CredentialOutcome Outcome, string? Json, string? Detail)
            ReadOnce(string service, ISecurityCli? cli, string? account, ItemAccessCache? verdicts,
                string? stamp, IKeychainLockProbe? locks, IItemAclReader? acls)
        {
            cli ??= new SecurityCliProcess();
            account ??= Environment.UserName;
            locks ??= BoundedLockProbe.ForThisMachine;
            acls ??= BoundedAclReader.ForThisMachine;

            // Where the item lives, and what its access list said last time. A
            // remembered verdict (good for this stamp) brings its keychain path with
            // it; otherwise the attributes query names the keychain.
            string keychain;
            ItemAccess? known = null;
            if (verdicts is not null && verdicts.TryGet(stamp, out var remembered, out var path))
            {
                keychain = path;
                known = remembered;
            }
            else
            {
                var located = Locate(service, account, cli, out var found);
                if (located is { } notFound) return notFound;
                keychain = found!;
            }

            // **The lock gate (CB-547).** A locked keychain is the one state in which
            // the `security` child  can ask for an unlock
            // dialog in a GUI session, and the kill does not dismiss it. It is checked
            // before *both*, on every read, because lock state changes under a cached
            // verdict. The check cannot prompt (see IKeychainLockProbe); locked or
            // unknown answers CannotPrompt quietly and is retried on the next tick.
            if (LockRefusal(service, keychain, locks) is { } locked) return locked;

            // **The ACL gate.** The child is prompt-free only when the item's decrypt
            // entry trusts /usr/bin/security; measured on the mini, an item without
            // that raised a consent dialog for the child and the kill did not
            // dismiss it. So the access list is read first, metadata only, and the
            // `-w` child runs only when it says it will not prompt. The verdict is
            // remembered against the item's modification stamp, so the probe runs
            // again only when the stamp moves (or there is no verdict yet).
            (CredentialOutcome, string?, string?)? refusal;
            if (known is { } settled)
            {
                refusal = settled == ItemAccess.PromptFree ? null : WouldPromptRefusal;
            }
            else
            {
                refusal = ProbeAccess(service, account, keychain, acls, out var access);
                if (verdicts is not null && access is ItemAccess.PromptFree or ItemAccess.WouldPrompt)
                {
                    verdicts.Remember(stamp, access, keychain);
                }
            }

            if (refusal is { } declined) return declined;

            var result = cli.Run(Arguments(service, account, includeSecret: true), Timeout);

            if (!result.Started)
            {
                return (CredentialOutcome.Unreadable, null, "the security tool could not be started");
            }

            if (result.TimedOut)
            {
                return (CredentialOutcome.NoAnswer, null, HungDetail);
            }

            if (result.ExitCode != ExitSuccess)
            {
                return (OutcomeForExit(result.ExitCode), null, DetailForExit(result.ExitCode));
            }

            return DecodeOutput(result.Output) is { Length: > 0 } json
                ? (CredentialOutcome.Found, json, null)
                : (CredentialOutcome.Malformed, null, "the Keychain item is empty or not text");
        }

        // What the item's access list says about a read by /usr/bin/security.
        internal enum ItemAccess
        {
            // The keychain has no such item.
            Absent,

            // A decrypt entry trusts /usr/bin/security (or anyone) without a password.
            PromptFree,

            // The list was read and no decrypt entry does: the child would prompt.
            WouldPrompt,

            // The item is there but its access list could not be read (a locked
            // keychain, an error): nothing can be promised, so nothing is read.
            Unknown,
        }

        // The attributes query names the keychain the item lives in (its `keychain:`
        // line) and says whether the item exists, and it reads no secret. Null means
        // carry on with `keychain` set; anything else is the answer to give instead.
        private static (CredentialOutcome, string?, string?)? Locate(string service, string account,
            ISecurityCli cli, out string? keychain)
        {
            keychain = null;

            var located = cli.Run(Arguments(service, account, includeSecret: false), Timeout);
            if (!located.Started)
            {
                return (CredentialOutcome.Unreadable, null, "the security tool could not be started");
            }

            if (located.TimedOut)
            {
                MirrorLog.Say("claude-credentials", $"{service}: the access-list probe did not answer; not reading");
                return (CredentialOutcome.NoAnswer, null, HungDetail);
            }

            if (located.ExitCode != ExitSuccess)
            {
                return (OutcomeForExit(located.ExitCode), null, DetailForExit(located.ExitCode));
            }

            keychain = KeychainFrom(located.Output);
            if (keychain is null)
            {
                MirrorLog.Say("claude-credentials", $"{service}: the item's keychain could not be named; not reading");
                return (CredentialOutcome.CannotPrompt, null, UnknownAccessDetail);
            }

            return null;
        }

        private static (CredentialOutcome, string?, string?)? LockRefusal(string service, string keychain,
            IKeychainLockProbe locks)
        {
            switch (locks.Check(keychain))
            {
                case KeychainLockState.Unlocked:
                    return null;
                case KeychainLockState.Locked:
                    MirrorLog.Say("claude-credentials", $"{service}: the keychain is locked; not reading");
                    return (CredentialOutcome.CannotPrompt, null, "the Keychain is locked");
                default:
                    MirrorLog.Say("claude-credentials", $"{service}: the keychain's lock state could not be read; not reading");
                    return (CredentialOutcome.CannotPrompt, null, "the Keychain's lock state could not be read");
            }
        }

        // The ACL gate: one item's access list, read in-process and bounded (see
        // IItemAclReader). Null means go ahead and read; anything else is the answer
        // to give instead, quietly: no dialog, one mirror-log line naming the service
        // and the reason, and the caller's NoAnswer latch retries when the stamp moves.
        private static (CredentialOutcome, string?, string?)? ProbeAccess(string service,
            string account, string keychain, IItemAclReader acls, out ItemAccess access)
        {
            access = ItemAclJudge.Judge(acls.Read(keychain, service, account));
            switch (access)
            {
                case ItemAccess.PromptFree:
                    return null;
                case ItemAccess.WouldPrompt:
                    MirrorLog.Say("claude-credentials",
                        $"{service}: the item does not let /usr/bin/security read it without asking; not reading");
                    return WouldPromptRefusal;
                case ItemAccess.Unknown:
                    MirrorLog.Say("claude-credentials", $"{service}: the item's access list could not be read; not reading");
                    return (CredentialOutcome.CannotPrompt, null, UnknownAccessDetail);
                default:
                    // The attributes query found it a moment ago and the ACL read did not.
                    return (CredentialOutcome.NotLoggedIn, null, DetailForExit(ExitItemNotFound));
            }
        }

        private const string UnknownAccessDetail =
            "the Keychain item's access list could not be read in this context";

        private static readonly (CredentialOutcome, string?, string?) WouldPromptRefusal =
            (CredentialOutcome.NoAnswer, null, "the Keychain item would ask for permission, so it was not read");

        private static readonly Regex KeychainLine = new("^keychain: \"(?<path>[^\"]+)\"", RegexOptions.Multiline | RegexOptions.Compiled);

        // The keychain file the attributes query found the item in.
        internal static string? KeychainFrom(string attributes) =>
            KeychainLine.Match(attributes) is { Success: true } m ? m.Groups["path"].Value : null;

        // The attributes-only query: a change detector that carries no secret.
        // Rendered as the tool prints it, because the value is only ever compared
        // with a previous one.
        internal static string? ModificationStamp(string service, ISecurityCli? cli = null,
            string? account = null)
        {
            var result = (cli ?? new SecurityCliProcess()).Run(
                Arguments(service, account, includeSecret: false), Timeout);

            return result is { Started: true, TimedOut: false, ExitCode: ExitSuccess }
                ? StampFrom(result.Output)
                : null;
        }

        internal static IReadOnlyList<string> Arguments(string service, string? account,
            bool includeSecret)
        {
            var arguments = new List<string>
            {
                "find-generic-password", "-a", account ?? Environment.UserName, "-s", service,
            };
            if (includeSecret) arguments.Add("-w");
            return arguments;
        }

        // 0 is handled by the caller. The exit status is the OSStatus low byte, so
        // 44 and 36 are the two measured; the rest follow the same rule.
        internal static CredentialOutcome OutcomeForExit(int exitCode) => exitCode switch
        {
            ExitItemNotFound => CredentialOutcome.NotLoggedIn,
            ExitInteractionNotAllowed => CredentialOutcome.CannotPrompt,
            ExitUserCanceled or ExitAuthFailed => CredentialOutcome.Denied,
            _ => CredentialOutcome.Unreadable,
        };

        private static string DetailForExit(int exitCode) => exitCode switch
        {
            ExitItemNotFound => "no Claude Code login is stored in the Keychain",
            ExitInteractionNotAllowed => "the Keychain is locked or cannot be used in this context",
            ExitUserCanceled or ExitAuthFailed => "the Keychain refused access",
            _ => $"the security tool exited with status {exitCode}",
        };

        // `-w` prints the value and a newline, and prints the *hex of the bytes*
        // instead when the value is not one printable line (measured: multi-line
        // text, non-ASCII text and raw bytes). A JSON object starts with '{', which
        // is never a hex digit, so anything else that is all lowercase hex of even
        // length is the encoded form. (A value that happens to be all hex digits of
        // even length would be mis-decoded; real credential JSON cannot be one.) Null when the text is not valid UTF-8 once
        // decoded, or is empty.
        internal static string? DecodeOutput(string output)
        {
            var text = output.EndsWith('\n') ? output[..^1] : output;
            if (text.Length == 0) return null;
            if (!Hex.IsMatch(text)) return text;

            try
            {
                var decoded = new UTF8Encoding(false, throwOnInvalidBytes: true)
                    .GetString(Convert.FromHexString(text));
                return decoded.Length == 0 ? null : decoded;
            }
            catch (ArgumentException)
            {
                // Not valid UTF-8: raw bytes are not a credential we can parse.
                return null;
            }
        }

        // The quoted date from the `"mdat"` attribute line, without the NUL the
        // tool prints as the four characters \000.
        internal static string? StampFrom(string attributes)
        {
            var match = Modified.Match(attributes);
            if (!match.Success) return null;

            var value = match.Groups["value"].Value.Replace("\\000", "", StringComparison.Ordinal);
            return value.Length == 0 ? null : value;
        }
    }

    // The access verdict for one item, good for one modification stamp (CB-547).
    // The probe is the dearer half of a read, so it is asked again only when the
    // stamp has moved. Only a settled answer is kept: an unreadable access list or
    // a failed probe is retried.
    internal sealed class ItemAccessCache
    {
        // Retry spacing after a failure to get an answer: the next attempt waits
        // 10 s, then 20, 40 ... never more than five minutes. Reset by a good read
        // or by the stamp moving.
        internal static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan BackoffCap = TimeSpan.FromMinutes(5);

        internal static TimeSpan BackoffFor(int failures) =>
            failures <= 0 ? TimeSpan.Zero
            : failures > 16 ? BackoffCap
            : TimeSpan.FromTicks(Math.Min(BackoffCap.Ticks, BackoffBase.Ticks << (failures - 1)));

        private int _failures;
        private DateTime _retryAt;
        private string? _failedStamp;

        internal bool InBackoff(string? stamp, DateTime now)
        {
            lock (_gate)
            {
                if (!string.Equals(stamp, _failedStamp, StringComparison.Ordinal)) { _failures = 0; return false; }
                return _failures > 0 && now < _retryAt;
            }
        }

        internal void Failed(string? stamp, DateTime now)
        {
            lock (_gate)
            {
                if (!string.Equals(stamp, _failedStamp, StringComparison.Ordinal)) _failures = 0;
                _failedStamp = stamp;
                _failures++;
                _retryAt = now + BackoffFor(_failures);
            }
        }

        internal void Recovered()
        {
            lock (_gate) { _failures = 0; }
        }

        private readonly object _gate = new();
        private string? _stamp;
        private string? _keychain;
        private MacOSKeychain.ItemAccess _access;

        internal bool TryGet(string? stamp, out MacOSKeychain.ItemAccess access, out string keychain)
        {
            lock (_gate)
            {
                access = _access;
                keychain = _keychain ?? "";
                return stamp is not null && _stamp is not null && _keychain is not null
                    && string.Equals(stamp, _stamp, StringComparison.Ordinal);
            }
        }

        internal void Remember(string? stamp, MacOSKeychain.ItemAccess access, string keychain)
        {
            lock (_gate)
            {
                _stamp = stamp;
                _access = access;
                _keychain = keychain;
            }
        }
    }

    // Whether a keychain is unlocked, asked without any possibility of a dialog.
    internal enum KeychainLockState { Unlocked, Locked, Unknown }

    internal interface IKeychainLockProbe
    {
        KeychainLockState Check(string keychainPath);
    }

    // Runs a call into securityd with a time limit and at most one call in flight.
    //
    // **At most one in flight.** If securityd is wedged the call never returns, and
    // every tick would otherwise park one more pool thread in it for ever: starvation
    // within minutes. While a call is still running, a new one answers the fallback at
    // once without starting another; when the stuck one finally returns, the next call
    // starts fresh. The cost of a hang is one parked thread and one fallback answer,
    // never the caller.
    internal sealed class BoundedCall<T>(TimeSpan timeout, T fallback)
    {
        private readonly object _gate = new();
        private Task<T>? _inFlight;

        internal T Run(Func<T> work)
        {
            Task<T> started;
            lock (_gate)
            {
                if (_inFlight is { IsCompleted: false }) return fallback;
                started = _inFlight = Task.Run(work);
            }

            try { return started.Wait(timeout) ? started.Result : fallback; }
            catch (AggregateException) { return fallback; }
        }
    }

    internal sealed class BoundedLockProbe(IKeychainLockProbe inner, TimeSpan timeout) : IKeychainLockProbe
    {
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

        internal static IKeychainLockProbe ForThisMachine { get; } =
            new BoundedLockProbe(new MacOSKeychainLock(), DefaultTimeout);

        private readonly BoundedCall<KeychainLockState> _call = new(timeout, KeychainLockState.Unknown);

        public KeychainLockState Check(string keychainPath) => _call.Run(() => inner.Check(keychainPath));
    }

    // One ACL entry of a keychain item, as the Security framework reports it.
    internal sealed record AclEntry(bool Decrypt, bool AnyApplication,
        IReadOnlyList<string> Applications, bool RequiresPassphrase);

    internal enum AclReadStatus { Read, Absent, Failed }

    internal sealed record AclRead(AclReadStatus Status, IReadOnlyList<AclEntry> Entries)
    {
        internal static readonly AclRead Failed = new(AclReadStatus.Failed, Array.Empty<AclEntry>());
        internal static readonly AclRead Absent = new(AclReadStatus.Absent, Array.Empty<AclEntry>());
    }

    // One item's access list, read without its data and without any dialog (CB-547).
    // The whole-keychain `dump-keychain -a` this replaced took over eight seconds on a
    // real login keychain (96 KiB, 56 items, none of them ours), so a gate built on it
    // would have answered NoAnswer every time and starved every real read.
    internal interface IItemAclReader
    {
        AclRead Read(string keychainPath, string service, string account);
    }

    internal sealed class BoundedAclReader(IItemAclReader inner, TimeSpan timeout) : IItemAclReader
    {
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

        internal static IItemAclReader ForThisMachine { get; } =
            new BoundedAclReader(new MacOSKeychainItemAcl(), DefaultTimeout);

        private readonly BoundedCall<AclRead> _call = new(timeout, AclRead.Failed);

        public AclRead Read(string keychainPath, string service, string account) =>
            _call.Run(() => inner.Read(keychainPath, service, account));
    }

    // What the access entries say about a read by /usr/bin/security. A decrypt entry
    // makes it prompt-free when it does not require the passphrase and either lists
    // /usr/bin/security as a trusted application or has no application restriction at
    // all (a NULL application list means any caller). An entry that does not authorize
    // decrypt, such as encrypt-only, never counts.
    internal static class ItemAclJudge
    {
        internal static MacOSKeychain.ItemAccess Judge(AclRead read) => read.Status switch
        {
            AclReadStatus.Absent => MacOSKeychain.ItemAccess.Absent,
            AclReadStatus.Read when read.Entries.Any(e => e.Decrypt && !e.RequiresPassphrase
                    && (e.AnyApplication || e.Applications.Contains(SecurityCliProcess.SecurityPath)))
                => MacOSKeychain.ItemAccess.PromptFree,
            AclReadStatus.Read => MacOSKeychain.ItemAccess.WouldPrompt,
            _ => MacOSKeychain.ItemAccess.Unknown,
        };
    }
}
