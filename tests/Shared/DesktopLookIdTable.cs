using Xunit;

namespace Orbweaver.Tests;

// CB-598: one table of profile ids, with the verdict under each system's rule.
// UnitTests checks DesktopLookPaths.IsProfileId against it; IntegrationTests
// runs the mod's isProfileId (register.tsx) over the same rows and wants the
// verdict DesktopLookPaths gives on the platform under test.
public static class DesktopLookIdTable
{
    public static IEnumerable<string> Ids => Rows.Select(row => (string)row[0]);

    public static TheoryData<string, bool, bool> Rows => new()
    {
        // id, passes on macOS/Linux, passes on Windows
        { "A", true, true },
        { "Claude", true, true },
        { "Claude-Profile-2", true, true },
        { "Claude-Work", true, true },
        { "Claude-My Work", true, true },
        { "Claude-José", true, true },
        { "Claude-日本語", true, true },
        { "Claude-Ops (EU)", true, true },
        { "Claude-O'Brien & Co", true, true },
        { "Claude-🚀 Launch", true, true },
        { "Claude-👩‍💻", true, true },
        { "Claude-Team_2026 #1", true, true },
        { "Claude-Ünïcödé–Ñame", true, true },
        // CB-598-qa: what macOS smart punctuation and an ordinary keyboard type.
        { "Claude-Bob\u2019s", true, true },
        { "Claude-\u201cQuoted\u201d", true, true },
        { "Claude-Wait\u2026", true, true },
        { "Claude-A\u00b7B", true, true },
        { "Claude-No\u00a0Break", true, true },
        // Any Unicode category that is not a control character.
        { "a\u2028b", true, true },
        { "a\u200bb", true, true },
        { "a\ue000b", true, true },
        { "a\u0378b", true, true },
        // Legal in a macOS folder name, impossible in a Windows one.
        { "Claude-Q&A?", true, false },
        { "C:x", true, false },
        { "C:A", true, false },
        { "a*b", true, false },
        { "a\"b", true, false },
        { "a<b", true, false },
        { "a>b", true, false },
        { "a|b", true, false },
        { "Claude-O'Brien & Co.", true, false },
        { "trailing ", true, false },
        { "   ", true, false },
        // Refused everywhere.
        { "", false, false },
        { ".", false, false },
        { "..", false, false },
        { "../x", false, false },
        { "a/b", false, false },
        { "a\\b", false, false },
        { "/abs", false, false },
        { "C:\\abs", false, false },
        { "A\0B", false, false },
        { "a\tb", false, false },
        { "a\nb", false, false },
        { "a\u007fb", false, false },
        { "a\u0085b", false, false },
    };
}
