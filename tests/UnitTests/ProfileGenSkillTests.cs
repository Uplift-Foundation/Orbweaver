using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-506: the desk's half of frames-v20, the `profile_gen` caps name. The decision is a pure function over a
/// list of config directories and a file test, so the contract's detection table (frames-v20-vectors.json,
/// checked independently by Orbweaver-Mobile's check_v20_vectors.py) replays here with no disk. The real file
/// test, over a real tree with real links, is tests/IntegrationTests/ProfileGenSkillTreeTests.cs.
/// </summary>
public class ProfileGenSkillTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v20-vectors.json"))).RootElement;

    private static readonly JsonElement Contract = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v20.json"))).RootElement;

    private static string PathUnder(string dir) => Path.Combine(dir, "skills", "profile-gen", "SKILL.md");

    public static IEnumerable<object[]> DetectionCases() =>
        V.GetProperty("detection").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    // Every row of the contract's table: each config directory is given the state the vector names, and only
    // a regular file ("file") passes the file test, as the contract's rule says.
    [Theory]
    [MemberData(nameof(DetectionCases))]
    public void The_contracts_detection_table_replays(string name)
    {
        var c = V.GetProperty("detection").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var states = c.GetProperty("config_dirs").EnumerateArray().Select(s => s.GetString()!).ToList();
        var dirs = states.Select((_, i) => Path.Combine("cfg", "dir" + i)).ToList();
        var byPath = dirs.Select((d, i) => (Path: PathUnder(d), State: states[i])).ToDictionary(x => x.Path, x => x.State);

        var named = ProfileGenSkill.Installed(dirs, p => byPath[p] == "file");

        Assert.Equal(c.GetProperty("named").GetBoolean(), named);
    }

    [Fact]
    public void The_table_is_the_one_this_test_expects()
    {
        // Not vacuous: the vectors really carry each state and both answers, so a pass above means something.
        var cases = V.GetProperty("detection").EnumerateArray().ToList();
        Assert.True(cases.Count >= 10);
        var states = cases.SelectMany(c => c.GetProperty("config_dirs").EnumerateArray().Select(s => s.GetString())).ToHashSet();
        Assert.Equal(new HashSet<string?> { "file", "dir", "missing", "broken_link" }, states);
        Assert.Contains(cases, c => c.GetProperty("named").GetBoolean());
        Assert.Contains(cases, c => !c.GetProperty("named").GetBoolean());
        Assert.Contains(cases, c => c.GetProperty("config_dirs").GetArrayLength() == 0);
    }

    [Fact]
    public void The_cap_name_is_the_contracts()
    {
        Assert.Equal("profile_gen", ProfileGenSkill.Cap);
        var example = Contract.GetProperty("caps").GetProperty("frame").GetProperty("caps").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.Contains(ProfileGenSkill.Cap, example);
        // The frame a desk with the skill sends carries the name; the one without is frames-v19's and does not.
        var plaintexts = V.GetProperty("caps").GetProperty("plaintexts");
        Assert.Contains("\"" + ProfileGenSkill.Cap + "\"", plaintexts.GetProperty("with-the-skill").GetString());
        Assert.DoesNotContain(ProfileGenSkill.Cap, plaintexts.GetProperty("without-is-frames-v19").GetString());
    }

    [Fact]
    public void The_path_asked_about_is_the_contracts()
    {
        // frames-v20 detection.rules names the path in words; the desk asks about exactly that, under the directory.
        Assert.Contains("skills/profile-gen/SKILL.md", Contract.GetProperty("detection").GetProperty("rules").GetString());
        Assert.Equal("skills/profile-gen/SKILL.md", ProfileGenSkill.RelativePath.Replace('\\', '/'));

        var asked = new List<string>();
        ProfileGenSkill.Installed(new[] { Path.Combine("home", ".claude") }, p => { asked.Add(p); return false; });

        Assert.Equal(new[] { Path.Combine("home", ".claude", "skills", "profile-gen", "SKILL.md") }, asked);
    }

    [Fact]
    public void No_directory_is_not_installed_and_asks_nothing()
    {
        var asked = 0;
        Assert.False(ProfileGenSkill.Installed(Array.Empty<string>(), _ => { asked++; return true; }));
        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_blank_directory_is_skipped_and_never_asked_about()
    {
        // A null, empty or all-space entry is not a directory. Asking about it would test a path relative to
        // wherever the process happens to be running, which could find a skill that is not installed.
        var asked = new List<string>();
        var named = ProfileGenSkill.Installed(new string?[] { null, "", "   ", "real" }, p => { asked.Add(p); return true; });

        Assert.True(named);
        Assert.Equal(new[] { PathUnder("real") }, asked);
    }

    [Fact]
    public void A_directory_is_trimmed_before_it_is_used()
    {
        var asked = new List<string>();
        ProfileGenSkill.Installed(new[] { "  padded  " }, p => { asked.Add(p); return false; });

        Assert.Equal(new[] { PathUnder("padded") }, asked);
    }

    [Fact]
    public void The_first_directory_that_has_it_settles_the_answer()
    {
        var asked = new List<string>();
        var named = ProfileGenSkill.Installed(new[] { "a", "b", "c" }, p => { asked.Add(p); return p == PathUnder("b"); });

        Assert.True(named);
        Assert.Equal(new[] { PathUnder("a"), PathUnder("b") }, asked);   // c is never asked
    }

    [Fact]
    public void Every_directory_is_asked_when_none_has_it()
    {
        var asked = new List<string>();
        var named = ProfileGenSkill.Installed(new[] { "a", "b", "c" }, p => { asked.Add(p); return false; });

        Assert.False(named);
        Assert.Equal(new[] { PathUnder("a"), PathUnder("b"), PathUnder("c") }, asked);
    }
    // ---- the caps frame (frames-v20 `caps`) -------------------------------------------------------------------

    [Fact]
    public void The_caps_frame_with_the_skill_is_the_contracts_bytes_and_without_it_is_frames_v19()
    {
        var p = V.GetProperty("caps").GetProperty("plaintexts");
        string Plain(string name) => p.GetProperty(name).GetString()!;

        Assert.Equal(Plain("with-the-skill"), BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true));
        Assert.Equal(Plain("without-is-frames-v19"), BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true));
        Assert.Equal(Plain("without-is-frames-v19"), BrowseFrames.CapsFor(true, true, true, false));
        Assert.Equal(Plain("without-paperclip"), BrowseFrames.CapsFor(false, interrupt: true, usageRefresh: true, profileGen: true));
        Assert.Equal(Plain("a-desk-with-nothing-else"), BrowseFrames.CapsFrame(ProfileGenSkill.Cap));

        foreach (var plain in p.EnumerateObject())
        {
            var names = JsonDocument.Parse(plain.Value.GetString()!).RootElement.GetProperty("caps").EnumerateArray().Select(n => n.GetString()!).ToArray();
            Assert.Equal(names.Order(StringComparer.Ordinal), names);   // byte order, whichever names a desk has
        }
        // The earlier constants are untouched: a desk that names nothing new still sends what it always did.
        Assert.DoesNotContain(ProfileGenSkill.Cap, BrowseFrames.Caps);
        Assert.DoesNotContain(ProfileGenSkill.Cap, BrowseFrames.CapsFor(true));
    }

    [Fact]
    public void The_sealed_caps_box_carries_the_frame_this_desk_writes()
    {
        // The box's plaintext, written again by the shipped serializer. The box is not opened here: sealing is
        // frames-v4's and the earlier vector tests open theirs.
        var box = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().Single();
        Assert.Equal("caps", box.GetProperty("name").GetString());
        Assert.Equal("state", box.GetProperty("class").GetString());
        Assert.Equal(BrowseFrames.CapsFor(true, interrupt: true, usageRefresh: true, profileGen: true), box.GetProperty("plaintext").GetString());
    }
}
