using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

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
    // -h` lists none), so the safety rests on the ACL above. An item whose list does
    // not name `/usr/bin/security` — one written by another app, or recreated by
    // something other than `security` — would show SecurityAgent's dialog for up to
    // Timeout, and may leave it up after the kill. The Claude Code CLI writes its
    // item through `security`, which is the premise; it is not enforced here.
    //
    // **Not measured here:** what `security -w` does when the *login* keychain is
    // locked in a GUI session. From a Background-session shell a locked keychain
    // answers 36 at once with no dialog (throwaway keychain, `show-keychain-info`
    // and `find -w` both), but that context cannot show one, so it says nothing
    // about a logged-in desktop. If a child there parks on an unlock dialog it is
    // killed at Timeout and the read reports NoAnswer; whether the kill also
    // dismisses the dialog is unmeasured.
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
        internal static (CredentialOutcome Outcome, string? Json, string? Detail)
            ReadGenericPassword(string service, ISecurityCli? cli = null, string? account = null)
        {
            var result = (cli ?? new SecurityCliProcess()).Run(
                Arguments(service, account, includeSecret: true), Timeout);

            if (!result.Started)
            {
                return (CredentialOutcome.Unreadable, null, "the security tool could not be started");
            }

            if (result.TimedOut)
            {
                return (CredentialOutcome.NoAnswer, null, "the security tool did not answer");
            }

            if (result.ExitCode != ExitSuccess)
            {
                return (OutcomeForExit(result.ExitCode), null, DetailForExit(result.ExitCode));
            }

            return DecodeOutput(result.Output) is { Length: > 0 } json
                ? (CredentialOutcome.Found, json, null)
                : (CredentialOutcome.Malformed, null, "the Keychain item is empty or not text");
        }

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
}
