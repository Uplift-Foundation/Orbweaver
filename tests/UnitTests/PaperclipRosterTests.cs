using System.Text.Json;
using Xunit;
using static Orbweaver.Tests.PaperclipFx;
using static Orbweaver.PaperclipSessions;

namespace Orbweaver.Tests;

// CB-421: the roster the app remembers between launches, so a key refused (or an
// unreachable Paperclip) at the very first poll after a restart still draws the
// company, dimmed, with the reason, instead of drawing nothing.
[Collection("Settings")]
public class PaperclipRosterTests : IDisposable
{
    private const string Url = "http://192.0.2.10:3100";
    private const string Co = "co1";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cb421-roster-" + Guid.NewGuid().ToString("N"));
    private readonly IRosterStore _was = RosterStore;
    private readonly FileRosterStore _store;

    public PaperclipRosterTests()
    {
        _store = new FileRosterStore(_dir);
        RosterStore = _store;
        ForgetRoster();
        Publish([], PaperclipLink.Off, "off");
    }

    public void Dispose()
    {
        RosterStore = _was;
        Publish([], PaperclipLink.Off, "off");
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static PaperclipConfig Cfg(string url = Url, string company = Co) => new(true, url, company, "KEY", null, "fold");

    private static PaperclipAgent Live(string id, string? lead = null, string state = "idle", string name = "",
        string? task = null, PaperclipMark mark = PaperclipMark.None, string? reason = null, int? budget = null) =>
        new(id, name == "" ? "Agent " + id : name, "engineer", "Engineer", "idle", lead, "paperclip_runner", state, mark, reason,
            [], task, "Bash", Now, "failed", budget, Now, Url + "/EX/agents/" + id, state == "idle" && mark == PaperclipMark.None,
            null, null, 5000, 4200);

    private static readonly PaperclipApi.Company Company = new(Co, "One", "EX");

    // CB-459: a live step over one company, its agents stamped with it, as StepAllAsync publishes them.
    private static MultiState LiveState(params PaperclipAgent[] agents) =>
        Read(MultiState.Initial with
        {
            Companies = [Company], Published = agents.Select(a => Stamp(a, Company)).ToList(),
            Link = PaperclipLink.Connected, Status = "Connected",
        });

    // Every listed company read live this tick, as StepAllAsync leaves it: each with its own published agents.
    private static MultiState Read(MultiState s) => s with
    {
        PerCompany = s.Companies!.ToDictionary(c => c.Id,
            c => PollState.Initial with { CompanyId = c.Id, Published = s.Published!.Where(a => a.CompanyId == c.Id).ToList() }),
    };

    private IReadOnlyList<PaperclipAgent> Remember(params PaperclipAgent[] agents)
    {
        PublishStep(LiveState(agents), Cfg(), [], _store, Now);
        return LoadRemembered(Cfg(), _store);
    }

    private static IReadOnlyList<SessionManager.ScanEntry> Rows() =>
        new PaperclipScan().Entries(Snapshot(), Link, StatusText, "fold", Now, Remembered);

    private static readonly PaperclipAgent[] Team = [Live("lead", name: "Lead"), Live("x", "lead", name: "X"), Live("y", "lead", name: "Y")];

    // ---- the refused / unreachable first poll, with a remembered roster ----

    [Fact]
    public async Task ARefusedKeyAtTheFirstPoll_DrawsTheRememberedCompanyDimmed_WithTheReconnectLine()
    {
        var remembered = Remember(Team);
        Assert.Equal(3, remembered.Count);
        Publish([], PaperclipLink.Off, "off");   // a fresh launch

        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        f.Gets[$"/api/companies/{Co}/agents"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        f.Gets[$"/api/companies/{Co}/live-runs"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        var step = await StepAllAsync(f, Cfg(), MultiState.Initial, Now, default);
        Assert.Equal(PaperclipLink.NeedsReconnect, step.Next.Link);
        Assert.Null(step.Next.Published);

        PublishStep(step.Next, Cfg(), remembered, _store, Now);

        Assert.True(Remembered);
        Assert.Equal(3, Snapshot().Count);
        var rows = Rows();
        Assert.Equal(new[] { "paperclip:lead", "paperclip:x", "paperclip:y" }, rows.Select(r => r.SessionId).ToArray());
        Assert.All(rows, r =>
        {
            Assert.Equal(OrbPresence.Parked, r.Status.Presence);
            Assert.Equal("idle", r.Status.State);
            Assert.Equal(PaperclipMark.None, r.Status.Mark);
            Assert.Null(r.Status.BudgetPercent);
            Assert.Equal(new[] { "Reconnect to Paperclip" }, r.Status.HoverLines.ToArray());
        });
        Assert.Equal("paperclip:lead", rows.Single(r => r.SessionId == "paperclip:x").Status.Lead);   // the picture is kept
    }

    [Fact]
    public async Task AnUnreachablePaperclipAtTheFirstPoll_DrawsThemLikewise_WithTheCantReachLine()
    {
        var remembered = Remember(Team);
        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unreachable, 0, "refused");
        f.Gets[$"/api/companies/{Co}/agents"] = FakePaperclip.Status(PaperclipHttpKind.Unreachable, 0, "refused");
        var step = await StepAllAsync(f, Cfg(), MultiState.Initial, Now, default);
        Assert.Equal(3, remembered.Count);   // the file the test wrote was read back; the next assert is about the publish

        PublishStep(step.Next, Cfg(), remembered, _store, Now);

        Assert.True(Remembered);
        var rows = Rows();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(OrbPresence.Parked, r.Status.Presence);
            Assert.Equal(new[] { "Can't reach 192.0.2.10:3100." }, r.Status.HoverLines.ToArray());
        });
    }

