using System.Runtime.CompilerServices;

namespace Orbweaver.Tests
{
    // CB-569: the trust screen of a current Claude Code in a never-trusted
    // folder, as tmux capture-pane printed it on the mini (Captures/cb569).
    internal static class Cb569Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb569");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string Screen(string name) => File.ReadAllText(Path.Combine(Dir, name + ".txt"));
    }
}
