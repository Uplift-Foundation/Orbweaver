using System.Globalization;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-515: a Claude Code session whose submitted prompt is refused ("Not logged in · Please run /login") had its status
/// record left on `generating` by UserPromptSubmit, and nothing wrote `idle`. DRAFT: the fixtures under Fixtures/refusal
/// are the capture QA makes on the Mac mini (a scratch CLAUDE_CONFIG_DIR, so Claude Code itself refuses): the session's
/// transcript tail, and the record's last hook write (one ISO-8601 UTC line). The test feeds both through the real reader.
/// </summary>
public class TranscriptRefusalTests : IDisposable
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "refusal", name);

    private static readonly string[] Real = File.ReadAllLines(Fixture("claude-not-logged-in.jsonl"));

    private static readonly DateTime HookWrote = DateTime.Parse(File.ReadAllText(Fixture("claude-not-logged-in.record.txt")).Trim(),
        CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public TranscriptRefusalTests() => TranscriptInterrupt.ForgetForTests();

    public void Dispose() => TranscriptInterrupt.ForgetForTests();

    [Fact]
    public void A_refused_prompt_ends_the_turn_that_the_record_still_calls_generating()
    {
        Assert.True(TranscriptInterrupt.Ended(Real, HookWrote));
    }

    [Fact]
    public void A_tail_ending_in_an_assistant_row_is_a_turn_in_flight_and_stays_generating()
    {
        var inFlight = $$"""{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"working"}]},"timestamp":"{{HookWrote.AddSeconds(5):yyyy-MM-ddTHH:mm:ss.fffZ}}"}""";
        Assert.False(TranscriptInterrupt.Ended([.. Real.TakeWhile(l => !l.Contains("Not logged in")), inFlight], HookWrote));
    }
}
