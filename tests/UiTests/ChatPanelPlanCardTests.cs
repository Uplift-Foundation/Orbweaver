using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Orbweaver.Tests;
using Xunit;

namespace Orbweaver.UiTests;

// CB-429: the plan-approval card shows the plan above the options, collapsed with a link
// to show it whole, and says where to read it when the far side had none. The options
// still press.
[Collection("Settings")]
public class ChatPanelPlanCardTests : IDisposable
{
    private readonly List<string> _toClean = new();

    public void Dispose()
    {
        foreach (var id in _toClean) ChatPanel.HideFor(id);
        Flush();
    }

    private static void Flush()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class PromptSession : IRemoteChatSession, IRemoteChatPrompts
    {
        public string SessionId { get; } = "plan-card-" + Guid.NewGuid();
        public string DisplayName => "Prompt";
        public RemoteChatState State => RemoteChatState.Connected;
        public IReadOnlyList<ChatTurn> History { get; } = new List<ChatTurn>();
        public event Action<ChatTurn>? TurnAdded { add { } remove { } }
        public event Action<ChatTurn>? TurnUpdated { add { } remove { } }
        public event Action<RemoteChatState>? StateChanged { add { } remove { } }
        public Task<ChatSendOutcome> SendAsync(string text) => Task.FromResult(ChatSendOutcome.Sent);
        public void Cancel() { }

        public ChatPrompt? Prompt { get; private set; }
        public event Action? PromptChanged;
        public List<ChatPromptOption> Answered { get; } = new();

        public void Show(ChatPrompt? prompt)
        {
            Prompt = prompt;
            PromptChanged?.Invoke();
        }

        public Task AnswerAsync(ChatPromptOption option)
        {
            Answered.Add(option);
            return Task.CompletedTask;
        }

        public void AnswerElsewhere() { }
    }

    private static ChatPrompt Plan(string? plan, string? note = null) =>
        new("Claude has written up a plan and is ready to execute. Would you like to proceed?",
            new[] { new ChatPromptOption("1", "Yes, and use auto mode"), new ChatPromptOption("2", "Yes, manually approve edits") },
            PlanApproval: true, Plan: plan, PlanNote: note);

    private (ChatPanel Panel, PromptSession Session) Open(ChatPrompt prompt)
    {
        var session = new PromptSession();
        _toClean.Add(session.SessionId);
        ChatPanel.OpenFor(new OrbWindow(Guid.NewGuid().ToString()), session);
        Flush();
        session.Show(prompt);
        Flush();
        return (ChatPanelTestAccess.Instance!, session);
    }

    private static Border Card(ChatPanel p) => p.FindControl<Border>("PromptPlanCard")!;
    private static TextBlock PlanText(ChatPanel p) => p.FindControl<TextBlock>("PromptPlan")!;
    private static ScrollViewer PlanScroll(ChatPanel p) => p.FindControl<ScrollViewer>("PromptPlanScroll")!;
    private static TextBlock Toggle(ChatPanel p) => p.FindControl<TextBlock>("PromptPlanToggle")!;

    private static void Press(Control target, ChatPanel panel)
    {
        var at = target.TranslatePoint(new Point(2, 2), panel) ?? new Point(2, 2);
        target.RaiseEvent(new PointerPressedEventArgs(
            target, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true), panel, at, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None, 1));
    }

    [AvaloniaFact]
    public void ThePlanIsShownCollapsedAndOpensWhole()
    {
        var plan = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"{i}. step {i}"));
        var (panel, _) = Open(Plan(plan));

        Assert.True(Card(panel).IsVisible);
        Assert.Equal(plan, PlanText(panel).Text);
        Assert.Equal(72, PlanScroll(panel).MaxHeight);
        Assert.Equal("Show full plan", Toggle(panel).Text);

        Press(Toggle(panel), panel);
        Flush();
        Assert.True(double.IsPositiveInfinity(PlanScroll(panel).MaxHeight));
        Assert.Equal("Show less", Toggle(panel).Text);

        Press(Toggle(panel), panel);
        Flush();
        Assert.Equal(72, PlanScroll(panel).MaxHeight);
    }

    [AvaloniaFact]
    public void WithNoPlanTheCardSaysWhereToReadIt()
    {
        var (panel, _) = Open(Plan(null, "Plan not available here; read it on mini"));

        Assert.True(Card(panel).IsVisible);
        Assert.Equal("Plan not available here; read it on mini", PlanText(panel).Text);
        Assert.False(Toggle(panel).IsVisible);
    }

    [AvaloniaFact]
    public void AnOrdinaryPromptShowsNoPlanCard()
    {
        var (panel, session) = Open(Plan("x"));
        session.Show(new ChatPrompt("Allow?", new[] { new ChatPromptOption("1", "Yes") }));
        Flush();

        Assert.False(Card(panel).IsVisible);
    }

    [AvaloniaFact]
    public void TheOptionsStillPressWithThePlanShown()
    {
        var (panel, session) = Open(Plan("1. do it"));

        var option = ((Control)panel.FindControl<ItemsControl>("PromptOptions")!.ItemsPanelRoot!.Children[1])
            .GetVisualDescendants().OfType<Border>().First();
        Press(option, panel);
        Flush();
        // Armed activation is off for a permission-style prompt: the press answers.
        Assert.Equal("2", session.Answered.Single().Key);
    }
}
