using System.Runtime.CompilerServices;
using Orbweaver;

namespace Orbweaver.Tests
{
    // CB-545: what ChatTranscript.Map makes of a SendUserFile call. The two real rows are in Captures/cb545 (see the
    // README beside them for what was scrubbed); the relative-path, malformed and Windows cases are hand-built from
    // that row's shape and say so in their names. The relative-path rows in claude-senduserfile-relative.jsonl are real.
    internal static class Cb545Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb545");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string[] Lines(string file) => File.ReadAllLines(Path.Combine(Dir, file));

        private const string Scratch =
            "/private/tmp/claude-501/-Users-dev-Source-Orbweaver/22222222-2222-4222-8222-222222222222/scratchpad/";

        // A SendUserFile row in the real row's shape, with the input and cwd the case needs.
        internal static string Row(string inputJson, string? cwd = "/Users/dev/Source/Orbweaver", string timestamp = "2026-11-25T05:32:48.435Z") =>
            "{\"type\":\"assistant\",\"uuid\":\"11111111-1111-4111-8111-1111111111aa\",\"timestamp\":\"" + timestamp + "\""
            + (cwd is null ? "" : ",\"cwd\":" + System.Text.Json.JsonSerializer.Serialize(cwd))
            + ",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_x\",\"name\":\"SendUserFile\",\"input\":"
            + inputJson + "}]}}";

        private static List<ChatTurn> Turns(string row) => ChatTranscript.Map(new[] { row }).Select(r => r.Turn).ToList();

        internal static void Run(CheckFn check)
        {
            var real = ChatTranscript.Map(Lines("claude-senduserfile.jsonl")).Select(r => r.Turn).ToList();
            check("cb545 real rows: two assistant turns, no SendUserFile tool line",
                real.Count == 2 && real.All(t => t is { Role: ChatRole.Assistant, IsComplete: true })
                && real.All(t => !t.Text.Contains("· SendUserFile", StringComparison.Ordinal)),
                string.Join(" | ", real.Select(t => $"{t.Role}:{t.Text}")));
            check("cb545 real row 1: caption, blank line, one link bullet named for the file",
                real[0].Text == "Orbweaver icon for the Instagram profile photo (save to Photos, then Edit profile \u2192 Change photo)\n\n"
                    + "- [orbweaver-icon.png](file://" + Scratch + "orbweaver-icon.png)",
                real[0].Text);
            check("cb545 real row 2: a name with a hyphen and digits stays whole",
                real[1].Text.EndsWith("- [hero-30s-rough.mp4](file://" + Scratch + "clips-real/hero-30s-rough.mp4)", StringComparison.Ordinal),
                real[1].Text);

            var realRel = ChatTranscript.Map(Lines("claude-senduserfile-relative.jsonl")).Select(r => r.Turn).ToList();
            check("cb545 real relative row: ./proof.pdf resolves against the row's cwd",
                realRel.Count == 2 && realRel.All(t => t is { Role: ChatRole.Assistant })
                && realRel[0].Text == "CB-545 relative proof\n\n- [proof.pdf](file:///Users/dev/Source/cb545-proof/proof.pdf)"
                && realRel[1].Text == "CB-545 outside-root control\n\n- [cb545-outside.pdf](file:///private/tmp/cb545-outside.pdf)",
                string.Join(" | ", realRel.Select(t => t.Text)));

            var rel = Turns(Row("{\"files\":[\"./out/a b.pdf\",\"../x.md\"],\"caption\":\"hand-built relative\"}"));
            check("cb545 hand-built relative paths resolve against the row's cwd, encoded",
                rel.Count == 1 && rel[0].Text == "hand-built relative\n\n"
                    + "- [a b.pdf](file:///Users/dev/Source/Orbweaver/out/a%20b.pdf)\n"
                    + "- [x.md](file:///Users/dev/Source/x.md)",
                rel.Count == 1 ? rel[0].Text : "turns=" + rel.Count);

            var noCwd = Turns(Row("{\"files\":[\"rel.pdf\"]}", cwd: null));
            check("cb545 hand-built relative path with no cwd stays plain text",
                noCwd.Count == 1 && noCwd[0].Text == "- rel.pdf", noCwd.Count == 1 ? noCwd[0].Text : "turns=" + noCwd.Count);

            var bare = Turns(Row("{\"status\":\"normal\"}"));
            check("cb545 hand-built malformed call keeps today's tool line",
                bare.Count == 1 && bare[0] is { Role: ChatRole.System } && bare[0].Text.Contains("SendUserFile", StringComparison.Ordinal),
                bare.Count == 1 ? bare[0].Text : "turns=" + bare.Count);

            var win = Turns(Row("{\"files\":[\"out\\\\r.pdf\"]}", cwd: "C:\\Users\\dev\\proj"));
            check("cb545 hand-built Windows cwd and backslash path make a drive-letter link",
                win.Count == 1 && win[0].Text == "- [r.pdf](file:///C:/Users/dev/proj/out/r.pdf)",
                win.Count == 1 ? win[0].Text : "turns=" + win.Count);
        }
    }
}
