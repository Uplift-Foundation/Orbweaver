namespace Orbweaver
{
    // What Orbweaver knows about the Claude Desktop a profile runs now: its app
    // version, and when it was last launched (CB-600). The state reader needs
    // both to tell a state file left by an earlier launch, or written under an
    // older app, from one about the app that is running: without them a stale
    // file reads Applied.
    internal interface IDesktopLookAppFacts
    {
        string? AppVersion(string profileFolder);

        DateTimeOffset? LastLaunch(string profileFolder);
    }

    // The reading for a profile now: the one place the overlay (and, once
    // CB-598's page moves onto it, Settings) asks, so the two can never
    // disagree about a profile. Facts is the seam; until CB-598-engineer's
    // DesktopLookAppFacts is on develop it answers "unknown", which is what the
    // overlay read before CB-600.
    internal static class DesktopLookNow
    {
        internal static IDesktopLookAppFacts Facts { get; set; } = UnknownFacts.Instance;

        internal static DesktopLookReading For(string profileFolder, string? settingsDirectory = null)
        {
            var facts = Facts;
            return DesktopLookState.Read(
                settingsDirectory ?? OrbweaverSettings.Directory,
                profileFolder,
                facts.AppVersion(profileFolder),
                facts.LastLaunch(profileFolder));
        }

        internal sealed class UnknownFacts : IDesktopLookAppFacts
        {
            internal static readonly UnknownFacts Instance = new();

            public string? AppVersion(string profileFolder) => null;

            public DateTimeOffset? LastLaunch(string profileFolder) => null;
        }
    }
}
