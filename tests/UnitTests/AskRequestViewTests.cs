using Orbweaver;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-560 slice C: one reading of a hook-reported request for the panel and the wire, and the
// one procedure that turns a click or a peer's ANSWER frame into an AskAnswer.
public class AskRequestViewTests
{
    // ---- AskPromptView ----

    [Fact]
    public void AnApprovalShowsTheToolInputUnderItsTitle()
    {
        var shown = AskPromptView.Display(AskSliceCFixtures.Approval(preview: new[] { "rm -rf build", "cwd /src" }));

        Assert.Equal("Bash\nrm -rf build\ncwd /src", shown.Title);
    }

    [Fact]
    public void APreviewLineTheTitleAlreadyCarriesIsNotRepeated()
    {
        var shown = AskPromptView.Display(AskSliceCFixtures.Approval(title: "Run: rm -rf build", preview: new[] { "rm -rf build", " ", "cwd /src" }));

        Assert.Equal("Run: rm -rf build\ncwd /src", shown.Title);
    }

    [Fact]
    public void NothingToAddLeavesThePromptAsItWas()
    {
        var request = AskSliceCFixtures.Approval(title: "rm -rf build", preview: new[] { "rm -rf build" });
        Assert.Equal(request.Prompt.Title, AskPromptView.Display(request).Title);
        Assert.Equal([.. request.Prompt.Options, new ChatPromptOption(AskFormView.DismissKey, "Dismiss")], AskPromptView.Display(request).Options);
        var bare = AskSliceCFixtures.Approval(preview: Array.Empty<string>());
        Assert.Equal(bare.Prompt.Title, AskPromptView.Display(bare).Title);
    }

    [Fact]
    public void ACardWithNoOptionsAtAllStaysWithoutButtons()
    {
        var wait = AskSliceCFixtures.Approval() with { Prompt = new ChatPrompt("A teammate is waiting", []) };
        Assert.Empty(AskPromptView.Display(wait).Options);
    }

