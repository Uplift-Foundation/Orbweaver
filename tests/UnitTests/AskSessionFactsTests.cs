using System.Collections.Generic;
using System.IO;
using Orbweaver;
using System;
using Xunit;

namespace Orbweaver.Tests;

// AskSessionFacts decides whether a session has ended, so a question about a live session is never
// closed by a missed read. Real files in scratch folders; the process check is a delegate.
public sealed class AskSessionFactsTests : System.IDisposable
{
    private readonly string _new = Path.Combine(Path.GetTempPath(), "facts-" + System.Guid.NewGuid().ToString("N"));
    private readonly string _legacy = Path.Combine(Path.GetTempPath(), "facts-" + System.Guid.NewGuid().ToString("N"));
    private const string Sid = "4a9c4185-5f5d-4718-bdac-fdefe3f177cc";

    public AskSessionFactsTests() { Directory.CreateDirectory(_new); Directory.CreateDirectory(_legacy); }
    public void Dispose() { try { Directory.Delete(_new, true); Directory.Delete(_legacy, true); } catch { } }

    private AskOverRule.Facts Read(string id = Sid, System.Func<int, bool>? alive = null) =>
        AskSessionFacts.Read(new[] { _new, _legacy }, id, alive ?? (_ => true));

    private string Put(string dir, string json) { var p = Path.Combine(dir, Sid + ".txt"); File.WriteAllText(p, json); return p; }

    [Theory]
    [InlineData("../x")]
    [InlineData("a b")]
    [InlineData("")]
    public void An_id_of_the_wrong_shape_is_gone(string id) => Assert.True(Read(id).StatusGone);

    [Fact]
    public void No_file_in_either_folder_is_gone()
    {
        var f = Read();
        Assert.True(f.StatusGone);
        Assert.False(f.Idle); Assert.False(f.ProcessDead); Assert.Null(f.TranscriptPath);
    }

    [Fact]
    public void A_file_only_in_the_legacy_folder_is_found()
    {
        Put(_legacy, "{\"state\":\"working\"}");
        Assert.False(Read().StatusGone);
    }

    [Fact]
    public void The_current_folder_wins_over_the_legacy_one()
    {
        Put(_new, "{\"state\":\"idle\"}");
        Put(_legacy, "{\"state\":\"working\"}");
        Assert.True(Read().Idle);
    }

    [Theory]
    [InlineData("idle", true)]
    [InlineData("working", false)]
    public void Idle_is_what_the_state_says(string state, bool idle) =>
        Assert.Equal(idle, ReadWith("{\"state\":\"" + state + "\"}").Idle);

    private AskOverRule.Facts ReadWith(string json, System.Func<int, bool>? alive = null) { Put(_new, json); return Read(alive: alive); }

    [Fact]
    public void A_session_process_that_is_not_running_is_dead_one_that_is_running_is_not()
    {
        Assert.True(ReadWith("{\"session_pid\":4242}", p => p != 4242).ProcessDead);
        Assert.False(ReadWith("{\"session_pid\":4242}", p => p == 4242).ProcessDead);
    }

    [Fact]
    public void Pid_zero_or_none_names_no_process_so_is_never_dead_and_the_check_is_not_asked()
    {
        var asked = new List<int>();
        Assert.False(ReadWith("{\"state\":\"idle\"}", p => { asked.Add(p); return false; }).ProcessDead);
        Assert.False(ReadWith("{\"session_pid\":0}", p => { asked.Add(p); return false; }).ProcessDead);
        Assert.Empty(asked);
    }

    [Fact]
    public void The_transcript_path_is_carried_when_present_and_null_when_empty_or_absent()
    {
        Assert.Equal("/t/a.jsonl", ReadWith("{\"transcript_path\":\"/t/a.jsonl\"}").TranscriptPath);
        Assert.Null(ReadWith("{\"transcript_path\":\"\"}").TranscriptPath);
        Assert.Null(ReadWith("{}").TranscriptPath);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("null")]
    [InlineData("")]
    public void A_file_that_says_nothing_usable_is_not_gone_not_idle_not_dead(string json)
    {
        var f = ReadWith(json, _ => false);
        Assert.False(f.StatusGone); Assert.False(f.Idle); Assert.False(f.ProcessDead); Assert.Null(f.TranscriptPath);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_not_gone_not_idle_not_dead()
    {
        var path = Put(_new, "{\"state\":\"idle\",\"session_pid\":4242}");
        // Windows refuses a read while another handle holds the file; elsewhere a mode of 000 does.
        using var hold = OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            if (!OperatingSystem.IsWindows() && Environment.UserName == "root") return;   // root reads anything
            var f = Read(alive: _ => false);
            Assert.False(f.StatusGone); Assert.False(f.Idle); Assert.False(f.ProcessDead);
        }
        finally { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }
}
