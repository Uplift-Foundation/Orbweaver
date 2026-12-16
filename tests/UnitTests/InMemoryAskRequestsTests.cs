using System.Collections.Generic;
using System.Threading.Tasks;
using Orbweaver;
using Xunit;

namespace Orbweaver.Tests
{
    public class InMemoryAskRequestsTests
    {
        private static AskRequest Req(string id, string session, string step = "h1") =>
            new(id, session, "Bash", AskRequest.PermissionKind, null, new ChatPrompt("t", new List<ChatPromptOption>()), new List<string>(), step, null);

        [Fact]
        public async Task Open_marks_the_session_hooked_and_fires_Changed()
        {
            var s = new InMemoryAskRequests(); var fired = new List<string>();
            s.Changed += fired.Add;
            Assert.Null(s.OpenFor("a")); Assert.False(s.Answers("a", System.DateTimeOffset.UtcNow));
            s.Open(Req("1", "a"));
            Assert.Equal("1", s.OpenFor("a")!.Id); Assert.True(s.Answers("a", System.DateTimeOffset.UtcNow)); Assert.Equal(new[] { "a" }, fired);
            Assert.Null(s.OpenFor("b"));
            await Task.CompletedTask;
        }

        [Fact]
        public void Oldest_request_is_the_one_shown_and_close_moves_to_the_next()
        {
            var s = new InMemoryAskRequests(); var fired = new List<string>();
            s.Open(Req("1", "a")); s.Open(Req("2", "a"));
            s.Changed += fired.Add;
            Assert.Equal("1", s.OpenFor("a")!.Id);
            s.Close("1");
            Assert.Equal("2", s.OpenFor("a")!.Id);
            s.Close("nope");
            Assert.Equal(new[] { "a" }, fired);
        }

        [Fact]
        public void Step_replaces_in_place_and_ignores_unknown_ids()
        {
            var s = new InMemoryAskRequests(); var fired = new List<string>();
            s.Open(Req("1", "a")); s.Changed += fired.Add;
            s.Step(Req("1", "a", "h2")); s.Step(Req("zz", "a", "h9"));
            Assert.Equal("h2", s.OpenFor("a")!.StepHash);
            Assert.Equal(2, fired.Count);
        }

        [Fact]
        public async Task AnswerAsync_records_matching_answers_and_reports_changed_otherwise()
        {
            var s = new InMemoryAskRequests(); s.Open(Req("1", "a"));
            Assert.Equal(AskOutcome.Changed, await s.AnswerAsync("1", "stale", new AskAnswer(Key: "1")));
            Assert.Equal(AskOutcome.Changed, await s.AnswerAsync("zz", "h1", new AskAnswer(Key: "1")));
            Assert.Empty(s.Answered);
            s.NextOutcome = AskOutcome.NoEffect;
            Assert.Equal(AskOutcome.NoEffect, await s.AnswerAsync("1", "h1", new AskAnswer(Key: "1")));
            Assert.Single(s.Answered);
        }

        [Fact]
        public void MarkHooked_alone_makes_Answers_true()
        {
            var s = new InMemoryAskRequests();
            s.MarkHooked("q");
            Assert.True(s.Answers("q", System.DateTimeOffset.UtcNow));
        }

        [Fact]
        public void Answers_with_a_process_start_counts_only_a_marker_newer_than_it()
        {
            var s = new InMemoryAskRequests();
            var now = System.DateTimeOffset.UtcNow;
            s.MarkHooked("old", now.AddHours(-1));
            s.MarkHooked("new", now);
            Assert.False(s.Answers("old", now.AddMinutes(-5)));
            Assert.True(s.Answers("new", now.AddMinutes(-5)));
            Assert.False(s.Answers("never", now.AddMinutes(-5)));
            s.MarkHooked("any");
            Assert.True(s.Answers("any", now));
            Assert.False(((IAskRequests)new NoHooks()).Answers("x", now));
        }

        private sealed class NoHooks : IAskRequests
        {
            public AskRequest? OpenFor(string sessionId) => null;
            public IReadOnlyList<AskRequest> AllOpenFor(string sessionId) => System.Array.Empty<AskRequest>();
            public void Withdraw(string requestId) { }
            public void Refresh() { }
            public bool JustLetGo(string sessionId) => false;
            public event System.Action<string>? Changed { add { } remove { } }
            public Task<AskOutcome> AnswerAsync(string requestId, string stepHash, AskAnswer answer) => Task.FromResult(AskOutcome.Changed);
        }
    }
}
