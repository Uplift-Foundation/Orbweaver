using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Orbweaver.Tests
{
    // CB-429: a real ExitPlanMode row a past Orbweaver session wrote (Captures/cb429). plan-answered.jsonl
    // is rows 147 (the assistant tool_use, "CB-409: random colour per group") and 148 (its tool_result,
    // "User has approved your plan") exactly as printed; plan-pending.jsonl is row 147 alone, the
    // transcript as it stood while the approval was pending (cut at that point from an answered one).
    // The only edits are the scrubs: the home path became "~" and the user name "USER".
    internal static class Cb429Captures
    {
        private static readonly string Dir = Path.Combine(
            Path.GetDirectoryName(Where())!, "Captures", "cb429");

        private static string Where([CallerFilePath] string path = "") => path;

        internal static string PathOf(string file) => Path.Combine(Dir, file);

        internal static string[] Rows(string file) => File.ReadAllLines(PathOf(file));

        // The plan as the row carries it, read here with no help from the product code.
        internal static string Plan()
        {
            using var doc = JsonDocument.Parse(Rows("plan-pending.jsonl")[0]);
            foreach (var part in doc.RootElement.GetProperty("message").GetProperty("content").EnumerateArray())
                if (part.GetProperty("type").GetString() == "tool_use" && part.GetProperty("name").GetString() == "ExitPlanMode")
                    return part.GetProperty("input").GetProperty("plan").GetString()!.Trim();
            throw new InvalidOperationException("no ExitPlanMode row");
        }
    }
}
