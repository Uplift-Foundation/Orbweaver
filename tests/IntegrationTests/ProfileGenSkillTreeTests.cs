using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-506 (frames-v20 `detection.rules`): the file test the desk really uses, over a real tree with real links.
/// The pure decision is unit-tested against the contract's table; what only a disk can show is that "a regular
/// file with every link followed" means what it says on this platform. Each refusal sits beside a control that
/// passes in the same tree, so a false cannot be an empty or mis-built tree.
/// </summary>
public sealed class ProfileGenSkillTreeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cb506-profile-gen-" + Guid.NewGuid().ToString("N"));

    public ProfileGenSkillTreeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Config(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SkillDir(string config) => Path.Combine(config, "skills", "profile-gen");
    private static string SkillFile(string config) => Path.Combine(config, ProfileGenSkill.RelativePath);

    // A config directory with the skill installed as a plain folder holding SKILL.md.
    private string WithRealSkill(string name)
    {
        var config = Config(name);
        Directory.CreateDirectory(SkillDir(config));
        File.WriteAllText(SkillFile(config), "---\nname: profile-gen\n---\n");
        return config;
    }

    private static bool Installed(params string[] configs) => ProfileGenSkill.Installed(configs, ProfileGenSkill.IsRegularFile);

    [Fact]
    public void A_skill_folder_holding_SKILL_md_is_installed()
    {
        Assert.True(Installed(WithRealSkill("claude")));
    }

    [Fact]
    public void No_skill_is_not_installed()
    {
        // The negative control for every positive here: a config directory that exists and has no skill.
        var config = Config("claude");
        Directory.CreateDirectory(Path.Combine(config, "skills"));

        Assert.False(Installed(config));
    }

    [Fact]
    public void A_skill_folder_that_is_a_link_to_a_clone_is_installed()
    {
        // The usual install: ~/.claude/skills/profile-gen is a symbolic link to a checkout elsewhere.
        var clone = Path.Combine(_root, "Source", "ProfileGenSkill");
        Directory.CreateDirectory(clone);
        File.WriteAllText(Path.Combine(clone, "SKILL.md"), "---\nname: profile-gen\n---\n");
        var config = Config("claude");
        Directory.CreateDirectory(Path.Combine(config, "skills"));
        Directory.CreateSymbolicLink(SkillDir(config), clone);

        Assert.True(Installed(config));
    }

    [Fact]
    public void A_SKILL_md_that_is_a_link_to_a_file_is_installed()
    {
        var real = Path.Combine(_root, "elsewhere.md");
        File.WriteAllText(real, "---\nname: profile-gen\n---\n");
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        File.CreateSymbolicLink(SkillFile(config), real);

        Assert.True(Installed(config));
    }

    [Fact]
    public void A_link_to_a_link_to_a_file_is_installed()
    {
        // "Every symbolic link followed": the final target decides, however many hops there are.
        var real = Path.Combine(_root, "elsewhere.md");
        File.WriteAllText(real, "x");
        var middle = Path.Combine(_root, "middle.md");
        File.CreateSymbolicLink(middle, real);
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        File.CreateSymbolicLink(SkillFile(config), middle);

        Assert.True(Installed(config));
    }

    [Fact]
    public void A_SKILL_md_link_whose_target_is_gone_is_not_installed()
    {
        var gone = Path.Combine(_root, "deleted.md");
        File.WriteAllText(gone, "x");
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        File.CreateSymbolicLink(SkillFile(config), gone);
        Assert.True(Installed(config));           // control: with its target present the same link is installed

        File.Delete(gone);

        Assert.False(Installed(config));
    }

    [Fact]
    public void A_skill_folder_link_whose_target_is_gone_is_not_installed()
    {
        var clone = Path.Combine(_root, "Source", "ProfileGenSkill");
        Directory.CreateDirectory(clone);
        File.WriteAllText(Path.Combine(clone, "SKILL.md"), "x");
        var config = Config("claude");
        Directory.CreateDirectory(Path.Combine(config, "skills"));
        Directory.CreateSymbolicLink(SkillDir(config), clone);
        Assert.True(Installed(config));           // control

        Directory.Delete(clone, recursive: true);

        Assert.False(Installed(config));
    }

    [Fact]
    public void A_directory_named_SKILL_md_is_not_installed()
    {
        var config = Config("claude");
        Directory.CreateDirectory(SkillFile(config));

        Assert.False(Installed(config));
    }

    [Fact]
    public void A_SKILL_md_link_to_a_directory_is_not_installed()
    {
        var folder = Path.Combine(_root, "a-folder");
        Directory.CreateDirectory(folder);
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        Directory.CreateSymbolicLink(SkillFile(config), folder);

        Assert.False(Installed(config));
    }

    [Fact]
    public void A_skill_folder_without_SKILL_md_is_not_installed()
    {
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        File.WriteAllText(Path.Combine(SkillDir(config), "README.md"), "x");

        Assert.False(Installed(config));
    }

    [Fact]
    public void Links_that_loop_are_not_installed_and_do_not_throw()
    {
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        var other = Path.Combine(_root, "loop.md");
        File.CreateSymbolicLink(SkillFile(config), other);
        File.CreateSymbolicLink(other, SkillFile(config));

        Assert.False(Installed(config));
    }

    [Fact]
    public void Another_skill_with_a_similar_name_is_not_this_one()
    {
        var config = Config("claude");
        Directory.CreateDirectory(Path.Combine(config, "skills", "profile-gen-old"));
        File.WriteAllText(Path.Combine(config, "skills", "profile-gen-old", "SKILL.md"), "x");

        Assert.False(Installed(config));
    }

    [Fact]
    public void Only_a_later_config_directory_having_it_is_enough()
    {
        // One answer per desk: a second profile's skill counts although the default directory has none.
        var first = Config("claude");
        var second = WithRealSkill("claude-work");

        Assert.False(Installed(first));           // control: the first alone is not installed
        Assert.True(Installed(first, second));
    }

    [Fact]
    public void A_config_directory_that_does_not_exist_is_not_installed()
    {
        Assert.False(Installed(Path.Combine(_root, "never-made")));
    }

    [Fact]
    public void Nothing_is_read_from_the_file()
    {
        // frames-v20: "Nothing is read from the file: its presence is the whole test." An empty SKILL.md counts.
        var config = Config("claude");
        Directory.CreateDirectory(SkillDir(config));
        File.WriteAllBytes(SkillFile(config), []);

        Assert.True(Installed(config));
    }

    [Fact]
    public void The_desks_own_answer_follows_the_config_directories_it_enumerates()
    {
        // InstalledOnThisDesk asks LocalPersona.UserConfigDirs, whose first entry is CLAUDE_CONFIG_DIR when set.
        // Given a home with no config directory of its own, that one directory decides, and the control without
        // the skill shows the directory really is what was asked.
        var home = Config("home");
        var with = WithRealSkill("claude");
        var without = Config("bare");

        Assert.True(ProfileGenSkill.InstalledOnThisDesk(with, home));
        Assert.False(ProfileGenSkill.InstalledOnThisDesk(without, home));
    }
}
