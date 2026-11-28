namespace Orbweaver
{
    // CB-506 (frames-v20, Orbweaver-Mobile contracts/frames-v20.json): whether the profile-gen skill is
    // installed for Claude Code on this desk, which is what the `profile_gen` caps name tells a phone.
    //
    // The phone's Add on its Personas screen does not create a persona itself. A persona is markdown and a
    // picture the skill writes into a folder, so Add starts an ordinary Claude Code session there whose first
    // message begins `/profile-gen`. On a desk without the skill that message is answered "Unknown command"
    // and no turn starts (measured in the CB-506 spike), so the phone must know before it offers the button.
    //
    // The name says INSTALLED and nothing more. It does not say an image backend is configured or reachable,
    // or that this desk's settings let the skill's scripts run unasked; a session that cannot make a picture
    // says so in its own transcript, which the phone shows like any other line.
    //
    // One answer per desk, not per account, and no file watcher: the rule is asked each time the caps frame
    // is built (frames-v20 `detection.when` and `detection.account`).
    internal static class ProfileGenSkill
    {
        // caps: a phone enables Add only when an online desk names this.
        internal const string Cap = "profile_gen";

        // Under a Claude Code config directory. The skill's own name is its folder; SKILL.md is the file
        // Claude Code loads it from.
        internal static readonly string RelativePath = Path.Combine("skills", "profile-gen", "SKILL.md");

        // frames-v20 `detection.rules`: named exactly when, under at least one config directory, the path is
        // a regular file once every link is followed. Pure: the directories and the file test are handed in,
        // so each outcome is a unit case and the vectors' detection table replays with no disk.
        //
        // The first directory that has it settles the answer, so the rest are not asked: a desk with several
        // profiles pays for one stat in the usual case.
        internal static bool Installed(IEnumerable<string?> configDirs, Func<string, bool> isRegularFile)
        {
            foreach (var dir in configDirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                if (isRegularFile(Path.Combine(dir.Trim(), RelativePath))) return true;
            }
            return false;
        }

        // The file test the desk really uses: true only for a regular file, with every link followed. A
        // directory by that name, a missing path, a link whose target is gone and a link that loops are all
        // false. Nothing is opened or read: the file's presence is the whole test.
        //
        // Not simply File.Exists. For a link, .NET answers from the link itself when its target cannot be
        // reached, so a dangling `SKILL.md` would count as installed; the target is resolved here instead.
        // A link earlier in the path (the usual install: `skills/profile-gen` pointing at a clone) is the
        // operating system's to follow and needs nothing from us.
        internal static bool IsRegularFile(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is null) return info.Exists;
                return info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or System.Security.SecurityException)
            {
                // A loop of links, a name the file system refuses, a directory we may not look into: none of
                // them is a skill Claude Code could load, so none is "installed".
                return false;
            }
        }

        // The answer for this desk, over the same config directories the persona scan asks
        // (LocalPersona.UserConfigDirs: CLAUDE_CONFIG_DIR when set, ~/.claude, and each configured profile).
        // Both arguments are LocalPersona.UserConfigDirs' own seams, so a test can hand in a tree instead of
        // this machine; the app passes neither.
        internal static bool InstalledOnThisDesk(string? configDirEnv = null, string? home = null) =>
            Installed(LocalPersona.UserConfigDirs(configDirEnv, home), IsRegularFile);
    }
}
