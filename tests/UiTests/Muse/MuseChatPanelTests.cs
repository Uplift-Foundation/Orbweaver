using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Xunit;

namespace Orbweaver.Tests.Muse;

// CB-521: the chat panel over a real MuseChatSession whose gateway is a scripted in-memory
// one, so what is asserted is what a person would see: the turns, a picture, the read-only
// note in place of the box, and a send that reaches the gateway. Nothing is sent to Muse.
[Collection("Settings")]
public class MuseChatPanelTests : IDisposable
{
    private readonly List<string> _toClean = new();
    private readonly string _media = Path.Combine(Path.GetTempPath(), "cb521-panel-" + Guid.NewGuid());

    public void Dispose()
    {
        foreach (var id in _toClean) ChatPanel.HideFor(id);
        try { Directory.Delete(_media, recursive: true); } catch { }
    }

    private sealed class Gateway(Func<MuseRequest, MuseReply> answer,
        Func<MuseRequest, CancellationToken, IAsyncEnumerable<JsonElement>>? subscribe = null) : IMuseGateway
    {
        public List<MuseRequest> Requests { get; } = new();
        public Task<MuseReply> RequestAsync(MuseRequest request, CancellationToken ct)
        { lock (Requests) Requests.Add(request); return Task.FromResult(answer(request)); }

        // A subscription is a request whose answer decides the outcome: non-2xx is the gateway
        // refusing it, 2xx yields the one confirming record. `subscribe` overrides that.
        public IAsyncEnumerable<JsonElement> SubscribeAsync(MuseRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            var reply = answer(request);
            if (subscribe != null) return subscribe(request, ct);
            if (!reply.Ok) throw new MuseGatewayException(reply.Status, null, "the request failed");
            return One();
        }

        private static async IAsyncEnumerable<JsonElement> One()
        { await Task.CompletedTask; yield return JsonDocument.Parse("{\"ok\":true}").RootElement.Clone(); }
        public static async IAsyncEnumerable<JsonElement> NoRecords() { await Task.CompletedTask; yield break; }
        public event Action<Exception?>? Closed { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MuseReply Ok(string result) =>
        new(200, [], Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":" + result + "}"));

    private static string Ev(string name, long seq, string id, string text, string extra = "") =>
        $"{{\"event_name\":\"{name}\",\"seq\":{seq},\"message_id\":\"{id}\",\"display_text\":\"{text}\"," +
        $"\"reply_to_message_id\":\"\",\"occurred_at_ms\":1795930213903{extra}}}";

    private static string History(params string[] events) =>
        "{\"has_more\":false,\"chat_events\":[" + string.Join(",", events) + "]}";

    private int _clock;
    private bool _sent;

    private Gateway Chat(bool withImage = false, bool refuse = false, Func<MuseRequest, CancellationToken, IAsyncEnumerable<JsonElement>>? subscribe = null)
    {
        var picture = withImage
            ? ",\"resources\":[{\"kind\":\"image\",\"label\":\"p\",\"mime_type\":\"image/png\",\"uri\":\"workspace/p.png\"}]" : "";
        return new Gateway(r =>
        {
            if (r.Path.StartsWith("/media/raw/")) return new MuseReply(200, [], [137, 80, 78, 71]);
            if (r.Path.StartsWith("/chat/stream")) { if (refuse) return new MuseReply(500, [], []); _sent = true; return Ok("{}"); }
            var events = new List<string> { Ev("message.user", 1, "u1", "Hello"), Ev("message.assistant", 2, "a1", "Hi there", picture) };
            if (_sent) events.Add(Ev("message.assistant", 3, "a2", "Got it"));
            return Ok(History([.. events]));
        }, subscribe);
    }

    private MuseChatSession Make(Gateway gw, bool reply)
    {
        var s = new MuseChatSession("muse:main", "Muse", () => gw, () => reply, () => "0123456789abcdef", _media,
            now: () => DateTime.UtcNow.AddSeconds(_clock),
            delay: (d, ct) => { _clock += (int)d.TotalSeconds; return Task.CompletedTask; },
            post: a => a());
        _toClean.Add(s.SessionId);
        return s;
    }

    private static void Flush() => Dispatcher.UIThread.RunJobs();
    private static void FlushRender() { Flush(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Flush(); }

    private static ChatPanel Open(IRemoteChatSession s)
    {
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), s);
        FlushRender();
        return ChatPanelTestAccess.Instance!;
    }

    private static async Task Loaded(MuseChatSession s) { await s.LoadInitialAsync(CancellationToken.None); FlushRender(); }

    private static TextBox InputOf(ChatPanel p) => p.FindControl<TextBox>("Input")!;

    private static void PressEnter(TextBox input)
    {
        input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Flush();
    }

