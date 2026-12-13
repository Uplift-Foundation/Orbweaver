namespace Orbweaver
{
    // The decisions of `peer-probe ... prompt <session>` (CB-373): what it asks,
    // what a poll prints and what the exit code says. Pure and seam-driven, so
    // each arm is a unit case; the tool only wires the shipped RemoteMirrorClient
    // into it.
    //
    // **Why it exists.** A pending AskUserQuestion on the far machine was never
    // offered to the panel: the far side answered PROMPT with no-prompt while the
    // roster said `generating`. Tests drove the parser, the hooks and the host/peer
    // round trip in one process; what had never run was a real PROMPT over the real
    // link between two machines. This puts one on a terminal. It prints the roster
    // entry first, because the near panel only asks while that says `waiting`
    // (prompt-skip not-waiting), then calls the shipped FetchPromptAsync and prints
    // exactly what came back. It re-implements no protocol.
    internal static class PeerProbePrompt
    {
        internal const int PollSeconds = 2;

        internal const string Usage =
            "prompt <session-name> [--watch <seconds>]\n" +
            "  prints the session's roster entry (status=), then asks the far machine for the dialog it\n" +
            "  is showing and prints the question, the options and the fingerprint, or error=<code>.\n" +
            "  --watch repeats every 2 s for that many seconds, so it can be left running while a dialog\n" +
            "  is raised. Exit 0 if any poll returned a prompt, 1 if none did.";

        internal readonly record struct Request(string Session, int WatchSeconds);

        // Arguments after "prompt". A null request is a usage error, with the reason.
        internal static (Request? Request, string? Error) Parse(IReadOnlyList<string> args)
        {
            string? session = null;
            var watch = 0;

            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--watch")
                {
                    if (i + 1 >= args.Count || !int.TryParse(args[i + 1], out watch) || watch < 0)
                        return (null, "--watch needs a number of seconds");
                    i++;
                }
                else if (args[i].StartsWith("--", StringComparison.Ordinal)) return (null, $"unknown option {args[i]}");
                else if (session is not null) return (null, "prompt takes one session name");
                else session = args[i];
            }

            return string.IsNullOrWhiteSpace(session)
                ? (null, "prompt needs a session name")
                : (new Request(session, watch), null);
        }

        // One poll's lines: the question, each option, the fingerprint; or the code.
        internal static IReadOnlyList<string> Describe(RemoteMirrorClient.PromptOutcome outcome)
        {
            if (outcome.Prompt is not { } prompt) return [$"error={outcome.Error ?? MirrorProtocol.ErrNoReply}"];

            // WireOption carries a key and a label only: option descriptions do not cross the link, so
            // none can be printed here (the far parser folds what it keeps into the label).
            var lines = new List<string> { $"question={prompt.Title}" };
            lines.AddRange(prompt.Options.Select(o => $"  option {o.Key}: {o.Label}"));
            if (prompt.Tabs is { Count: > 0 } tabs)
                lines.Add("tabs=" + string.Join(" | ", tabs.Select(t => $"{t.Name} ({t.State})")));
            lines.Add($"fingerprint={prompt.Fingerprint}");
            return lines;
        }

        internal readonly record struct Seams(
            Func<Task<string>> Roster,
            Func<Task<RemoteMirrorClient.PromptOutcome>> Fetch,
            Func<TimeSpan, Task> Pause,
            Func<IReadOnlyList<string>> Offered);

        // When the far side says it has no such session, the argument was probably not a roster title.
        internal static string NoSessionHint(IReadOnlyList<string> offered) =>
            offered.Count == 0
                ? "the far roster offers no sessions"
                : "the argument is the roster title; offered: " + string.Join(", ", offered);

        // Roster line then PROMPT, once or on a 2 s cadence for the watch window.
        internal static async Task<int> RunAsync(Seams seams, Request request, Action<string> say)
        {
            var polls = 1 + request.WatchSeconds / PollSeconds;
            var got = false;

            for (var i = 0; i < polls; i++)
            {
                if (i > 0) await seams.Pause(TimeSpan.FromSeconds(PollSeconds));

                say($"[{i + 1}/{polls}] {await seams.Roster()}");
                var outcome = await seams.Fetch();
                foreach (var line in Describe(outcome)) say(line);
                if (outcome.Error == MirrorProtocol.ErrNoSession) say(NoSessionHint(seams.Offered()));
                got |= outcome.Prompt is not null;
            }

            return got ? 0 : 1;
        }
    }
}
