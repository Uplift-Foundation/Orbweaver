namespace Orbweaver
{
    // CB-516 (frames-v23, Orbweaver-Mobile contracts/frames-v23.json): Claude Code's own startup question
    // "Allow external CLAUDE.md file imports?" relayed to the phone that asked for the launch. The desk sends
    // `launch_question` (a sealed reply to the launch, ref = the launch's envelope id) and the phone answers
    // with `launch_answer`, a sealed, unsigned action: the pair's key authenticates it, and it can only choose
    // between the two lines the dialog shows.
    internal sealed record LaunchAnswerRequest(string Ref, string Launch, bool Yes) : RelayRequest(Ref);

    internal static class LaunchQuestionFrames
    {
        internal const string Question = "launch_question";
        internal const string AnswerFrame = "launch_answer";
        internal const int MaxLaunchRef = 128;
        internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);

        internal const string UnreachedWhy = "The imports question could not be answered from the phone. Open that folder once on the desk to answer it.";

        // `launch_question`: ref (the launch), dialog (the dialog's own title), yes and no (the two answers' lines).
        internal static string Frame(string launchRef, string dialog) =>
            new CanonicalJson().Str("t", Question).Str("ref", launchRef).Str("dialog", dialog)
                .Str("yes", "Yes, allow external imports").Str("no", "No, disable external imports").ToString();

        // `launch_answer`: launch is the launch's ref, answer is "yes" or "no". Anything else is bad_frame.
        internal static RelayRequest Parse(System.Text.Json.JsonElement f, string reference)
        {
            string? Str(string name) => f.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var launch = Str("launch");
            var answer = Str("answer");
            if (string.IsNullOrEmpty(launch) || launch.Length > MaxLaunchRef || answer is not ("yes" or "no"))
                return new BadFrameRequest(reference, null);
            return new LaunchAnswerRequest(reference, launch, answer == "yes");
        }
    }
}
