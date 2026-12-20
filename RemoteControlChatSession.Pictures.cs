using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-583: pasting pictures into a remote session's chat panel.
    //
    // The panel takes every picture paste for a remote session, so that when the far side cannot
    // take pictures the person is told why in the transcript instead of getting a path pasted as
    // text. It never refuses the message (CLAUDE.md, "A message always gets through"): the text
    // goes whatever happens to the pictures, the pictures that could not go stay in the strip,
    // and a note beside the delivered text says which and why.
    internal sealed partial class RemoteControlChatSession : IRemoteChatImages
    {
        // The panel asks before it takes a paste as a picture. True whenever the link is on and
        // has a client, not only when this session can take them: a session that cannot still
        // gets the paste caught, so the reason can be said (see the class note above).
        public bool CanSendImages => PeerLinkOn && Link() is not null;

        // For tests. Each stands in for one thing read off the link: whether the far machine
        // said ps=1, the roster's `pic` for this session, and the PICS request itself.
        internal Func<bool>? FarTakesPicturesSeam { get; set; }
        internal Func<string?>? PicFlagSeam { get; set; }
        internal Func<string, IReadOnlyList<byte[]>, Task<RemoteMirrorClient.PicturesOutcome>>? SendPicturesSeam { get; set; }

        private bool FarTakesPictures() =>
            FarTakesPicturesSeam is { } seam ? seam() : Link()?.SpeaksPictures(_remoteName) ?? false;

        private string? PicFlag() =>
            PicFlagSeam is { } seam ? seam() : RemoteControlSessions.MirrorFor(_account, _remoteName)?.Pic;

        public async Task<ChatSendOutcome> SendWithImagesAsync(string text, IReadOnlyList<string> imagePaths) =>
            (await SendPicturesAsync(text, imagePaths).ConfigureAwait(true)).Outcome;

        public async Task<ImageSendResult> SendPicturesAsync(string text, IReadOnlyList<string> imagePaths)
        {
            if (imagePaths.Count == 0)
                return new ImageSendResult(await SendAsync(text).ConfigureAwait(true), []);

            // Each case below that cannot send pictures sends the text alone, through the ordinary
            // send (which adds the bubble, and says its own reason if that fails too), and then
            // says why the pictures stayed. A message with nothing but pictures has no text to
            // send, so it is the note alone.
            var plan = RemotePictures.PlanFor(_mirroring, _isMuse, FarTakesPictures(), PicFlag());
            if (plan != RemotePictures.Plan.Send)
                return await TextAloneAsync(text, imagePaths, delivered => RemotePictures.CannotNote(plan, FarTitle, delivered)).ConfigureAwait(true);

            // The near side's own check, so nothing hopeless crosses: the count, the size of each
            // and of the whole, and that the file can still be read. The far side checks again.
            var sizes = imagePaths.Select(RemotePictures.SizeOf).ToList();
            var screen = PeerPictures.Screen(sizes.Select(s => s < 0 ? 0 : s).ToList());
            var rejected = new List<(int Index, string Code)>();
            var sent = new List<int>();
            var bytes = new List<byte[]>();
            for (var i = 0; i < imagePaths.Count; i++)
            {
                if (sizes[i] < 0) { rejected.Add((i, PeerPictures.Unreadable)); continue; }
                if (screen[i] is { } over) { rejected.Add((i, over)); continue; }

                byte[] read;
                try { read = await File.ReadAllBytesAsync(imagePaths[i]).ConfigureAwait(true); }
                catch { rejected.Add((i, PeerPictures.Unreadable)); continue; }

                sent.Add(i);
                bytes.Add(read);
            }

            if (bytes.Count == 0)
                return await TextAloneAsync(text, imagePaths, delivered => RemotePictures.RejectedNote(FarTitle, rejected, delivered)).ConfigureAwait(true);

            var caption = text.Trim();

            // The user's own turn, added before the answer like every send, with a thumbnail read
            // back from the first picture so this panel's echo does not wait on the far CLI.
            var mine = new ChatTurn { Role = ChatRole.User, Text = caption, IsComplete = true, ImageBytes = bytes[0] };
            Add(mine);

            if (!PeerLinkOn)
            {
                Note(RemoteControlOffNote);
                return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
            }

            // Marked pending after Add, never before, as SendTypedAsync does.
            _pending = mine;
            _pendingText = caption;
            _pendingAlt = null;
            _pendingAt = DateTimeOffset.Now;

            RemoteMirrorClient.PicturesOutcome outcome;
            if (SendPicturesSeam is { } seam) outcome = await seam(caption, bytes).ConfigureAwait(true);
            else if (Link() is { } client)
                outcome = await client.SendPicturesAsync(_remoteName, caption, bytes).ConfigureAwait(true);
            else
            {
                _pending = null;
                Note(NotConnectedNote);
                return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
            }

            // The far side's positions are within what was sent; this side's are within what was
            // pasted. One list, by the pasted position, so the note and the strip agree.
            foreach (var (index, code) in outcome.Rejected)
            {
                if (index >= 0 && index < sent.Count) rejected.Add((sent[index], code));
            }

            if (outcome.Error is null)
            {
                _pendingAlt = PeerPictures.TypedLine(caption, outcome.Paths);

                if (string.Equals(outcome.Via, MirrorProtocol.ViaMessage, StringComparison.Ordinal))
                    Note(DeliveredRemotelyNote(FarTitle, outcome.AgentStatus));

                if (rejected.Count > 0) Note(RemotePictures.RejectedNote(FarTitle, rejected, delivered: true));
                return new ImageSendResult(ChatSendOutcome.Sent, KeptFor(imagePaths, rejected));
            }

            // As an INPUT reads silence: the far side may well have delivered it.
            if (outcome.Error == MirrorProtocol.ErrNoReply)
            {
                Note(NoReplyNote(FarTitle));
                if (rejected.Count > 0) Note(RemotePictures.RejectedNote(FarTitle, rejected, delivered: true));
                return new ImageSendResult(ChatSendOutcome.Sent, KeptFor(imagePaths, rejected));
            }

            _pending = null;

            // The upload did not work and the far side did not get as far as the text: send the
            // text alone, by the ordinary INPUT, and name every picture that is missing. Not for
            // a refusal of the line itself (no pane, not at its prompt, replying off): the text
            // would meet the same refusal, so that is said once, with the pictures kept.
            if (RemotePictures.UploadFailed(outcome.Error))
            {
                var all = Enumerable.Range(0, imagePaths.Count).Select(i => (i, PeerPictures.Unsaved)).ToList();
                if (string.IsNullOrWhiteSpace(text))
                {
                    Note(RemotePictures.UploadFailedNote(FarTitle, all.Count, delivered: false));
                    return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
                }

                var textOutcome = await SendTypedAsync(mine, caption).ConfigureAwait(true);
                Note(RemotePictures.UploadFailedNote(FarTitle, all.Count, delivered: textOutcome == ChatSendOutcome.Sent));
                return new ImageSendResult(textOutcome, imagePaths);
            }

            if (outcome.Error == MirrorProtocol.ErrBadPicture)
            {
                Note(RemotePictures.RejectedNote(FarTitle, rejected, delivered: false));
                return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
            }

            Note(TypingRefusal(outcome.Error, FarTitle, outcome.Why));
            if (rejected.Count > 0) Note(RemotePictures.RejectedNote(FarTitle, rejected, delivered: false));
            return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
        }

        // The text alone, then the reason the pictures stayed. The pictures all stay.
        private async Task<ImageSendResult> TextAloneAsync(
            string text, IReadOnlyList<string> imagePaths, Func<bool, string> note)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                Note(note(false));
                return new ImageSendResult(ChatSendOutcome.Failed, imagePaths);
            }

            var outcome = await SendAsync(text).ConfigureAwait(true);
            Note(note(outcome == ChatSendOutcome.Sent));
            return new ImageSendResult(outcome, imagePaths);
        }

        private static IReadOnlyList<string> KeptFor(IReadOnlyList<string> imagePaths, IReadOnlyList<(int Index, string Code)> rejected) =>
            rejected.Select(r => r.Index).Distinct().Order().Select(i => imagePaths[i]).ToList();
    }

    // The decisions behind a remote paste, with no session, no link and no window.
    internal static class RemotePictures
    {
        internal enum Plan { Send, NoLiveView, Muse, TooOld, Desktop, NotSaid }

        // What to do with a paste, from what is known. First match wins, and the order is the
        // order the person would fix them in: no live view is a statement about the panel, a
        // Muse chat is its own kind of session, an old far Buddy (no ps=1) is told to update
        // before anything is said about the session, and the session's own `pic` decides last.
        internal static Plan PlanFor(bool mirroring, bool isMuse, bool farTakesPictures, string? pic) =>
            !mirroring ? Plan.NoLiveView
            : isMuse ? Plan.Muse
            : !farTakesPictures ? Plan.TooOld
            : pic == MirrorProtocol.PicYes ? Plan.Send
            : pic == MirrorProtocol.PicDesktop ? Plan.Desktop
            : Plan.NotSaid;

        // -1 for a file that cannot be read, so the near check can name it.
        internal static long SizeOf(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return -1; }
        }

        // Whether this error means the far side never reached the text, so the text can still be
        // sent by the ordinary route: the message did not arrive whole, or the far side does not
        // know the request. Everything else is a verdict about the line itself.
        internal static bool UploadFailed(string? code) =>
            code is MirrorProtocol.ErrUnsupported or MirrorProtocol.ErrBadHash or MirrorProtocol.ErrBadFrame
                or MirrorProtocol.ErrTooLarge or MirrorProtocol.ErrBusy;

        // Said beside the text, never instead of it. delivered is whether the text went.
        internal static string CannotNote(Plan plan, string far, bool delivered) =>
            CannotReason(plan, far)
            + (delivered ? " Your message was sent without them, and they're still here." : " They're still here.");

        private static string CannotReason(Plan plan, string far) => plan switch
        {
            Plan.TooOld =>
                $"Pictures weren't sent: {far}'s machine is on a version of {Brand.DisplayName} that can't take them. "
              + "Update it there and they can go.",
            Plan.Desktop =>
                $"Pictures can't be sent to {far}: it's a Claude Desktop chat, which has no way to open a file from here.",
            Plan.Muse =>
                $"Pictures can't be sent to {far}: a Muse chat doesn't take them from here.",
            Plan.NoLiveView =>
                $"Pictures weren't sent: there is no live view of {far} to send them through.",
            _ =>
                $"Pictures weren't sent: {far}'s machine doesn't say it can take them.",
        };

        // "picture 2" counts from one, in the order pasted, which is the order the strip shows.
        internal static string RejectedNote(string far, IReadOnlyList<(int Index, string Code)> rejected, bool delivered)
        {
            var which = string.Join(", ", rejected.OrderBy(r => r.Index)
                .Select(r => $"picture {r.Index + 1} ({ReasonWords(r.Code)})"));

            return delivered
                ? $"Not sent to {far}: {which}. Everything else went, and these are still here."
                : $"Nothing was sent to {far}: {which}. They're still here.";
        }

        internal static string UploadFailedNote(string far, int count, bool delivered)
        {
            var which = count == 1 ? "the picture" : $"all {count} pictures";
            return delivered
                ? $"The pictures didn't reach {far}, so only your message went. {Capital(which)} {(count == 1 ? "is" : "are")} still here."
                : $"The pictures didn't reach {far}, and nothing was sent. {Capital(which)} {(count == 1 ? "is" : "are")} still here.";
        }

        private static string Capital(string s) => char.ToUpperInvariant(s[0]) + s[1..];

        internal static string ReasonWords(string code) => code switch
        {
            PeerPictures.TooMany => $"more than {PeerPictures.MaxPictures} in one message",
            PeerPictures.TooLarge => $"over {PeerPictures.MaxPictureBytes / (1024 * 1024)} MB",
            PeerPictures.OverMessage => $"the message would pass {PeerPictures.MaxMessageBytes / (1024 * 1024)} MB",
            PeerPictures.NotPicture => "not a PNG or JPEG",
            PeerPictures.Unreadable => "couldn't be read",
            PeerPictures.Unsaved => "couldn't be saved on the other machine",
            PeerPictures.NoPictures => "that session takes none",
            _ => "not accepted"
        };
    }
}
