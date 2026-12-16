using Xunit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Orbweaver;

namespace Orbweaver.Tests;

// CB-560: a status directory in a temp folder, a clock, a process table, a transcript and a
// session list, so every rule of the store runs with no thread, no sleep and no helper.
internal sealed class AskHarness : IDisposable
{
    internal readonly string Root = Path.Combine(Path.GetTempPath(), "ask-" + Guid.NewGuid().ToString("N"));
    internal DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1797372478);
    internal readonly HashSet<int> Alive = new() { 41197, 41516, 40565, 46677, 47319, 47491, 49172, 4242 };
    internal readonly Dictionary<string, AskOverRule.Facts> Facts = new();
    internal readonly Dictionary<string, List<string>> Transcripts = new();
    internal readonly List<string> Log = new();
    // Run on every delay: a test makes the helper "acknowledge" by deleting its request here.
    internal Action<TimeSpan>? OnDelay;
    internal int Delays;
    private int _ids;

    internal AskHarness() { Directory.CreateDirectory(Root); }

    internal string AskDir => Path.Combine(Root, "ask");

    internal AskSeams Seams() => new(() => Now, p => Alive.Contains(p),
        d => { Delays++; OnDelay?.Invoke(d); return Task.CompletedTask; },
        s => Facts.TryGetValue(s, out var f) ? f : new AskOverRule.Facts(false, false, false, null),
        p => Transcripts.TryGetValue(p, out var l) ? l : new List<string>(), 4242, Log.Add,
        HoldSubagentRequests: true);   // the shipped default is off; the subagent tests run with it on

    internal AskRequests Store(bool start = true)
    {
        var s = new AskRequests(Root, Seams());
        if (start) Assert.True(s.Start(timer: false));
        return s;
    }

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ask", name + ".json"));

    // The helper's write: a request file around a payload byte for byte.
    internal string Request(string fixture, out string id, int pid = 41197, long? at = null, long? deadline = null,
        Func<string, string>? edit = null, bool detached = false)
    {
        id = (++_ids).ToString("x32");
        var payload = Fixture(fixture).Trim();
        if (edit is not null) payload = edit(payload);
        var a = at ?? Now.ToUnixTimeSeconds();
        var json = $"{{\"v\":1,\"id\":\"{id}\",\"pid\":{pid},\"at\":{a},\"deadline\":{deadline ?? a + 86400},{(detached ? "\"detached\":true," : "")}\"payload\":{payload}}}";
        Directory.CreateDirectory(AskDir);
        File.WriteAllText(Path.Combine(AskDir, id + ".req.json"), json);
        return json;
    }

    internal string ReqPath(string id) => Path.Combine(AskDir, id + ".req.json");
    internal string AnsPath(string id) => Path.Combine(AskDir, id + ".ans");

    // What the helper does when it has printed its verdict and is ending.
    internal void HelperEnds(string id) => File.Delete(ReqPath(id));

    public void Dispose() { try { Directory.Delete(Root, true); } catch { } }

    internal const string Session1 = "4a9c4185-5f5d-4718-bdac-fdefe3f177cc";
    internal const string Session2 = "7506a84b-94b7-498c-ac26-4d8a34799b6b";
}
