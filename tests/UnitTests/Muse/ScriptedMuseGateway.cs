using System.Text;
using System.Text.Json;

namespace Orbweaver.Tests;

// An IMuseGateway whose answers are a function of the request, for the chat
// panel tests. Records every request so a test can say what was NOT sent.
internal sealed class ScriptedMuseGateway : IMuseGateway
{
    private readonly Func<MuseRequest, MuseReply> _answer;
    private readonly Func<MuseRequest, CancellationToken, IAsyncEnumerable<JsonElement>>? _subscribe;
    public List<MuseRequest> Requests { get; } = new();

    public ScriptedMuseGateway(Func<MuseRequest, MuseReply> answer,
        Func<MuseRequest, CancellationToken, IAsyncEnumerable<JsonElement>>? subscribe = null)
    {
        _answer = answer;
        _subscribe = subscribe;
    }

    public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Requests) Requests.Add(request);
        return Task.FromResult(_answer(request));
    }

    // By default a subscription is a request whose answer decides the outcome: a non-2xx
    // reply is the gateway refusing it (MuseGatewayException), a 2xx is a stream that
    // yields one record, the confirmation. NoRecords is the quiet empty end.
    public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        if (_subscribe != null) return _subscribe(request, ct);
        var reply = _answer(request);
        if (!reply.Ok) throw new MuseGatewayException(reply.Status, null, "the request failed");
        return One("{\"ok\":true}");
    }

    public static async IAsyncEnumerable<JsonElement> NoRecords() { await Task.CompletedTask; yield break; }

    public static async IAsyncEnumerable<JsonElement> One(string json)
    {
        await Task.CompletedTask;
        yield return JsonDocument.Parse(json).RootElement.Clone();
    }

    public event Action<Exception?>? Closed { add { } remove { } }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public int Count(string pathPrefix) { lock (Requests) return Requests.Count(r => r.Path.StartsWith(pathPrefix, StringComparison.Ordinal)); }

    public static MuseReply Ok(string resultJson) =>
        new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + resultJson + "}"));

    public static MuseReply Raw(byte[] body) => new(200, [], body);
    public static MuseReply Failed(int status = 500) => new(status, [], Encoding.UTF8.GetBytes("{\"ok\":false}"));

    public static string Ev(string name, long seq, string id, string text = "hi", string replyTo = "", string extra = "") =>
        $"{{\"event_name\":\"{name}\",\"seq\":{seq},\"message_id\":\"{id}\",\"display_text\":\"{text}\"," +
        $"\"reply_to_message_id\":\"{replyTo}\",\"occurred_at_ms\":1795930213903{extra}}}";

    public static string History(bool more, params string[] events) =>
        "{\"has_more\":" + (more ? "true" : "false") + ",\"chat_events\":[" + string.Join(",", events) + "]}";
}
