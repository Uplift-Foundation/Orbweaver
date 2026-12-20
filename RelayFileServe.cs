namespace Orbweaver
{
    // CB-363 (frames-v24): steps 5 to 10 of a phone's file_request, pure over PeerFileEnv so a fake filesystem can
    // drive every refusal. Steps 1 to 4 (rate, shape, session, one batch per phone) are RelayRemote's, because they
    // need the phone and the roster, not the disk.
    //
    // One policy decides for every path a file leaves this machine by: the scope is PeerFileRules', the same answer
    // the peer link's FILE gives (the phone's browse roots plus the session's own folder, minus system folders,
    // canonicalised HERE so `..`, a link out of a root and an 8.3 name are judged where they really point), and what
    // may be opened is FileLinkPolicy's, the same verdict a click on the desk reaches. The peer link leaves the
    // second half to the near side, which runs FileLinkPolicy before launching; a phone hands the bytes to a viewer,
    // so the desk runs it here and an executable or non-allowlisted file never produces a window.
    //
    // Every batch runs every check again: the desk holds nothing between batches, so a file that left scope or
    // turned executable halfway through a transfer is refused on the next pull.
    internal sealed record RelayFileOutcome(string? Err, string? Why, bool Same, string Stamp, long Total, long From, byte[]? Bytes)
    {
        internal static RelayFileOutcome Refused(string code, string? why = null) => new(code, why, false, "", 0, 0, null);
    }

    internal static class RelayFileServe
    {
        // maxBytes is the contract's max_file_bytes. It equals the peer link's cap today, so PeerFileRules' own
        // too_large answers first; it is a parameter so the phone's number can drop on its own (the lead's 20 MB
        // fallback if QA's 50 MB measurement is unbearable) and so that arm is tested rather than assumed.
        internal static RelayFileOutcome Serve(string reference, string path, long fromByte, string? stamp, string? sessionCwd, PeerFileEnv env,
            long maxBytes = FileFrames.MaxBytes)
        {
            // 5 to 7: forbidden_path, not_found, too_large. `have` only on a first batch: a later one is "continue
            // this version", never "I hold it".
            var decision = PeerFileRules.Decide(path, fromByte == 0 ? stamp : null, sessionCwd, env);
            if (decision.Err is { } err) return RelayFileOutcome.Refused(err);

            // PeerFileRules' cap is the peer link's; the contract's own number is the one a phone is held to.
            var stat = decision.Stat;
            if (stat.Size > maxBytes) return RelayFileOutcome.Refused(FileFrames.TooLarge);

            // 8: what the desk would do with a click on it. The canonical path is the link's final target (Decide has
            // resolved every link), so both the name the phone asked for and where it really goes must be on the list.
            if (FileLink.FromDecodedPath(path) is not { } link) return RelayFileOutcome.Refused(RelayReplies.ForbiddenPath);
            var canonical = decision.Canonical!;
            var facts = new FileFacts(Exists: true, IsDirectory: false, Executable: stat.Exec, Target: canonical);
            var verdict = FileLinkPolicy.Decide(link, facts, env.Fs.IsWindows);
            if (verdict.Action != FileLinkAction.Open) return RelayFileOutcome.Refused(FileFrames.NotOpenable, WhyFor(link, facts, verdict));

            var current = MirrorProtocol.FileStamp(stat.MtimeMs, stat.Size);

            // file_same is decided only now, after scope and policy, so a cached copy of a file that has since left
            // scope or turned executable is refused rather than blessed.
            if (decision.Same) return new RelayFileOutcome(null, null, true, current, stat.Size, 0, null);

            // 9: a later batch continues the version it started on, and only inside it.
            if (fromByte > 0 && (stamp != current || fromByte >= stat.Size)) return RelayFileOutcome.Refused(FileFrames.Changed);

            // 10: the batch.
            var plan = FileFrames.Plan(reference, current, stat.Size, fromByte);
            var want = plan.Sum(w => w.Count);
            var bytes = ReadRange(canonical, stat, fromByte, want, env);
            return bytes is null
                ? RelayFileOutcome.Refused(RelayReplies.Unreadable)
                : new RelayFileOutcome(null, null, false, current, stat.Size, fromByte, bytes);
        }

        // One of the contract's three sentences. The policy's own reasons are written for a desk, where the file is
        // shown in Finder; a phone shows nothing, so it gets its own words.
        internal static string WhyFor(FileLink link, FileFacts facts, FileLinkVerdict verdict)
        {
            if (verdict.Action == FileLinkAction.Reveal && facts.Executable) return FileFrames.ExecutableWhy;
            if (verdict.Action == FileLinkAction.Reveal
                && (!FileLinkPolicy.IsAllowedExtension(link.Path) || (facts.Target is { } t && !FileLinkPolicy.IsAllowedExtension(t))))
                return FileFrames.KindWhy;
            return FileFrames.OtherWhy;
        }

        // PeerFileRules.Read's two guards, for a range: after opening, the canonical path must not have moved (a
        // component swapped for a link between the check and the open), and the open file must still be exactly the
        // stat's length, so a file rewritten or truncated under a batch is not sent half-right. Then exactly `count`
        // bytes from `from`, or nothing.
        internal static byte[]? ReadRange(string canonical, PeerFileStat stat, long from, int count, PeerFileEnv env)
        {
            try
            {
                using var stream = env.Files.Open(canonical);
                if (stream is null) return null;

                if (BrowseRules.Canonical(env.Fs, canonical) is not { } again || !BrowseRules.SamePath(again, canonical, env.Fs))
                    return null;
                if (stream.Length != stat.Size) return null;

                stream.Seek(from, SeekOrigin.Begin);
                var buffer = new byte[count];
                var got = 0;
                while (got < count)
                {
                    var n = stream.Read(buffer, got, count - got);
                    if (n == 0) return null;
                    got += n;
                }
                return buffer;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
