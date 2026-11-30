using System;
using System.Collections.Generic;
using System.IO;

namespace Orbweaver
{
    // CB-423: the one list of files that hold a secret. The writers take their
    // file names from here and the launch step tightens whatever of this list
    // already exists, so the two cannot drift apart.
    //
    // Files written before OwnerOnlyFile existed keep the folder's inherited
    // access list until something rewrites them, and the identity files are
    // written once. TightenExisting gives each of them the same access list
    // OwnerOnlyFile produces, in place: the contents are not read or rewritten.
    internal static class SecretFiles
    {
        internal const string OpenClawIdentity = "openclaw-identity.json";
        internal const string OpenClawDevices = "openclaw-devices.json";
        internal const string PeerIdentity = "peer-identity.json";
        internal const string RelayIdentity = "relay-identity.json";
        internal const string PaperclipCredentials = "paperclip-credentials.json";
        internal const string MuseSignIn = "muse-signin.json";
        internal const string ClaudeCredentialCacheDir = "credential-cache";

        internal static IEnumerable<string> Paths(string directory)
        {
            yield return Path.Combine(directory, OpenClawIdentity);
            yield return Path.Combine(directory, OpenClawDevices);
            yield return Path.Combine(directory, PeerIdentity);
            yield return Path.Combine(directory, RelayIdentity);
            yield return Path.Combine(directory, PaperclipCredentials);
            yield return Path.Combine(directory, MuseSignIn);

            var cache = Path.Combine(directory, ClaudeCredentialCacheDir);
            string[] cached;
            try { cached = Directory.Exists(cache) ? Directory.GetFiles(cache, "*.json") : Array.Empty<string>(); }
            catch { cached = Array.Empty<string>(); }
            foreach (var f in cached) yield return f;
        }

        // Windows only: elsewhere the writers already create 0600 files.
        // Never throws and never fails launch: a missing file is skipped, one
        // that cannot be changed is logged.
        internal static void TightenExisting(string directory)
        {
            if (!OperatingSystem.IsWindows()) return;
            foreach (var path in Paths(directory))
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    OwnerOnlyFile.TightenWindows(path);
                }
                catch (Exception ex)
                {
                    try { MirrorLog.Say("secret-files", $"could not tighten {Path.GetFileName(path)}: {ex.GetType().Name}"); }
                    catch { }
                }
            }
        }
    }
}
