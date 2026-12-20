using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbweaver
{
    // CB-521 round 2: the one send-and-confirm rule for Muse, moved out of MuseChatSession.SendAsync so the
    // desktop panel, a phone over the relay and a remote Buddy over the peer link all run the same code and
    // none of them can drift from the others on what "confirmed" means.
    //
    // The rule: nothing is sent unless replying is on (asked now, through the same Func the panel uses) and the
    // gateway is open and the chat's current newest seq can be read first, since without that baseline the
    // reply cannot be told from an older message. Then chat.stream is sent as a subscription and read for its
    // first record, which is Muse taking the message. No record, our own confirm timeout, or a transport
    // failure after the write began means the write may have landed: Unconfirmed, never retried and never
    // reported as refused. A non-2xx answer or a too-long message is Refused, since nothing was written.
    internal static class MuseSend
    {
        internal const string OffNote = "Replying from Orbweaver is switched off in Settings.";
        internal const string NotConnectedNote = "Muse is not connected.";
        internal const string NoBaselineNote = "Could not read Muse's chat first, so nothing was sent.";
        internal const string RefusedNote = "Muse did not accept the message.";
        internal const string TooLongNote = "That message is too long to send. Nothing was sent.";
        internal const string CancelledNote = "Cancelled. It may already have been sent, check before resending.";
        internal const string UnconfirmedNote = "Muse did not confirm it got that message. Check the conversation before sending it again.";

        internal enum Kind { Sent, Refused, Unconfirmed }

        // Note is the desk's sentence for a Refused result (and for an Unconfirmed one, UnconfirmedNote).
        // SentId is the id Muse gave the message when its first record carried one. Baseline is the newest seq
        // read before sending, which the reply rule compares against.
        internal sealed record Result(Kind Outcome, string? Note, string? SentId, long Baseline, IMuseGateway? Gateway = null);

        // `begin` is called once the early refusals are past, and returns the attempt's cancellation source: the
        // panel cancels its previous wait and starts a fresh one there, so a refused send leaves a running wait
        // alone. Cancelling that source is the user's own Cancel, which is neither "sent" nor "unconfirmed".
        internal static async Task<Result> RunAsync(
            Func<IMuseGateway?> gateway, string? museSession, string text, Func<bool> replyEnabled,
            Func<string> nodeId, TimeSpan confirmWithin, Func<CancellationTokenSource> begin)
        {
            if (!replyEnabled()) return Refused(OffNote);
            if (gateway() is not { } gw) return Refused(NotConnectedNote);
            var cts = begin();

            long baseline;
            try
            {
                var result = (await gw.RequestAsync(MuseRoutes.ChatHistory(museSession, 20), cts.Token)).Result();
                baseline = MuseHistory.NewestSeq(MuseHistory.Parse(result, out _));
            }
            catch (Exception)
            {
                return Refused(NoBaselineNote);
            }

            string? sentId = null;
            var unconfirmed = false;
            try
            {
                var node = nodeId();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                linked.CancelAfter(confirmWithin);
                try
                {
                    // chat.stream is sent as a subscription and read for its first record, then cancelled: the
                    // reply is read from chat.history, not from here. A stream that ends with none (its own
                    // token, a reset, an empty end) confirms nothing: SubscribeAsync ends quietly in each of
                    // those, so zero records is counted rather than waiting for an exception that never comes.
                    var records = 0;
                    await foreach (var record in gw.SubscribeAsync(MuseRoutes.ChatStream(museSession, text, node), linked.Token))
                    {
                        records++;
                        sentId = MessageIdOf(record);
                        break;
                    }
                    // The user's own Cancel is never "sent" and never "unconfirmed".
                    if (records == 0 && cts.IsCancellationRequested) return Refused(CancelledNote);
                    if (records == 0) unconfirmed = true;
                }
                catch (OperationCanceledException) when (!cts.IsCancellationRequested)
                {
                    unconfirmed = true;   // our own confirm timeout: the write may have landed
                }
            }
            catch (OperationCanceledException) { return Refused(CancelledNote); }
            catch (MuseGatewayException)
            {
                // The server answered with a non-2xx status, so it did not take the message. A reset does NOT
                // land here: in a subscription a reset ends the sequence quietly, which is the zero-record case
                // above, and it is reported as unconfirmed.
                return Refused(RefusedNote);
            }
            catch (ArgumentException)
            {
                // Thrown before anything is written (a message too long for one frame).
                return Refused(TooLongNote);
            }
            catch (Exception)
            {
                // A dropped socket or a transport failure after the write started: it may have landed, so it is
                // not retried and not reported as refused.
                unconfirmed = true;
            }

            return unconfirmed
                ? new Result(Kind.Unconfirmed, UnconfirmedNote, sentId, baseline, gw)
                : new Result(Kind.Sent, null, sentId, baseline, gw);
        }

        private static Result Refused(string note) => new(Kind.Refused, note, null, 0);

        // The id of the message just sent, from whichever shape the record carries it in: at the top level, in
        // its payload, or in a result.
        internal static string? MessageIdOf(JsonElement record)
        {
            if (record.ValueKind != JsonValueKind.Object) return null;
            foreach (var holder in new[] { record, Child(record, "payload"), Child(record, "result") })
                if (holder.ValueKind == JsonValueKind.Object
                    && holder.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { Length: > 0 } s)
                    return s;
            return null;
        }

        private static JsonElement Child(JsonElement e, string name) =>
            e.TryGetProperty(name, out var c) ? c : default;
    }
}
