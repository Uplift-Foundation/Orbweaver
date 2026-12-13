using System.Runtime.CompilerServices;

namespace Orbweaver.Tests
{
    // CB-557: real captures of AskUserQuestion forms on Claude Code 2.1.346 (Captures/cb557), taken from a
    // scratch session in tmux at pane widths 100, 64 and 32, each with the transcript rows (user and assistant
    // only) that held the unanswered tool_use. Names are <form>-<tab>-w<width>.txt and <form>-<tab>.jsonl.
    internal static class Cb557Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb557");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string Screen(string name) => File.ReadAllText(Path.Combine(Dir, name + ".txt"));

        internal static string PathOf(string file) => Path.Combine(Dir, file);
    }
}
