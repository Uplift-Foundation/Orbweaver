namespace Orbweaver
{
    // CB-437: the words on the remote End row, pure so every outcome has one
    // sentence and a test per case.
    //
    // The far desk's own `why` is used verbatim for the three codes where it is
    // the one that knows the reason (a husk hosting the daemon, a session that
    // cannot be ended, one that was asked and is still running); every other
    // code has a fixed sentence, because the far desk's words for those would
    // be a protocol detail.
    internal static class PeerEndCopy
    {
        internal const string Header = "End this session";
        internal const string Tip = "Ends this session, and any background teammates it started, on the other desktop.";

        internal static string Working(string machine) => $"Ending on {Name(machine)}…";

        // "Couldn't end: <sentence>" for every code but ended.
        internal static string Failure(string code, string? why, string machine) =>
            "Couldn't end: " + Explain(code, why, machine);

        internal static string Explain(string code, string? why, string machine)
        {
            var far = Name(machine);
            var reason = string.IsNullOrWhiteSpace(why) ? null : why.Trim();

            return code switch
            {
                PeerEndCodes.NotEndable => Lead(reason) ?? "it can't be ended from here.",
                PeerEndCodes.HostingDaemon => Lead(reason) ?? "other sessions depend on it.",
                PeerEndCodes.EndFailed => Lead(reason) ?? "it was asked to stop and is still running.",
                PeerEndCodes.UnknownSession => $"{far} no longer has that session.",
                PeerEndCodes.Unsupported => $"{far} runs an older Orbweaver that can't end sessions. Update it first.",
                PeerEndCodes.BadSignature => $"{far} did not accept this desktop's signature. Pair the two again.",
                PeerEndCodes.Expired => $"the request reached {far} too late. Try again.",
                PeerEndCodes.Replayed => $"{far} had already seen that request. Try again.",
                PeerEndCodes.BadFrame => $"{far} could not read the request.",
                PeerEndCodes.NoAnswer => $"{far} didn't answer; it may need updating.",
                PeerEndCodes.LinkLost => $"the link to {far} dropped.",
                PeerEndCodes.CannotSign => "this desktop could not sign the request.",
                _ => $"{far} gave an answer this version doesn't understand ({code}).",
            };
        }

        // The far desk's sentence reads after "Couldn't end:", so its first capital comes down when the next
        // letter is lower case ("It is hosting…" becomes "it is hosting…"); an acronym or a name is left alone.
        private static string? Lead(string? sentence) =>
            sentence is { Length: > 1 } s && char.IsUpper(s[0]) && char.IsLower(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : sentence;

        private static string Name(string machine) =>
            string.IsNullOrWhiteSpace(machine) ? "the other desktop" : machine;
    }
}
