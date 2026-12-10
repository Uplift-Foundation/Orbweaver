using System.Xml.Linq;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-351 follow-up: the app ships a self-contained .NET 10 publish, so every test project (and
/// Orbweaver.csproj, which only matters for <c>dotnet run</c>) must run on 10 wherever it is
/// installed. <c>RollForward=LatestMajor</c> picks the newest runtime on the box instead, and on a
/// CI image carrying .NET 11.0.0 that measured a runtime nobody ships (System.Uri parses
/// "https://[::1]x/" differently there). This pins the rule instead of leaving it remembered.
/// The tools/ probes are dev tools, not suites, and are deliberately not checked.
/// </summary>
public class RollForwardGuardTests
{
    /// <summary>True when any RollForward element in the csproj text is LatestMajor.</summary>
    internal static bool UsesLatestMajor(string csprojXml) =>
        XDocument.Parse(csprojXml).Descendants("RollForward")
            .Any(e => string.Equals(e.Value.Trim(), "LatestMajor", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void NoTestProjectOrTheAppRollsForwardToLatestMajor()
    {
        var root = FindRepoRoot();
        var projects = Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                     && !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Append(Path.Combine(root, "Orbweaver.csproj"))
            .ToList();

        // A walk that found nothing would pass vacuously, so insist on the suites we know exist.
        Assert.True(projects.Count >= 8, "expected the test projects plus Orbweaver.csproj, found " + projects.Count);

        var offenders = projects.Where(p => UsesLatestMajor(File.ReadAllText(p)))
            .Select(p => Path.GetRelativePath(root, p)).ToList();
        Assert.True(offenders.Count == 0,
            "RollForward=LatestMajor runs on the newest runtime installed, not the .NET 10 the app ships. Use Major in: "
            + string.Join(", ", offenders));
    }

    // Negative control: the check must refuse a LatestMajor csproj, or a green run above says nothing.
    [Theory]
    [InlineData("<Project><PropertyGroup><RollForward>LatestMajor</RollForward></PropertyGroup></Project>")]
    [InlineData("<Project><PropertyGroup>\n  <RollForward> latestmajor </RollForward>\n</PropertyGroup></Project>")]
    public void ControlRefusesLatestMajor(string csproj) => Assert.True(UsesLatestMajor(csproj));

    [Theory]
    [InlineData("<Project><PropertyGroup><RollForward>Major</RollForward></PropertyGroup></Project>")]
    [InlineData("<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>")]
    [InlineData("<Project><!-- RollForward LatestMajor is refused --><PropertyGroup><RollForward>Major</RollForward></PropertyGroup></Project>")]
    public void ControlAcceptsMajorAndAbsent(string csproj) => Assert.False(UsesLatestMajor(csproj));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Orbweaver.csproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "Could not find Orbweaver.csproj by walking up from " + AppContext.BaseDirectory);
    }
}
