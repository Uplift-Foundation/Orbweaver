using System.Diagnostics;
using System.Security.Cryptography;
using Xunit;

namespace Orbweaver.Tests;

// CB-556: tools/headless-path.sh, the one writer of the marked ~/.zshenv block,
// driven as a real subprocess against a scratch file named by ORBWEAVER_ZSHENV.
// Nothing here ever touches a real ~/.zshenv. macOS only (the script exits 0
// elsewhere), and the paired positive/negative at the end runs a real zsh.
public class HeadlessPathScriptTests : IDisposable
{
    private static readonly string Script = Path.Combine(FindRepoRoot(), "tools", "headless-path.sh");
    private const string Start = "# >>> orbweaver headless-path >>>";
    private const string Created = "# >>> orbweaver headless-path (created this file) >>>";
    private const string End = "# <<< orbweaver headless-path <<<";

    private readonly string _dir = Directory.CreateTempSubdirectory("cb-headless-").FullName;
    private string File_ => Path.Combine(_dir, ".zshenv");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tools", "headless-path.sh"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find tools/headless-path.sh above " + AppContext.BaseDirectory);
    }

    private static (int Exit, string Out, string Err) Run(string target, string verb)
    {
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(Script);
        psi.ArgumentList.Add(verb);
        psi.Environment["ORBWEAVER_ZSHENV"] = target;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, o, e);
    }

    private (int Exit, string Out, string Err) Run(string verb) => Run(File_, verb);

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    // The exact bytes the plan pins.
    private const string Body =
        "# Orbweaver added this block so a command run over ssh without a login shell\n"
        + "# finds tmux and the agent CLIs. Turn it off in Orbweaver's Settings.\n"
        + "for _ow_dir in \"$HOME/.local/bin\" /usr/local/bin /opt/homebrew/sbin /opt/homebrew/bin; do\n"
        + "  if [[ -d $_ow_dir && \":$PATH:\" != *\":$_ow_dir:\"* ]]; then PATH=\"$_ow_dir:$PATH\"; fi\n"
        + "done\n"
        + "unset _ow_dir\n"
        + "export PATH\n";

    [MacZshenvFact]
    public void Add_to_a_missing_file_writes_the_exact_block_with_the_created_marker_and_remove_deletes_the_file()
    {
        Assert.Equal(0, Run("add").Exit);

        Assert.Equal(Created + "\n" + Body + End + "\n", File.ReadAllText(File_));
        Assert.Equal("on\n", Run("status").Out);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(File_));

        Assert.Equal(0, Run("remove").Exit);
        Assert.False(File.Exists(File_));
        Assert.Equal("off\n", Run("status").Out);
    }

    [MacZshenvFact]
    public void A_file_with_no_final_newline_round_trips_byte_for_byte()
    {
        File.WriteAllBytes(File_, "export A=1\nlast line, no newline"u8.ToArray());
        var before = Sha(File_);

        Assert.Equal(0, Run("add").Exit);
        var added = File.ReadAllText(File_);
        Assert.StartsWith(Start + "\n" + Body + End + "\n", added);
        Assert.EndsWith("export A=1\nlast line, no newline", added);

        Assert.Equal(0, Run("remove").Exit);
        Assert.Equal(before, Sha(File_));
    }

    [MacZshenvFact]
    public void Add_twice_leaves_one_block_and_the_bytes_of_the_first_add()
    {
        File.WriteAllText(File_, "alias ll='ls -l'\n");
        Run("add");
        var once = File.ReadAllText(File_);

        Assert.Equal(0, Run("add").Exit);

        Assert.Equal(once, File.ReadAllText(File_));
        Assert.Equal(1, Count(once, Start));
    }

    [MacZshenvFact]
    public void An_old_blocks_contents_are_rewritten_in_place_and_no_other_byte_moves()
    {
        File.WriteAllText(File_, "top\n" + Start + "\nold contents\n" + End + "\nbottom\n");

        Assert.Equal(0, Run("add").Exit);

        Assert.Equal("top\n" + Start + "\n" + Body + End + "\nbottom\n", File.ReadAllText(File_));
    }

    [MacZshenvFact]
    public void Two_well_formed_blocks_collapse_to_one_on_add_and_both_go_on_remove()
    {
        File.WriteAllText(File_, Start + "\nA\n" + End + "\nmid\n" + Start + "\nB\n" + End + "\nend\n");
        var copy = Path.Combine(_dir, "copy");
        File.Copy(File_, copy);

        Run("add");
        Assert.Equal(1, Count(File.ReadAllText(File_), Start));
        Assert.Equal("mid\nend\n".Length, File.ReadAllText(File_).Split(End + "\n")[1].Length);

        Assert.Equal(0, Run(copy, "remove").Exit);
        Assert.Equal("mid\nend\n", File.ReadAllText(copy));
    }

    [MacZshenvTheory]
    [InlineData("start with no end", "a\n# >>> orbweaver headless-path >>>\nb\n")]
    [InlineData("end with no start", "a\n# <<< orbweaver headless-path <<<\nb\n")]
    [InlineData("nested", "# >>> orbweaver headless-path >>>\n# >>> orbweaver headless-path >>>\n# <<< orbweaver headless-path <<<\n")]
    public void Damaged_markers_refuse_with_exit_one_and_write_nothing(string why, string content)
    {
        File.WriteAllText(File_, content);
        var before = Sha(File_);

        foreach (var verb in new[] { "add", "remove", "status" })
        {
            var r = Run(verb);
            Assert.True(r.Exit == 1, why + " " + verb);
            Assert.Contains("damaged markers", r.Err);
            Assert.Equal(before, Sha(File_));
        }
    }

    [MacZshenvFact]
    public void A_symlink_stays_a_link_and_its_target_is_updated()
    {
        var target = Path.Combine(_dir, "real-zshenv");
        File.WriteAllText(target, "export REAL=1\n");
        File.CreateSymbolicLink(File_, "real-zshenv");

        Assert.Equal(0, Run("add").Exit);

        Assert.NotNull(new FileInfo(File_).LinkTarget);
        Assert.Contains(Start, File.ReadAllText(target));

        Assert.Equal(0, Run("remove").Exit);
        Assert.Equal("export REAL=1\n", File.ReadAllText(target));
        Assert.NotNull(new FileInfo(File_).LinkTarget);
    }

    [MacZshenvFact]
    public void The_mode_is_preserved()
    {
        File.WriteAllText(File_, "x\n");
        File.SetUnixFileMode(File_, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Run("add");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));

        Run("remove");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));
    }

    [MacZshenvFact]
    public void Remove_with_no_file_or_no_block_is_a_no_op()
    {
        Assert.Equal(0, Run("remove").Exit);
        Assert.False(File.Exists(File_));

        File.WriteAllText(File_, "x\n");
        var before = Sha(File_);
        Assert.Equal(0, Run("remove").Exit);
        Assert.Equal(before, Sha(File_));
    }

    [MacZshenvFact]
    public void An_unwritable_directory_fails_with_exit_one_and_a_sentence()
    {
        var r = Run(Path.Combine(_dir, "no-such-dir", ".zshenv"), "add");

        Assert.Equal(1, r.Exit);
        Assert.Contains("cannot write beside", r.Err);
    }

    [MacZshenvFact]
    public void An_unknown_verb_prints_usage_and_exits_two()
    {
        var r = Run("frobnicate");

        Assert.Equal(2, r.Exit);
        Assert.Contains("usage: headless-path.sh add|remove|status", r.Err);
    }

    // The block's own effect, in a real zsh with sshd's bare PATH: a fake tool in a
    // scratch ~/.local/bin is found WITH the block and not WITHOUT it (the paired
    // negative), and a nested zsh adds no duplicate. The tool has its own name, not
    // tmux's: a runner with Homebrew's tmux would (correctly) find that one first,
    // because the block puts /opt/homebrew/bin ahead of ~/.local/bin.
    [MacZshenvFact]
    public void The_block_makes_a_bare_zsh_find_a_tool_and_without_it_it_does_not()
    {
        var home = Path.Combine(_dir, "home");
        var bin = Path.Combine(home, ".local", "bin");
        Directory.CreateDirectory(bin);
        var fake = Path.Combine(bin, "owtool556");
        File.WriteAllText(fake, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var zdot = Path.Combine(_dir, "zdot");
        Directory.CreateDirectory(zdot);
        var zshenv = Path.Combine(zdot, ".zshenv");

        string Zsh(string command)
        {
            var psi = new ProcessStartInfo("/usr/bin/env")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var a in new[] { "-i", "HOME=" + home, "PATH=/usr/bin:/bin:/usr/sbin:/sbin", "ZDOTDIR=" + zdot, "/bin/zsh", "-c", command })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Trim();
        }

        Assert.Equal("", Zsh("command -v owtool556"));

        Assert.Equal(0, Run(zshenv, "add").Exit);

        Assert.Equal(fake, Zsh("command -v owtool556"));
        Assert.Equal(1, Count(Zsh("print -r -- $PATH") + ":", bin + ":"));
        Assert.Equal(1, Count(Zsh("/bin/zsh -c 'print -r -- $PATH'") + ":", bin + ":"));

        Assert.Equal(0, Run(zshenv, "remove").Exit);
        Assert.Equal("", Zsh("command -v owtool556"));
    }
}
