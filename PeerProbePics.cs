using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-583: the decisions of `peer-probe ... pics <session-name> [--text <caption>] <file>...`.
    //
    // **It exists because nothing may type or click on the MacBook**, and a paste into a chat panel
    // is a click. It does what the panel does after the paste, with the same pure decisions: it
    // asks RemotePictures.PlanFor what a paste to this session means, screens the files with
    // PeerPictures.Screen, sends through the shipped RemoteMirrorClient.SendPicturesAsync, and
    // when the far side cannot take pictures sends the text alone the way the panel does. It
    // re-implements no protocol, and it never sends a PICS to a far Buddy that did not say ps=1,
    // so the old-build negative control shows `plan=too_old` and `pics_sent=no`.
    //
    // Prints key=value lines a script can grep. The files' contents and the caption are never
    // printed (a probe's output is pasted into tickets); the far paths are, because QA checks the
    // bytes on that disk with the sha256 the probe prints for each file it sent.
    internal static class PeerProbePics
    {
        internal const string Usage =
            "pics <session-name> [--text <caption>] <file>...\n" +
            "  does what the chat panel does after a paste: sends the caption and the files (PNG or\n" +
            "  JPEG) to the session, or, when that machine cannot take pictures, the caption alone.\n" +
            "  Prints plan= (send, too_old, desktop, ...), the outcome, which pictures were refused\n" +
            "  and why, the far paths and each sent file's sha256. Exit 0 if anything was delivered.";

        internal readonly record struct Request(string Session, string Text, IReadOnlyList<string> Files);

        // Arguments after "pics". A null request is a usage error, with the reason.
        internal static (Request? Request, string? Error) Parse(IReadOnlyList<string> args)
        {
            var positional = new List<string>();
            var text = "";

            for (var i = 0; i < args.Count; i++)
            {
                if (args[i] == "--text")
                {
                    if (i + 1 >= args.Count) return (null, "--text needs a value");
                    text = args[++i];
                }
                else if (args[i].StartsWith("--", StringComparison.Ordinal)) return (null, $"unknown option {args[i]}");
                else positional.Add(args[i]);
            }

            if (positional.Count < 2) return (null, "pics takes a session name and at least one file");
            return (new Request(positional[0], text, positional.Skip(1).ToList()), null);
        }

        // What the probe needs from the link and the disk, as seams so each arm is a unit case.
        internal readonly record struct Seams(
            bool FarTakesPictures,
            string? Pic,
            Func<string, long> SizeOf,
            Func<string, Task<byte[]>> Read,
            Func<string, IReadOnlyList<byte[]>, Task<RemoteMirrorClient.PicturesOutcome>> SendPictures,
            Func<string, Task<RemoteMirrorClient.InputOutcome>> SendText);

        internal static string PlanWord(RemotePictures.Plan plan) => plan switch
        {
            RemotePictures.Plan.Send => "send",
            RemotePictures.Plan.TooOld => "too_old",
            RemotePictures.Plan.Desktop => "desktop",
            RemotePictures.Plan.Muse => "muse",
            RemotePictures.Plan.NoLiveView => "no_live_view",
            _ => "not_said"
        };

        internal static async Task<int> RunAsync(Seams seams, Request request, Action<string> say)
        {
            var plan = RemotePictures.PlanFor(mirroring: true, isMuse: false, seams.FarTakesPictures, seams.Pic);
            say($"plan={PlanWord(plan)}");

            if (plan != RemotePictures.Plan.Send)
            {
                // The panel's own answer: the caption alone, and the pictures stay with the person.
                say("pics_sent=no");
                say(RemotePictures.CannotNote(plan, request.Session, delivered: request.Text.Trim().Length > 0)
                    .Replace('\n', ' ').Insert(0, "note="));
                return await SendTextAloneAsync(seams, request, say);
            }

            var sizes = request.Files.Select(seams.SizeOf).ToList();
            var screen = PeerPictures.Screen(sizes.Select(s => Math.Max(s, 0)).ToList());
            var sent = new List<int>();
            var bytes = new List<byte[]>();
            var refused = new List<(int Index, string Code)>();
            for (var i = 0; i < request.Files.Count; i++)
            {
                if (sizes[i] < 0) { refused.Add((i, PeerPictures.Unreadable)); continue; }
                if (screen[i] is { } over) { refused.Add((i, over)); continue; }

                byte[] read;
                try { read = await seams.Read(request.Files[i]); }
                catch { refused.Add((i, PeerPictures.Unreadable)); continue; }

                sent.Add(i);
                bytes.Add(read);
                say($"file{i + 1}_sha256={PeerProbeFile.Sha256(read)}");
            }

            if (bytes.Count == 0)
            {
                say("pics_sent=no");
                say($"refused={PeerPictures.EncodeRejected(refused)}");
                return await SendTextAloneAsync(seams, request, say);
            }

            say("pics_sent=yes");
            var outcome = await seams.SendPictures(request.Text.Trim(), bytes);

            foreach (var (index, code) in outcome.Rejected)
                if (index >= 0 && index < sent.Count) refused.Add((sent[index], code));

            if (refused.Count > 0) say($"refused={PeerPictures.EncodeRejected(refused.OrderBy(r => r.Index).ToList())}");

            if (outcome.Error is not null)
            {
                say("outcome=err");
                say($"code={outcome.Error}");
                if (outcome.Why is not null) say($"reason={outcome.Why}");
                return 1;
            }

            say("outcome=ok");
            say($"via={outcome.Via ?? MirrorProtocol.ViaTyped}");
            for (var i = 0; i < outcome.Paths.Count; i++) say($"path{i + 1}={outcome.Paths[i]}");
            return 0;
        }

        private static async Task<int> SendTextAloneAsync(Seams seams, Request request, Action<string> say)
        {
            if (request.Text.Trim().Length == 0)
            {
                say("text_sent=no");
                return 1;
            }

            var text = await seams.SendText(request.Text.Trim());
            if (text.Error is not null)
            {
                say("text_sent=no");
                say($"code={text.Error}");
                return 1;
            }

            say("text_sent=yes");
            say($"via={text.Via ?? MirrorProtocol.ViaTyped}");
            return 0;
        }
    }
}
