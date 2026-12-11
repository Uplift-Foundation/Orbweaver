using System.Runtime.CompilerServices;
using Orbweaver;

namespace Orbweaver.Tests
{
    // CB-552: what each CLI's parser makes of a real picture capture in Captures/cb552. The README beside them is
    // the "should read as" column; every check here is one cell of it. Every picture turn carries its file name as text
    // (the caption) and IsPicture; a Read picture is named from the tool call written before it.
    internal static class Cb552Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb552");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string[] Lines(string file) => File.ReadAllLines(Path.Combine(Dir, file));

        internal const string PicturePath = "/Users/w/Source/demo/pictures/option-01.png";

        internal static void Run(CheckFn check)
        {
            var cc = ChatTranscript.Map(Lines("claude-read-and-reply.jsonl")).Select(r => r.Turn).ToList();
            check("cb552 claude: Read line, one picture with bytes, reply, one path picture",
                cc.Count == 4
                && cc[0] is { Role: ChatRole.System, IsPicture: false } && cc[0].Text.Contains("Read", StringComparison.Ordinal)
                && cc[1] is { Role: ChatRole.System, Text: "option-01.png", ImageBytes.Length: > 0, PicturePath: null, IsPicture: true }
                && cc[2] is { Role: ChatRole.Assistant } && cc[2].Text.EndsWith(PicturePath, StringComparison.Ordinal)
                && cc[3] is { Role: ChatRole.Assistant, Text: "option-01.png", PicturePath: PicturePath, ImageAlt: "option-01.png", IsPicture: true },
                string.Join(" | ", cc.Select(t => $"{t.Role}:{t.Text.Length}:{t.PicturePath}:{t.ImageBytes?.Length}")));

            var cx = CodexTranscript.Map(Lines("codex-view-and-reply.jsonl")).Select(r => r.Turn).ToList();
            check("cb552 codex: view_image line, path picture, reply, path picture",
                cx.Count == 4
                && cx[0] is { Role: ChatRole.System, Text: "· view_image  option-01.png" }
                && cx[1] is { Role: ChatRole.System, Text: "option-01.png", PicturePath: PicturePath, IsPicture: true }
                && cx[2] is { Role: ChatRole.Assistant }
                && cx[3] is { Role: ChatRole.Assistant, Text: "option-01.png", PicturePath: PicturePath, IsPicture: true },
                string.Join(" | ", cx.Select(t => $"{t.Role}:{t.Text}:{t.PicturePath}")));

            var gk = GrokTranscript.Map(Lines("grok-read-and-attach.jsonl")).Select(r => r.Turn).ToList();
            check("cb552 grok: read_file line, picture with bytes, user's attached picture",
                gk.Count == 3
                && gk[0] is { Role: ChatRole.System, Text: "· read_file" }
                && gk[1] is { Role: ChatRole.System, Text: "Pasted 2026-10-02 at 3.09.42 PM.png", ImageBytes.Length: > 0, IsPicture: true }
                && gk[2] is { Role: ChatRole.User, Text: "image-87e397ea-ce1a-431f-ba98-d0c037e7cb59.png", ImageBytes.Length: > 0, IsPicture: true },
                string.Join(" | ", gk.Select(t => $"{t.Role}:{t.Text}:{t.ImageBytes?.Length}")));
        }
    }
}
