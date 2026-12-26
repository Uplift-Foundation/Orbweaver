namespace Orbweaver
{
    // The reading for a profile now: the one place the overlay and the Settings
    // look page ask (CB-600), so the two can never disagree about a profile.
    // The reader needs the profile's Claude Desktop version and last launch to
    // tell a state file left by an earlier launch, or written under an older
    // app, from one about the app that is running: without them a stale file
    // reads Applied and the overlay hides over a look nobody is drawing.
    //
    // Facts is the seam. It starts as Production, the real machine's answers
    // (CB-598's DesktopLookAppFacts); a test hands in a fake and puts back what
    // it found.
    internal static class DesktopLookNow
    {
        internal static readonly IDesktopLookAppFacts Production = new DesktopLookAppFacts();

        internal static IDesktopLookAppFacts Facts { get; set; } = Production;

        internal static DesktopLookReading For(ProfileView profile, IDesktopLookAppFacts? facts = null, string? settingsDirectory = null)
        {
            var asked = facts ?? Facts;
            return DesktopLookState.Read(
                settingsDirectory ?? OrbweaverSettings.Directory,
                Path.GetFileName(profile.Directory),
                asked.AppVersion(profile),
                asked.LastLaunch(profile));
        }

        // Nothing known about the app: what the overlay read before CB-600, kept
        // as the control that shows the facts are what change the reading.
        internal sealed class UnknownFacts : IDesktopLookAppFacts
        {
            internal static readonly UnknownFacts Instance = new();

            public string? AppVersion(ProfileView profile) => null;

            public DateTimeOffset? LastLaunch(ProfileView profile) => null;
        }
    }
}