    [AvaloniaFact]
    public async Task The_history_appears_as_turns_with_the_picture_downloaded_once()
    {
        var gw = Chat(withImage: true);
        var s = Make(gw, reply: true);
        var panel = Open(s);
        await Loaded(s);

        Assert.Equal(2, s.History.Count);
        Assert.Equal(2, panel.FindControl<ItemsControl>("Turns")!.ItemsPanelRoot!.Children.Count);
        Assert.NotNull(s.History[1].ImageUrl);
        Assert.True(File.Exists(s.History[1].ImageUrl));
        Assert.Equal(1, gw.Requests.Count(r => r.Path.StartsWith("/media/raw/")));
    }

    [AvaloniaFact]
    public async Task With_replying_off_the_box_is_replaced_by_the_note_and_nothing_can_be_sent()
    {
        var gw = Chat();
        var s = Make(gw, reply: false);
        var panel = Open(s);
        await Loaded(s);

        Assert.False(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.True(panel.FindControl<Control>("ReadOnlyBox")!.IsVisible);
        Assert.Contains("Replying from Orbweaver is off", panel.FindControl<TextBlock>("ReadOnlyNote")!.Text);
        Assert.DoesNotContain(gw.Requests, r => r.Path.StartsWith("/chat/stream"));
    }

    [AvaloniaFact]
    public async Task A_send_clears_the_box_reaches_the_gateway_and_the_reply_arrives_as_a_turn()
    {
        var gw = Chat();
        var s = Make(gw, reply: true);
        var panel = Open(s);
        await Loaded(s);
        Assert.True(panel.FindControl<Control>("ComposerRow")!.IsVisible);

        var input = InputOf(panel);
        input.Text = "Remember the milk";
        PressEnter(input);
        await s.Waiting!;
        FlushRender();

        Assert.Equal("", input.Text ?? "");
        Assert.Contains(gw.Requests, r => r.Path == "/chat/stream");
        Assert.Equal(["Hello", "Hi there", "Remember the milk", "Got it"], s.History.Select(t => t.Text));
    }

    [AvaloniaFact]
    public void A_task_panel_is_read_only_and_says_what_it_shows()
    {
        var gw = new Gateway(_ => Ok("{\"runs\":[{\"scheduled_for_utc\":1795930213,\"status\":\"completed\",\"result_summary\":\"done\"}]}"));
        var s = new MuseTaskRunsSession("muse:task:j", "Digest", () => gw, post: a => a());
        _toClean.Add(s.SessionId);
        var panel = Open(s);
        s.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
        FlushRender();

        Assert.False(panel.FindControl<Control>("ComposerRow")!.IsVisible);
        Assert.Contains("recent runs", panel.FindControl<TextBlock>("ReadOnlyNote")!.Text);
        Assert.Single(s.History);
    }

    private static async Task Type(ChatPanel panel, MuseChatSession s, string text)
    {
        var input = InputOf(panel);
        input.Text = text;
        PressEnter(input);
        if (s.Waiting != null) await s.Waiting;
        await Task.Yield();
        FlushRender();
    }

    [AvaloniaFact]
    public async Task A_refused_send_keeps_the_words_in_the_box_and_says_so()
    {
        var gw = Chat(refuse: true);
        var s = Make(gw, reply: true);
        var panel = Open(s);
        await Loaded(s);
        await Type(panel, s, "Remember the milk");

        Assert.Equal("Remember the milk", InputOf(panel).Text);
        Assert.Equal("Muse did not accept the message.", s.History.Last().Text);
        Assert.DoesNotContain(s.History, t => t.Text == "Remember the milk");
    }

    [AvaloniaFact]
    public async Task A_send_muse_does_not_confirm_clears_the_box_and_warns_before_any_resend()
    {
        var gw = Chat(subscribe: (r, ct) => Gateway.NoRecords());
        var s = Make(gw, reply: true);
        var panel = Open(s);
        await Loaded(s);
        await Type(panel, s, "Remember the milk");

        Assert.Equal("", InputOf(panel).Text ?? "");
        Assert.Contains(s.History, t => t.Text == "Remember the milk");
        Assert.Contains(s.History, t => t.Text == MuseChatSession.UnconfirmedNote);
        Assert.Equal(1, gw.Requests.Count(r => r.Path == "/chat/stream"));   // never retried by itself
    }

    [AvaloniaFact]
    public async Task A_send_cancelled_before_it_was_confirmed_keeps_the_words_and_is_not_reported_sent()
    {
        MuseChatSession? s = null;
        var gw = Chat(subscribe: (r, ct) => { s!.Cancel(); return Gateway.NoRecords(); });
        s = Make(gw, reply: true);
        var panel = Open(s);
        await Loaded(s);
        await Type(panel, s, "Remember the milk");

        Assert.Equal("Remember the milk", InputOf(panel).Text);
        Assert.Contains("Cancelled", s.History.Last().Text);
        Assert.DoesNotContain(s.History, t => t.Text == MuseChatSession.UnconfirmedNote);
        Assert.Null(s.Waiting);
    }
}
