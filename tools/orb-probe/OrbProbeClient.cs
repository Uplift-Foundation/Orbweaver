using System.Text.Json;

namespace Orbweaver
{
    // CB-437: the client half of OrbTestHooks, run inside the session of the machine the orb is on. Writes one
    // command line into the app's settings directory and waits for the answer line carrying the same id.
    // Linked into tests/UnitTests, so what it writes is read back by the app's own handler in a test.
    internal static class OrbProbeClient
    {
        internal const string CommandFile = "orb-menu-cmd.txt";
        internal const string AnswerFile = "orb-menu-events.txt";

        internal static string SettingsDir(Func<string, string?> env) =>
            env("ORBWEAVER_SETTINGS_DIR") ?? env("CLAUDE_BUDDY_SETTINGS_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Orbweaver");

        internal static string Command(string id, string op, string key, string header) =>
            JsonSerializer.Serialize(new { id, op, key, header });

        // The answer line for this id, or null when none came in time. `poll` is the wait between reads.
        internal static async Task<string?> SendAsync(string dir, string op, string key, string header,
            TimeSpan timeout, TimeSpan poll, string? id = null)
        {
            id ??= Guid.NewGuid().ToString("N")[..8];
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, CommandFile), Command(id, op, key, header) + "\n");

            var answers = Path.Combine(dir, AnswerFile);
            var deadline = DateTime.UtcNow + timeout;
            do
            {
                if (File.Exists(answers))
                    foreach (var line in File.ReadAllLines(answers))
                        if (line.Contains($"\"id\":\"{id}\"", StringComparison.Ordinal)) return line;
                await Task.Delay(poll);
            } while (DateTime.UtcNow < deadline);
            return null;
        }

        // After a click on the End row the app reports the row's text each time it changes, as {"op":"row"}
        // lines carrying the click's id. Calls `onRow` for each new one in order and returns the final line, or
        // null when none came in time.
        internal static async Task<string?> AwaitFinalAsync(string dir, string id, TimeSpan timeout, TimeSpan poll, Action<string> onRow)
        {
            var answers = Path.Combine(dir, AnswerFile);
            var seen = 0;
            var deadline = DateTime.UtcNow + timeout;
            do
            {
                if (File.Exists(answers))
                    foreach (var line in File.ReadAllLines(answers).Where(l =>
                                 l.Contains($"\"id\":\"{id}\"", StringComparison.Ordinal) && l.Contains("\"op\":\"row\"", StringComparison.Ordinal)).Skip(seen))
                    {
                        seen++;
                        onRow(line);
                        if (line.Contains("\"final\":true", StringComparison.Ordinal)) return line;
                    }
                await Task.Delay(poll);
            } while (DateTime.UtcNow < deadline);
            return null;
        }

        // The End row's header from a `read` answer, or null for anything else.
        internal static string? HeaderOf(string? answer)
        {
            if (answer is null) return null;
            using var doc = JsonDocument.Parse(answer);
            return doc.RootElement.TryGetProperty("rows", out var rows) && rows.GetArrayLength() > 0
                ? rows[0].GetProperty("header").GetString() : null;
        }

        // The row has stopped saying it is working: "Ending on …" is the only wording a request still out has.
        internal static bool Settled(string? header) => header is not null && !header.StartsWith("Ending on ", StringComparison.Ordinal);
    }
}
