using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

// CB-437: the orb-probe client's half of the orb-menu test seam.
public class OrbProbeClientTests
{
    private static string Scratch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb437-orbprobe-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TheSettingsDirectoryIsTheOverrideThenTheLegacyOverrideThenAppData()
    {
        Assert.Equal("/a", OrbProbeClient.SettingsDir(n => n == "ORBWEAVER_SETTINGS_DIR" ? "/a" : "/b"));
        Assert.Equal("/b", OrbProbeClient.SettingsDir(n => n == "CLAUDE_BUDDY_SETTINGS_DIR" ? "/b" : null));
        Assert.EndsWith("Orbweaver", OrbProbeClient.SettingsDir(_ => null));
    }

    [Fact]
    public void TheCommandIsOneJsonLineTheAppsOwnHandlerReads()
    {
        var line = OrbProbeClient.Command("c1", "click", "rc:x", "end");
        var root = JsonDocument.Parse(line).RootElement;
        Assert.Equal(["c1", "click", "rc:x", "end"],
            new[] { "id", "op", "key", "header" }.Select(n => root.GetProperty(n).GetString()));
    }

    [Fact]
    public async Task SendWritesTheCommandAndReturnsTheAnswerCarryingItsId()
    {
        var dir = Scratch();
        try
        {
            // A stand-in app: answers the id it finds in the command file, after an answer for another id.
            var app = Task.Run(async () =>
            {
                var cmd = Path.Combine(dir, OrbProbeClient.CommandFile);
                while (!File.Exists(cmd)) await Task.Delay(5);
                File.AppendAllText(Path.Combine(dir, OrbProbeClient.AnswerFile), "{\"id\":\"other\",\"ok\":true}\n{\"id\":\"mine\",\"ok\":true}\n");
            });

            var answer = await OrbProbeClient.SendAsync(dir, "menu", "k", "", TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10), id: "mine");
            await app;

            Assert.Equal("{\"id\":\"mine\",\"ok\":true}", answer);
            Assert.Contains("\"op\":\"menu\"", File.ReadAllText(Path.Combine(dir, OrbProbeClient.CommandFile)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AwaitFinalPrintsEachRowReportInOrderAndStopsAtTheFinalOne()
    {
        var dir = Scratch();
        try
        {
            File.WriteAllLines(Path.Combine(dir, OrbProbeClient.AnswerFile),
            [
                "{\"id\":\"c\",\"op\":\"click\",\"ok\":true}",
                "{\"id\":\"c\",\"op\":\"row\",\"header\":\"Ending on mini…\",\"final\":false}",
                "{\"id\":\"z\",\"op\":\"row\",\"header\":\"someone else\",\"final\":true}",
                "{\"id\":\"c\",\"op\":\"row\",\"header\":\"Couldn't end: gone.\",\"final\":true}",
            ]);
            var seen = new List<string>();

            var last = await OrbProbeClient.AwaitFinalAsync(dir, "c", TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5), seen.Add);

            Assert.Equal(2, seen.Count);
            Assert.Contains("Ending on mini", seen[0]);
            Assert.Equal(seen[1], last);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AwaitFinalReturnsNullWhenNoFinalReportComes()
    {
        var dir = Scratch();
        try
        {
            File.WriteAllText(Path.Combine(dir, OrbProbeClient.AnswerFile), "{\"id\":\"c\",\"op\":\"row\",\"final\":false}\n");
            Assert.Null(await OrbProbeClient.AwaitFinalAsync(dir, "c", TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5), _ => { }));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SendReturnsNullWhenTheAppNeverAnswers()
    {
        var dir = Scratch();
        try
        {
            Assert.Null(await OrbProbeClient.SendAsync(dir, "read", "k", "end", TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(10)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheEndRowHeaderIsReadOffAnAnswerAndWorkingIsTheOnlyUnsettledWording()
    {
        Assert.Equal("Ending on mini…", OrbProbeClient.HeaderOf("{\"rows\":[{\"header\":\"Ending on mini…\"}]}"));
        Assert.Null(OrbProbeClient.HeaderOf(null));
        Assert.Null(OrbProbeClient.HeaderOf("{\"ok\":false,\"error\":\"no such orb\"}"));
        Assert.Null(OrbProbeClient.HeaderOf("{\"rows\":[]}"));

        Assert.False(OrbProbeClient.Settled("Ending on mini…"));
        Assert.False(OrbProbeClient.Settled(null));
        Assert.True(OrbProbeClient.Settled("Couldn't end: it is gone."));
        Assert.True(OrbProbeClient.Settled("End this session"));
    }
}