    [Fact]
    public void BeforeTheFirstPoll_TheRememberedCompanyAlreadyDraws_ParkedWithConnecting()
    {
        var remembered = Remember(Team);
        Publish(remembered, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: true);
        var rows = Rows();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(OrbPresence.Parked, r.Status.Presence);
            Assert.Equal(new[] { "Connecting to Paperclip…" }, r.Status.HoverLines.ToArray());
        });
    }

    [Fact]
    public async Task TheControl_WithNoFile_NoOrbsAreDrawn_AsToday()
    {
        Assert.False(File.Exists(_store.Path_));
        var remembered = LoadRemembered(Cfg(), _store);
        Assert.Empty(remembered);

        var f = new FakePaperclip();
        f.Gets["/api/companies"] = FakePaperclip.Status(PaperclipHttpKind.Unauthorized, 401);
        var step = await StepAllAsync(f, Cfg(), MultiState.Initial, Now, default);
        PublishStep(step.Next, Cfg(), remembered, _store, Now);

        Assert.False(Remembered);
        Assert.Empty(Snapshot());
        Assert.Empty(Rows());
    }

    // ---- the live snapshot takes over, and is never displaced ----

    [Fact]
    public void TheFirstSuccessfulRead_ReplacesTheRememberedRows_AndAgentsThatAreGoneDisappear()
    {
        var remembered = Remember(Team);
        Publish(remembered, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: true);
        Assert.Equal(3, Rows().Count);

        // "y" no longer exists in Paperclip.
        PublishStep(LiveState(Live("lead", name: "Lead"), Live("x", "lead", name: "X")), Cfg(), remembered, _store, Now);

        Assert.False(Remembered);
        Assert.Equal(new[] { "lead", "x" }, Snapshot().Select(a => a.Id).ToArray());
        // and the picture on disk follows
        Assert.Equal(new[] { "lead", "x" }, Assert.Single(_store.Load()!.Companies!).Agents.Select(a => a.Id).ToArray());
    }

    [Fact]
    public async Task OnceALiveSnapshotExists_ALaterRefusal_KeepsTheLiveRows_NotTheRememberedOnes()
    {
        var remembered = Remember(Team);
        var live = LiveState(Live("lead", name: "Lead"), Live("x", "lead", name: "X", mark: PaperclipMark.Broke, reason: "boom"));
        PublishStep(live, Cfg(), remembered, _store, Now);
        Assert.False(Remembered);

        // The loop empties its remembered list once live; modelled here as the caller does.
        var refused = live with { Link = PaperclipLink.NeedsReconnect, Status = "Reconnect to Paperclip" };
        PublishStep(refused, Cfg(), [], _store, Now);

        Assert.False(Remembered);
        Assert.Equal(new[] { "lead", "x" }, Snapshot().Select(a => a.Id).ToArray());   // two, not the remembered three
        await Task.CompletedTask;
    }

    [Fact]
    public void ARememberedPublish_IsAChangeTheScanIsToldAbout_AndTheLiveOneAfterItToo()
    {
        var count = 0;
        Action handler = () => Interlocked.Increment(ref count);
        Changed += handler;
        try
        {
            var rows = Remember(Team);
            count = 0;
            Publish(rows, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: true);
            Assert.Equal(1, count);
            Publish(rows, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: true);
            Assert.Equal(1, count);                                                    // unchanged: nothing
            Publish(rows, PaperclipLink.Connecting, "Connecting to Paperclip…", remembered: false);
            Assert.Equal(2, count);                                                    // same rows, now live
        }
        finally { Changed -= handler; }
    }

    // ---- what is written, and how ----

    [Fact]
    public void TheFileHoldsOnlyWhatDrawsSleepingOrbs_NoTaskSpendErrorKeyOrAdapter()
    {
        var secretKey = "KEY";
        var agents = new[]
        {
            Live("lead", name: "Lead", task: "SECRET TASK TEXT", mark: PaperclipMark.Broke, reason: "SECRET ERROR REASON", budget: 84),
            Live("x", "lead", name: "X"),
        };
        PublishStep(LiveState(agents), Cfg(), [], _store, Now);

        var json = File.ReadAllText(_store.Path_);
        Assert.DoesNotContain("SECRET TASK TEXT", json);
        Assert.DoesNotContain("SECRET ERROR REASON", json);
        Assert.DoesNotContain(secretKey, json);
        Assert.DoesNotContain("paperclip_runner", json);   // adapterType, whose config carries local paths
        Assert.DoesNotContain("4200", json);               // spend
        Assert.DoesNotContain("Bash", json);               // activity

        using var doc = JsonDocument.Parse(json);
        // CB-459: every company under Companies; the old single-company fields are never written.
        Assert.Equal(new[] { "Companies", "SavedUtc", "Url" },
            doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        var company = doc.RootElement.GetProperty("Companies")[0];
        Assert.Equal(new[] { "Agents", "CompanyId", "IssuePrefix", "Name" },
            company.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        var first = company.GetProperty("Agents")[0];
        Assert.Equal(new[] { "Id", "Name", "ReportsTo", "Role", "Title" },
            first.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal("http://192.0.2.10:3100", doc.RootElement.GetProperty("Url").GetString());
        Assert.Equal(("co1", "One", "EX"), (company.GetProperty("CompanyId").GetString(),
            company.GetProperty("Name").GetString(), company.GetProperty("IssuePrefix").GetString()));
    }

    [Fact]
    public void RememberedRows_AreSleepingOrbs_WithPageUrlsFromThePrefix_StampedWithTheSaveTime()
    {
        var rows = Remember(Team);
        var a = rows.Single(r => r.Id == "x");
        Assert.Equal(("idle", PaperclipMark.None, true, "lead"), (a.State, a.Mark, a.Sleeping, a.ReportsTo));
        Assert.Empty(a.Needs);
        Assert.Null(a.BudgetPercent);
        Assert.Equal("http://192.0.2.10:3100/EX/agents/x", a.Url);
        Assert.Equal(Now, a.LastActivity);                // the picture's own time, never "now"
        Assert.Equal("X", a.Name);
        Assert.Equal(("engineer", "Engineer"), (a.Role, a.Title));
        Assert.Equal(("co1", "One"), (a.CompanyId, a.CompanyName));   // CB-459: folds into its own company's lead
    }

    [Fact]
    public void AnUnchangedRoster_IsNotRewritten_AChangedOneIs()
    {
        var counting = new CountingStore();
        PublishStep(LiveState(Team), Cfg(), [], counting, Now);
        PublishStep(LiveState(Team), Cfg(), [], counting, Now.AddMinutes(1));
        PublishStep(LiveState(Live("lead", name: "Lead"), Live("x", "lead", name: "X"), Live("y", "lead", name: "Y", task: "task text only")), Cfg(), [], counting, Now.AddMinutes(2));
        Assert.Equal(1, counting.Saves);                                  // task text is not part of the picture

        PublishStep(LiveState(Live("lead", name: "Lead"), Live("x", "lead", name: "X Renamed"), Live("y", "lead", name: "Y")), Cfg(), [], counting, Now.AddMinutes(3));
        Assert.Equal(2, counting.Saves);
    }

    private sealed class CountingStore : IRosterStore
    {
        internal int Saves;
        public RosterFile? Load() => null;
        public bool Save(RosterFile roster) { Saves++; return true; }
        public void Delete() { }
    }

    // CB-451: a save that fails (the store swallows IO errors by design, as a loaded host
    // makes them happen) must not be counted as written. The poll publishes the same live
    // roster every few seconds; if the first save was lost and the signature was already
    // taken, the roster was never retried until some agent changed, and the next launch's
    // first poll drew nothing.
    [Fact]
    public void ASaveThatFailsOnce_IsRetriedByTheNextPoll_WhileTheRosterIsUnchanged()
    {
        var flaky = new FlakyStore { FailNext = true };
        PublishStep(LiveState(Team), Cfg(), [], flaky, Now);
        Assert.Null(flaky.Held);                                          // the first save was lost

        PublishStep(LiveState(Team), Cfg(), [], flaky, Now.AddSeconds(5));   // same roster, next poll

        Assert.NotNull(flaky.Held);
        Assert.Equal(3, LoadRemembered(Cfg(), flaky).Count);
    }

    private sealed class FlakyStore : IRosterStore
    {
        internal bool FailNext;
        internal RosterFile? Held;
        public RosterFile? Load() => Held;
        public bool Save(RosterFile roster)
        {
            if (FailNext) { FailNext = false; return false; }   // swallowed, as FileRosterStore does
            Held = roster;
            return true;
        }
        public void Delete() => Held = null;
    }

    [Fact]
    public void NoCompanyListYet_NothingIsRemembered()
    {
        var counting = new CountingStore();
        PublishStep(LiveState(Team) with { Companies = null }, Cfg(), [], counting, Now);
        PublishStep(LiveState(Team) with { Companies = [] }, Cfg(), [], counting, Now);
        Assert.Equal(0, counting.Saves);
    }

    [UnixModeFact]
    public void TheFileIsCreatedOwnerOnly_0600()
    {
        Remember(Team);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_store.Path_));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [WindowsAclFact]
    public void TheFileIsCreatedOwnerOnly_AclInheritanceOff()
    {
        Remember(Team);
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var security = new FileInfo(_store.Path_).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.Single(security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>());
        Assert.Equal(me, rule.IdentityReference);
    }

    // ---- ignored, and removed ----

    [Fact]
    public void ACorruptOrUnreadableFile_IsIgnoredSilently()
    {
        Directory.CreateDirectory(_dir);
        foreach (var junk in new[] { "{{{ not json", "", "null", "[]", "{\"Url\":5}" })
        {
            File.WriteAllText(_store.Path_, junk);
            Assert.Empty(LoadRemembered(Cfg(), _store));
        }
        Assert.Null(new FileRosterStore(Path.Combine(_dir, "nope")).Load());
    }

    [Fact]
    public void AStoreThatThrows_IsIgnoredToo()
    {
        Assert.Empty(PaperclipRoster.Remembered(new ThrowingStore(), Url, out var file));
        Assert.Null(file);
    }

    private sealed class ThrowingStore : IRosterStore
    {
        public RosterFile? Load() => throw new IOException();
        public bool Save(RosterFile roster) => throw new IOException();
        public void Delete() => throw new IOException();
    }

    [Fact]
    public void AFileForAnotherAddress_IsIgnored_AndRemoved_TheCompanyIsNeverMatched()
    {
        Remember(Team);
        Assert.Empty(LoadRemembered(Cfg(url: "http://elsewhere:3100"), _store));
        Assert.False(File.Exists(_store.Path_));

        // CB-459: every company is drawn, so whatever the config's company says, the file stands.
        Remember(Team);
        Assert.Equal(3, LoadRemembered(Cfg(company: "other"), _store).Count);
        Assert.Equal(3, LoadRemembered(Cfg(company: ""), _store).Count);
        Assert.True(File.Exists(_store.Path_));
    }

    [Fact]
    public void TheAddressIsMatchedSpellingInsensitively()
    {
        Remember(Team);
        Assert.Equal(3, LoadRemembered(Cfg(url: "HTTP://192.0.2.10:3100/"), _store).Count);
    }

    [Fact]
    public void ARowWithNoId_IsDropped_TheRestAreKept()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_store.Path_, JsonSerializer.Serialize(new RosterFile("http://192.0.2.10:3100", Now,
            [new(Co, "One", "EX", [new("", "No id", "r", "t", null), new("a", "A", "r", "t", null)])])));
        Assert.Equal("a", Assert.Single(LoadRemembered(Cfg(), _store)).Id);
    }

    [Fact]
    public void ForgetRoster_RemovesTheFile_AndAnAbsentOneIsNotAnError()
    {
        Remember(Team);
        Assert.True(File.Exists(_store.Path_));
        ForgetRoster();
        Assert.False(File.Exists(_store.Path_));
        ForgetRoster();
    }

    [Fact]
    public void FileStoreOperations_NeverThrow_WhenTheDirectoryCannotBeUsed()
    {
        var blocker = Path.Combine(Path.GetTempPath(), "cb421-roster-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "a file where a directory should be");
        try
        {
            var store = new FileRosterStore(Path.Combine(blocker, "sub"));
            Assert.False(store.Save(new RosterFile(Url, Now, [])));
            Assert.Null(store.Load());
            store.Delete();
        }
        finally { File.Delete(blocker); }
    }

    [Fact]
    public void TheNullStore_RemembersNothing()
    {
        var n = new NullRosterStore();
        Assert.True(n.Save(new RosterFile(Url, Now, [])));
        Assert.Null(n.Load());
        n.Delete();
    }

    // ---- CB-459: every company, and the file written before it ----

    private static readonly PaperclipApi.Company Second = new("co2", "Two", "TW");

    [Fact]
    public void EveryCompanyIsRemembered_InTheListsOrder_AndEachRowComesBackWithItsCompany()
    {
        var state = Read(MultiState.Initial with
        {
            Companies = [Company, Second],
            Published = [Stamp(Live("lead", name: "Lead"), Company), Stamp(Live("ceo", name: "CEO"), Second),
                Stamp(Live("x", "lead", name: "X"), Company)],
            Link = PaperclipLink.Connected, Status = "Connected",
        });
        PublishStep(state, Cfg(), [], _store, Now);

        var file = _store.Load()!;
        Assert.Equal(new[] { ("co1", "One", "EX"), ("co2", "Two", "TW") },
            file.Companies!.Select(c => (c.CompanyId, c.Name, c.IssuePrefix)).ToArray());
        Assert.Equal(new[] { "lead", "x" }, file.Companies![0].Agents.Select(a => a.Id).ToArray());

        var rows = LoadRemembered(Cfg(), _store);
        Assert.Equal(new[] { ("lead", "co1", "One"), ("x", "co1", "One"), ("ceo", "co2", "Two") },
            rows.Select(r => (r.Id, r.CompanyId!, r.CompanyName!)).ToArray());
        Assert.Equal("http://192.0.2.10:3100/TW/agents/ceo", rows.Single(r => r.Id == "ceo").Url);
    }

    [Fact]
    public void AFileInTheOldOneCompanyShape_StillLoads_AsOneUnnamedCompany_AndTheNextLiveSaveRewritesIt()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_store.Path_, "{\"Url\":\"http://192.0.2.10:3100\",\"CompanyId\":\"co1\",\"IssuePrefix\":\"EX\","
            + "\"SavedUtc\":\"2026-11-20T10:00:00Z\",\"Agents\":[{\"Id\":\"lead\",\"Name\":\"Lead\",\"Role\":\"ceo\",\"Title\":\"CEO\",\"ReportsTo\":null},"
            + "{\"Id\":\"x\",\"Name\":\"X\",\"Role\":\"r\",\"Title\":\"t\",\"ReportsTo\":\"lead\"}]}");

        var rows = LoadRemembered(Cfg(), _store);
        Assert.Equal(new[] { "lead", "x" }, rows.Select(r => r.Id).ToArray());
        Assert.All(rows, r => Assert.Equal(("co1", (string?)null), (r.CompanyId, r.CompanyName)));
        Assert.Equal("http://192.0.2.10:3100/EX/agents/x", rows[1].Url);

        // The first live read differs only in the shape (the name is new), so it is written, in the new shape.
        PublishStep(LiveState(Live("lead", name: "Lead"), Live("x", "lead", name: "X")), Cfg(), rows, _store, Now);
        var json = File.ReadAllText(_store.Path_);
        Assert.Contains("\"Companies\"", json);
        Assert.DoesNotContain("\"IssuePrefix\":\"EX\",\"SavedUtc", json);
        Assert.Equal("One", Assert.Single(_store.Load()!.Companies!).Name);
    }

    [Fact]
    public void AnOldFileWithNoCompanyOrPrefix_LoadsWithNoCompany_AndAFileInNeitherShapeIsNothing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_store.Path_, "{\"Url\":\"http://192.0.2.10:3100\",\"SavedUtc\":\"2026-11-20T10:00:00Z\","
            + "\"Agents\":[{\"Id\":\"a\",\"Name\":\"A\",\"Role\":\"r\",\"Title\":\"t\",\"ReportsTo\":null}]}");
        var row = Assert.Single(LoadRemembered(Cfg(), _store));
        Assert.Null(row.CompanyId);

        File.WriteAllText(_store.Path_, "{\"Url\":\"http://192.0.2.10:3100\",\"SavedUtc\":\"2026-11-20T10:00:00Z\"}");
        Assert.Empty(LoadRemembered(Cfg(), _store));
        Assert.Empty(PaperclipRoster.CompaniesOf(new RosterFile(Url, Now, null)));

        // A company entry with no agents list, or a null entry, is skipped; the rest stand.
        File.WriteAllText(_store.Path_, "{\"Url\":\"http://192.0.2.10:3100\",\"SavedUtc\":\"2026-11-20T10:00:00Z\",\"Companies\":["
            + "null,{\"CompanyId\":\"co9\",\"Name\":\"Nine\",\"IssuePrefix\":\"N\"},"
            + "{\"CompanyId\":null,\"Name\":null,\"IssuePrefix\":null,\"Agents\":[{\"Id\":\"b\",\"Name\":\"B\",\"Role\":\"r\",\"Title\":\"t\",\"ReportsTo\":null}]}]}");
        var b = Assert.Single(LoadRemembered(Cfg(), _store));
        Assert.Equal(("b", (string?)null, (string?)null), (b.Id, b.CompanyId, b.CompanyName));
    }

    [Fact]
    public void TheSignatureCoversEveryCompany_SoAnAgentMovingToAnotherCompanyIsRewritten()
    {
        var counting = new CountingStore();
        MultiState Two(string xIn) => Read(MultiState.Initial with
        {
            Companies = [Company, Second],
            Published = [Stamp(Live("lead", name: "Lead"), Company), Stamp(Live("x", name: "X"), xIn == "co1" ? Company : Second)],
            Link = PaperclipLink.Connected, Status = "Connected",
        });
        PublishStep(Two("co1"), Cfg(), [], counting, Now);
        PublishStep(Two("co1"), Cfg(), [], counting, Now.AddSeconds(2));
        Assert.Equal(1, counting.Saves);
        PublishStep(Two("co2"), Cfg(), [], counting, Now.AddSeconds(4));
        Assert.Equal(2, counting.Saves);
    }
}
