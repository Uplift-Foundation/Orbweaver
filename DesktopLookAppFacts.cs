using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Orbweaver
{
    // CB-598: the two facts about a profile that the state reader needs and
    // nothing else in Orbweaver knows: the Claude Desktop version it runs now,
    // and when it was last launched. Without them the reader can never say
    // "app updated, re-checking" or "not seen working yet", and a state file left by
    // an earlier launch reads as applied.
    internal interface IDesktopLookAppFacts
    {
        string? AppVersion(ProfileView profile);
        DateTimeOffset? LastLaunch(ProfileView profile);
    }

    internal sealed class DesktopLookAppFacts : IDesktopLookAppFacts
    {
        private readonly Func<int, DateTimeOffset?> _startTimeOf;
        private readonly Func<string, string?> _macVersionOf;
        private readonly Func<IEnumerable<string>> _windowsPackages;

        // The seams default to the real machine; the unit tests hand in a scratch
        // bundle's reader and a list of package full names.
        internal DesktopLookAppFacts(
            Func<int, DateTimeOffset?>? startTimeOf = null,
            Func<string, string?>? macVersionOf = null,
            Func<IEnumerable<string>>? windowsPackages = null)
        {
            _startTimeOf = startTimeOf ?? ProcessStart;
            _macVersionOf = macVersionOf ?? BundleVersion;
            _windowsPackages = windowsPackages ?? RegisteredClaudePackages;
        }

        // The version the profile's session reports as CLAUDE_CODE_DESKTOP_APP_VERSION.
        //
        // macOS: the profile's own cloned bundle when it has one (Squirrel updates
        // whichever bundle is running, so versions differ per profile), else the
        // installed app. Windows: the one MSIX package. Null when it cannot be
        // read, which the reader treats as unknown.
        public string? AppVersion(ProfileView profile)
        {
            if (OperatingSystem.IsWindows())
            {
                return _windowsPackages().Select(VersionFromPackageFullName).FirstOrDefault(v => v is not null);
            }

            var folder = Path.GetFileName(profile.Directory);
            if (ClaudeDesktopBundles.Exists(folder)) return _macVersionOf(ClaudeDesktopBundles.PathFor(folder));

            return InstalledAppCandidates().Where(Directory.Exists).Select(_macVersionOf).FirstOrDefault(v => v is not null);
        }

        // The start time of the running process for this profile's data
        // directory; null when it is not running, so an instance that is
        // not running keeps whatever its last file said.
        public DateTimeOffset? LastLaunch(ProfileView profile) =>
            profile.IsRunning && profile.Pid > 0 ? _startTimeOf(profile.Pid) : null;

        // The two places ClaudeDesktopManager looks for the installed app.
        internal static IEnumerable<string> InstalledAppCandidates()
        {
            yield return "/Applications/Claude.app";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Claude.app");
        }

        // "Claude_20.3155.1.0_x64__pzs8sxrjxfjjc" is Name_Version_Arch_ResourceId_Publisher.
        // The app reports three segments, so the package's fourth (".0") is dropped.
        internal static string? VersionFromPackageFullName(string fullName)
        {
            var parts = fullName.Split('_');
            if (parts.Length < 3 || parts[0] != "Claude" || parts[1].Length == 0) return null;

            var segments = parts[1].Split('.');
            return segments.Length == 4 && segments[3] == "0" ? string.Join('.', segments[..3]) : parts[1];
        }

        // One key's string value out of an XML Info.plist; null for anything else.
        internal static string? XmlPlistValue(string xml, string key)
        {
            try
            {
                var dict = XDocument.Parse(xml).Descendants("dict").FirstOrDefault();
                var keyNode = dict?.Elements("key").FirstOrDefault(k => k.Value == key);
                return keyNode?.NextNode is XElement { Name.LocalName: "string" } value && value.Value.Length > 0 ? value.Value : null;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        // An app bundle's version: CFBundleShortVersionString, else CFBundleVersion.
        // A text plist is read here; Squirrel-built bundles ship a binary one,
        // which only plutil reads.
        internal static string? BundleVersion(string appPath)
        {
            var plist = Path.Combine(appPath, "Contents", "Info.plist");
            if (!File.Exists(plist)) return null;

            var text = File.ReadAllText(plist);
            if (text.TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                return XmlPlistValue(text, "CFBundleShortVersionString") ?? XmlPlistValue(text, "CFBundleVersion");
            }

            return BinaryPlistVersion(plist);
        }

        // Excluded from coverage: runs plutil against a binary plist (macOS only),
        // the same reason ClaudeDesktopBundles.PlistValue is. Confirmed by hand on
        // the real clone's plist, not by a test.
        [ExcludeFromCodeCoverage]
        private static string? BinaryPlistVersion(string plist)
        {
            if (!OperatingSystem.IsMacOS()) return null;

            foreach (var key in new[] { "CFBundleShortVersionString", "CFBundleVersion" })
            {
                var value = Capture("/usr/bin/plutil", "-extract", key, "raw", "-o", "-", plist);
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return null;
        }

        [ExcludeFromCodeCoverage]
        private static string? Capture(string file, params string[] args)
        {
            try
            {
                var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in args) info.ArgumentList.Add(a);
                using var process = Process.Start(info);
                if (process is null) return null;
                var output = process.StandardOutput.ReadToEnd();
                return process.WaitForExit(3000) && process.ExitCode == 0 ? output : null;
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return null;
            }
        }

        // Excluded from coverage: the process table, which a test cannot arrange.
        [ExcludeFromCodeCoverage]
        private static DateTimeOffset? ProcessStart(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        // Excluded from coverage: the AppModel package repository in the registry,
        // the same key WindowsAppLookup reads to find the install.
        [ExcludeFromCodeCoverage]
        private static IEnumerable<string> RegisteredClaudePackages()
        {
            if (!OperatingSystem.IsWindows()) return [];

            try
            {
                using var classesRoot = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Default);
                using var packages = classesRoot.OpenSubKey(
                    @"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
                return packages?.GetSubKeyNames().Where(n => n.StartsWith("Claude_", StringComparison.Ordinal)).ToList() ?? [];
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return [];
            }
        }
    }
}