    // CB-585: every card carries a last "Dismiss" button, on the panel and on the wire.
    [Fact]
    public void EveryCardEndsWithADismissOption()
    {
        foreach (var card in new[] { AskSliceCFixtures.Approval(), AskSliceCFixtures.Question() })
            Assert.Equal(new ChatPromptOption(AskFormView.DismissKey, "Dismiss"), AskPromptView.Display(card).Options[^1]);
        Assert.Equal(AskFormView.DismissKey, MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Question()).Options[^1].Key);
    }

    [Fact]
    public void AQuestionIsShownAsItIs()
    {
        var question = AskSliceCFixtures.Question();
        Assert.Equal(question.Prompt.Title, AskPromptView.Display(question).Title);
        Assert.Equal(question.Prompt.Options, AskPromptView.Display(question).Options.SkipLast(1));
    }

    // ---- MirrorProtocol.PromptFromRequest ----

    [Fact]
    public void AQuestionGoesOutOnTheOldWireWithTheStepHashAsItsFingerprint()
    {
        var wire = MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Question(step: "step-9"));

        Assert.Equal("step-9", wire.Fingerprint);
        Assert.Equal(new[] { "1", "2", "3", AskFormView.DismissKey }, wire.Options.Select(o => o.Key));
        Assert.Equal("3", wire.FreeTextKey);
        Assert.False(wire.PlanApproval);
        // The same frame body an old build decodes: nothing new on it.
        Assert.Equal("step-9", MirrorProtocol.DecodePrompt(MirrorProtocol.EncodePrompt(wire))!.Fingerprint);
    }

    [Fact]
    public void AMultiSelectKeepsItsKindAndItsSubmitRow()
    {
        var wire = MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Question(multi: true));

        Assert.True(wire.MultiSelect);
        Assert.True(wire.HasSubmitRow);
        Assert.Null(wire.FreeTextKey);
    }

    [Fact]
    public void AnApprovalIsAPlainDialogWithItsPreviewInTheTitleAndNoCursor()
    {
        var wire = MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Approval());

        Assert.Equal("Bash\nrm -rf build", wire.Title);
        Assert.Null(wire.CursorKey);
        Assert.Empty(wire.Tabs!);
        Assert.False(wire.PlanApproval);
        Assert.Null(wire.Plan);
        Assert.Equal("h1", wire.Fingerprint);
    }

    [Fact]
    public void AnApprovalWithAPlanIsAPlanApprovalCarryingIt()
    {
        var wire = MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Approval(plan: "1. do the thing"));

        Assert.True(wire.PlanApproval);
        Assert.Equal("1. do the thing", wire.Plan);
    }

    [Fact]
    public void AnApprovalOptionTheWireWouldClipIsLeftOutNotShownCut()
    {
        var grant = "Yes, and don't ask again for " + new string('x', MirrorProtocol.MaxPromptText);
        var request = AskSliceCFixtures.Approval();
        request = request with { Prompt = request.Prompt with { Options = [.. request.Prompt.Options, new("4", grant)] } };

        var wire = MirrorProtocol.PromptFromRequest(request);

        Assert.Equal(new[] { "1", "2", "3", AskFormView.DismissKey }, wire.Options.Select(o => o.Key));
        Assert.DoesNotContain(wire.Options, o => o.Label.StartsWith("Yes, and don't"));
        // The panel on this machine still offers it whole.
        Assert.Contains(AskPromptView.Display(request).Options, o => o.Label == grant);
    }

    [Fact]
    public void AnApprovalOptionThatFitsGoesOutWhole()
    {
        var grant = "Yes, and don't ask again for git status commands in /src";
        var request = AskSliceCFixtures.Approval();
        request = request with { Prompt = request.Prompt with { Options = [.. request.Prompt.Options, new("4", grant)] } };

        Assert.Contains(MirrorProtocol.PromptFromRequest(request).Options, o => o.Label == grant);
    }

    [Fact]
    public void ATitleTheWireWouldClipSaysSoInsteadOfEndingMidCommand()
    {
        var wire = MirrorProtocol.PromptFromRequest(AskSliceCFixtures.Approval(preview: new[] { new string('y', 900) }));

        var full = AskPromptView.Display(AskSliceCFixtures.Approval(preview: new[] { new string('y', 900) })).Title;

        Assert.True(wire.Title.Length <= MirrorProtocol.MaxPromptTitle);
        var hidden = full.Length - wire.Title.Split("\n[")[0].Length;
        Assert.EndsWith($"\n[cut: {hidden:N0} more characters not shown]", wire.Title);
        Assert.Contains("more characters", wire.Title);
    }

    [Fact]
    public void ACutRequestOffersNoStandingGrantEvenWhenItsOwnLabelFitsWhereAnUncutOneKeepsIt()
    {
        var grant = "Yes, and don't ask again for git status commands in /src";
        var curly = "Yes, and don\u2019t ask again for ls";
        Orbweaver.AskRequest With(string preview)
        {
            var r = AskSliceCFixtures.Approval(preview: new[] { preview });
            return r with { Prompt = r.Prompt with { Options = [.. r.Prompt.Options, new("4", grant), new("5", curly)] } };
        }

        var cut = MirrorProtocol.PromptFromRequest(With(new string('y', 900)));
        var whole = MirrorProtocol.PromptFromRequest(With("ls"));

        Assert.DoesNotContain(cut.Options, o => MirrorProtocol.IsStandingGrant(o.Label));
        Assert.Equal(4, cut.Options.Count);   // Allow, Deny, the tell option and Dismiss stay
        Assert.Equal(2, whole.Options.Count(o => MirrorProtocol.IsStandingGrant(o.Label)));
    }

    [Fact]
    public void AQuestionWithALongOptionIsStillClippedAsItAlwaysWas()
    {
        var question = AskSliceCFixtures.Question();
        var longOption = question.Prompt with { Options = [new("1", new string('z', 300))] };
        question = question with { Prompt = longOption, Form = question.Form! with { Prompt = longOption } };

        Assert.Equal(MirrorProtocol.MaxPromptText, MirrorProtocol.PromptFromRequest(question).Options.First().Label.Length);
    }

    // ---- FormAnswer.AnswerAskAsync ----

    private static async Task<(string? Code, InMemoryAskRequests Store)> Run(
        AskRequest request, string? key, string? action = null, string? text = null,
        AskOutcome outcome = AskOutcome.Took, string? step = null)
    {
        var store = new InMemoryAskRequests { NextOutcome = outcome };
        store.Open(request);
        var code = await FormAnswer.AnswerAskAsync(store, request, step ?? request.StepHash, key, action, text);
        return (code, store);
    }

    [Fact]
    public async Task AnOptionIsAnsweredByItsKey()
    {
        var (code, store) = await Run(AskSliceCFixtures.Question(), "2");

        Assert.Null(code);
        Assert.Equal(new AskAnswer(Key: "2"), store.Answered.Single().Answer);
    }

    [Fact]
    public async Task CommitIsACommit()
    {
        var (code, store) = await Run(AskSliceCFixtures.Question(multi: true), null, MirrorProtocol.ActionCommit);

        Assert.Null(code);
        Assert.Equal(new AskAnswer(Commit: true), store.Answered.Single().Answer);
    }

    [Fact]
    public async Task FreeTextOnAQuestionIsTypedIntoItsRow()
    {
        var (code, store) = await Run(AskSliceCFixtures.Question(), "3", text: "green");

        Assert.Null(code);
        Assert.Equal(new AskAnswer(Text: "green"), store.Answered.Single().Answer);
    }

    [Fact]
    public async Task ADenialCarriesItsReasonAsANote()
    {
        var (code, store) = await Run(AskSliceCFixtures.Approval(), "3", text: "use rm -i");

        Assert.Null(code);
        Assert.Equal(new AskAnswer(Key: "3", Note: "use rm -i"), store.Answered.Single().Answer);
    }

    [Theory]
    [InlineData("3", null, null)]            // the free-text row by its digit is an empty answer
    [InlineData(null, null, null)]           // nothing chosen
    [InlineData("1", "nonsense", null)]      // an action that is not commit
    [InlineData("3", null, "   ")]           // blank text
    [InlineData("3", null, "a\nb")]          // multi-line text
    [InlineData("1", null, "green")]         // text on an option that has no field
    public async Task WhatCannotBeAnAnswerIsRefusedWithNothingSent(string? key, string? action, string? text)
    {
        var (code, store) = await Run(AskSliceCFixtures.Question(), key, action, text);

        Assert.Equal(MirrorProtocol.ErrBadKey, code);
        Assert.Empty(store.Answered);
    }

    [Fact]
    public async Task FreeTextOnAMultiSelectIsUnsupported()
    {
        var multi = AskSliceCFixtures.Question(multi: true);
        var withField = multi with { Form = multi.Form! with { FreeTextKey = "3" } };

        var (code, store) = await Run(withField, "3", text: "green");

        Assert.Equal(MirrorProtocol.ErrUnsupported, code);
        Assert.Empty(store.Answered);
    }

    [Fact]
    public async Task AFreeTextWithNoFormAtAllIsBadKey()
    {
        var (code, _) = await Run(AskSliceCFixtures.Question() with { Form = null }, "3", text: "green");
        Assert.Equal(MirrorProtocol.ErrBadKey, code);
    }

    [Theory]
    [InlineData((int)AskOutcome.Took, null)]
    [InlineData((int)AskOutcome.Advanced, null)]
    [InlineData((int)AskOutcome.Changed, MirrorProtocol.ErrPromptChanged)]
    [InlineData((int)AskOutcome.Refused, MirrorProtocol.ErrBadKey)]
    [InlineData((int)AskOutcome.NoEffect, MirrorProtocol.ErrTypeFailed)]
    public async Task EachOutcomeIsTheCodeTheScreenPathWouldHaveGiven(int outcomeValue, string? expected)
    {
        var (code, _) = await Run(AskSliceCFixtures.Question(), "1", outcome: (AskOutcome)outcomeValue);
        Assert.Equal(expected, code);
    }

    [Fact]
    public async Task AStaleStepIsChangedAndNothingIsRecorded()
    {
        var (code, store) = await Run(AskSliceCFixtures.Question(), "1", step: "an-older-step");

        Assert.Equal(MirrorProtocol.ErrPromptChanged, code);
        Assert.Empty(store.Answered);
    }

    private sealed class Throwing : IAskRequests
    {
        public AskRequest? OpenFor(string sessionId) => null;
        public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => Array.Empty<AskRequest>();
        public void Withdraw(string requestId) { }
        public void Refresh() { }
        public bool JustLetGo(string sessionId) => false;
        public event Action<string>? Changed { add { } remove { } }
        public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) =>
            throw new IOException("the verdict file could not be written");
    }

    [Fact]
    public async Task AStoreThatThrowsIsATypeFailureNotACrash() =>
        Assert.Equal(MirrorProtocol.ErrTypeFailed,
            await FormAnswer.AnswerAskAsync(new Throwing(), AskSliceCFixtures.Question(), "h1", "1", null, null));
}
