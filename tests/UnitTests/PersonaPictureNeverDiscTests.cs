using System.Text;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-553 addendum (Warren, 2026-12-13): while a picture file is readable and decodes, the roster always
/// carries a hash for it. The store may forget a bundle, never the answer.
/// </summary>
public class PersonaPictureNeverDiscTests
{
    private sealed class World
    {
        public readonly Dictionary<string, (long, DateTime)> Stats = new();
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<Action> Workers = [];
        public Func<byte[], PersonaImageBundle?> Build = b => PictureBundle(b);
        public readonly PersonaImageStore Store;

        public World() => Store = new PersonaImageStore(
            p => Stats.TryGetValue(p, out var s) ? s : null, p => Files.GetValueOrDefault(p), b => Build(b), Workers.Add, _ => { });

        public void Put(string path, string content, int at = 0)
        {
            Files[path] = Encoding.UTF8.GetBytes(content);
            Stats[path] = (content.Length, DateTime.UnixEpoch.AddSeconds(at));
        }

        public void RunAll()
        {
            var w = Workers.ToList();
            Workers.Clear();
            w.ForEach(a => a());
        }
    }

    private static PersonaImageBundle PictureBundle(byte[] source) =>
        new(PersonaImageBundle.HashOf(source), 24, 24, [new PersonaFrames.Frame(0, new byte[10])]);

    private static string HashOf(string content) => PersonaImageBundle.HashOf(Encoding.UTF8.GetBytes(content));

    [Fact]
    public void Forty_pictures_round_robin_against_a_capacity_of_32_never_answer_null_once_built()
    {
        var w = new World();
        const int n = 40;
        for (var i = 0; i < n; i++) w.Put($"/p/{i}.gif", "picture " + i);
        for (var i = 0; i < n; i++) w.Store.Offer($"/p/{i}.gif");
        w.RunAll();
        Assert.Equal(PersonaImageStore.Capacity, w.Store.Count);                // 8 were let go

        for (var round = 0; round < 5; round++)
            for (var i = 0; i < n; i++)
                Assert.Equal(HashOf("picture " + i), w.Store.Offer($"/p/{i}.gif"));
        Assert.Empty(w.Workers);                                                // and not one rebuild to do it
    }

    [Fact]
    public void An_evicted_picture_is_fetched_by_its_hash_and_served_again()
    {
        var w = new World();
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { w.Put($"/p/{i}.gif", "picture " + i); w.Store.Offer($"/p/{i}.gif"); }
        w.RunAll();
        var zero = HashOf("picture 0");
        Assert.Equal(PersonaImageStore.Capacity, w.Store.Count);                // picture 0 is the one that went

        var served = w.Store.ById(zero);

        Assert.NotNull(served);
        Assert.Equal(zero, served!.Hash);
        Assert.Equal(zero, w.Store.Offer("/p/0.gif"));
    }

    [Fact]
    public void A_hash_is_the_same_after_a_restart_because_it_is_the_hash_of_the_source_bytes()
    {
        var before = new World();
        before.Put("/p/a.gif", "the same picture");
        before.Store.Offer("/p/a.gif");
        before.RunAll();
        var restarted = new World();                                             // a new process: nothing remembered
        restarted.Put("/p/a.gif", "the same picture", at: 99);                   // even the mtime differs
        restarted.Store.Offer("/p/a.gif");
        restarted.RunAll();

        Assert.Equal(before.Store.Offer("/p/a.gif"), restarted.Store.Offer("/p/a.gif"));
        Assert.Equal(HashOf("the same picture"), restarted.Store.Offer("/p/a.gif"));
    }

    [Fact]
    public void A_deleted_file_goes_to_null_and_its_hash_is_no_longer_served()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        var a = HashOf("A");
        Assert.Equal(a, w.Store.Offer("/p/a.gif"));
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { w.Put($"/q/{i}.gif", "other " + i); w.Store.Offer($"/q/{i}.gif"); }
        w.RunAll();                                                              // a is evicted

        w.Stats.Remove("/p/a.gif");
        w.Files.Remove("/p/a.gif");

        Assert.Null(w.Store.Offer("/p/a.gif"));
        Assert.Null(w.Store.ById(a));
    }

    [Fact]
    public void An_evicted_picture_whose_file_changed_since_is_not_served_as_the_new_picture()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { w.Put($"/q/{i}.gif", "other " + i); w.Store.Offer($"/q/{i}.gif"); }
        w.RunAll();

        w.Put("/p/a.gif", "B", at: 5);                                           // same length, new content

        Assert.Null(w.Store.ById(HashOf("A")));
    }

    [Fact]
    public void A_fetch_of_an_evicted_picture_that_no_longer_decodes_or_throws_answers_null()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { w.Put($"/q/{i}.gif", "other " + i); w.Store.Offer($"/q/{i}.gif"); }
        w.RunAll();

        w.Build = _ => null;
        Assert.Null(w.Store.ById(HashOf("A")));
        w.Build = _ => throw new InvalidOperationException("skia");
        Assert.Null(w.Store.ById(HashOf("A")));
        w.Files.Remove("/p/a.gif");                                              // stats, but will not read
        w.Build = b => PictureBundle(b);
        Assert.Null(w.Store.ById(HashOf("A")));
        Assert.Null(w.Store.ById("never offered"));
    }

    [Fact]
    public void An_undecodable_file_is_still_null_and_is_not_retried()
    {
        var w = new World { Build = _ => null };
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();

        Assert.Null(w.Store.Offer("/p/a.gif"));
        Assert.Empty(w.Workers);
    }

    [Fact]
    public void An_evicted_computed_clip_answers_its_last_hash_while_it_is_built_again_and_a_failed_rebuild_ends_it()
    {
        var w = new World();
        string? Offer(string key, bool fail = false) =>
            w.Store.OfferComputed(key, () => fail ? null : PictureBundle(Encoding.UTF8.GetBytes(key)));
        Assert.Null(Offer("clip0"));
        w.RunAll();
        var h = HashOf("clip0");
        for (var i = 1; i <= PersonaImageStore.Capacity; i++) { Offer("clip" + i); w.RunAll(); }

        Assert.Equal(h, Offer("clip0", fail: true));                             // evicted: the last hash, and a rebuild starts
        Assert.Equal(h, Offer("clip0", fail: true));                             // still building: still the last hash
        w.RunAll();                                                              // the rebuild fails
        Assert.Null(Offer("clip0", fail: true));
    }

    [Fact]
    public void A_picture_whose_file_is_still_unreadable_on_the_retry_goes_to_null()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        w.Put("/p/a.gif", "BB", at: 5);
        w.Build = _ => null;                                                     // undecodable for good
        Assert.Equal(HashOf("A"), w.Store.Offer("/p/a.gif"));
        w.RunAll();
        Assert.Equal(HashOf("A"), w.Store.Offer("/p/a.gif"));                    // the one retry
        w.RunAll();
        Assert.Null(w.Store.Offer("/p/a.gif"));
        Assert.Empty(w.Workers);
    }

    [Fact]
    public void An_offered_clip_hash_is_fetchable_while_it_is_evicted_while_it_rebuilds_and_after()
    {
        var w = new World();
        PersonaImageBundle? Clip(string k) => PictureBundle(Encoding.UTF8.GetBytes(k));
        w.Store.OfferComputed("clip0", () => Clip("clip0"));
        w.RunAll();
        var h = HashOf("clip0");
        for (var i = 1; i <= PersonaImageStore.Capacity; i++) { var k = "clip" + i; w.Store.OfferComputed(k, () => Clip(k)); w.RunAll(); }

        Assert.Equal(h, w.Store.OfferComputed("clip0", () => Clip("clip0")));    // evicted: offered, and rebuilding
        Assert.NotNull(w.Store.ById(h));                                         // F1: fetchable while Building
        w.RunAll();
        Assert.Equal(h, w.Store.OfferComputed("clip0", () => Clip("clip0")));
        Assert.NotNull(w.Store.ById(h));                                         // and after it is Ready
    }

    [Fact]
    public void A_clip_whose_key_changed_is_not_served_under_the_old_hash_and_an_unknown_hash_is_null()
    {
        var w = new World();
        w.Store.OfferComputed("clip", () => PictureBundle("v1"u8.ToArray()));
        w.RunAll();
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { var k = "o" + i; w.Store.OfferComputed(k, () => PictureBundle(Encoding.UTF8.GetBytes(k))); w.RunAll(); }
        w.Store.OfferComputed("clip", () => PictureBundle("v2"u8.ToArray()));      // the builder now makes a different clip

        Assert.Null(w.Store.ById(PersonaImageBundle.HashOf("v1"u8.ToArray())));
        Assert.Null(w.Store.ById("0000"));
    }

    [Fact]
    public async Task Two_concurrent_fetches_of_one_evicted_hash_decode_once()
    {
        var builds = 0;
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        for (var i = 0; i <= PersonaImageStore.Capacity; i++) { w.Put($"/q/{i}.gif", "other " + i); w.Store.Offer($"/q/{i}.gif"); }
        w.RunAll();
        w.Build = b => { Interlocked.Increment(ref builds); inside.Set(); release.Wait(5000); return PictureBundle(b); };
        var a = HashOf("A");

        var first = Task.Run(() => w.Store.ById(a));
        Assert.True(inside.Wait(5000));
        var second = Task.Run(() => w.Store.ById(a));
        await Task.Delay(100);                                                   // the second is waiting on the first's decode
        release.Set();

        Assert.NotNull(await first);
        Assert.NotNull(await second);
        Assert.Equal(1, builds);
    }

    // T1 (QA matrix D14): the roster offers on one thread while a worker inserts and evicts on another.
    [Fact]
    public async Task Offers_on_one_thread_while_workers_insert_and_evict_never_throw_or_answer_null_for_a_built_path()
    {
        var files = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        for (var i = 0; i < 40; i++) files[$"/p/{i}.gif"] = Encoding.UTF8.GetBytes("picture " + i);
        var store = new PersonaImageStore(
            p => files.TryGetValue(p, out var f) ? (f.Length, DateTime.UnixEpoch) : null,
            p => files.GetValueOrDefault(p), b => PictureBundle(b), work => Task.Run(work), _ => { });
        for (var i = 0; i < 40; i++) store.Offer($"/p/{i}.gif");
        var built = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (built.Count < 40 && DateTime.UtcNow < deadline)
            for (var i = 0; i < 40; i++) if (store.Offer($"/p/{i}.gif") is { } h) built[$"/p/{i}.gif"] = h;
        Assert.Equal(40, built.Count);

        var nulls = 0;
        var fetchers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (var round = 0; round < 50; round++)
                for (var i = 0; i < 40; i++)
                {
                    var path = $"/p/{(i + t * 7) % 40}.gif";
                    if (store.Offer(path) != built[path]) Interlocked.Increment(ref nulls);
                    if (round % 10 == 0) store.ById(built[path]);                // inserts and evicts under the offers
                }
        })).ToArray();
        await Task.WhenAll(fetchers);
        Assert.Equal(0, nulls);
    }

    // Cold start: the first build of a picture is in flight, and a phone that already holds it must still see its hash.
    [Fact]
    public void While_a_first_build_decodes_the_hash_of_the_bytes_just_read_is_already_offered_and_matches_the_built_one()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        string? during = "unset";
        w.Build = b => { during = w.Store.Offer("/p/a.gif"); return PictureBundle(b); };

        Assert.Null(w.Store.Offer("/p/a.gif"));                                  // the roster's thread reads and hashes nothing
        w.RunAll();

        Assert.Equal(HashOf("A"), during);                                       // known once the worker has read the file
        Assert.Equal(during, w.Store.Offer("/p/a.gif"));                         // and identical to the built bundle's
    }

    [Fact]
    public void A_first_build_that_fails_to_decode_withdraws_the_early_hash()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        string? during = null;
        w.Build = _ => { during = w.Store.Offer("/p/a.gif"); return null; };
        w.Store.Offer("/p/a.gif");
        w.RunAll();

        Assert.Equal(HashOf("A"), during);
        Assert.Null(w.Store.Offer("/p/a.gif"));                                  // undecodable: the disc is right
    }

    [Fact]
    public void An_early_hash_is_not_recorded_against_a_file_that_changed_during_the_read()
    {
        var w = new World();
        w.Put("/p/a.gif", "A");
        w.Store.Offer("/p/a.gif");
        w.Put("/p/a.gif", "BB", at: 5);                                          // changed before the worker ran
        w.Store.Offer("/p/a.gif");
        w.RunAll();
        Assert.Equal(HashOf("BB"), w.Store.Offer("/p/a.gif"));
    }
}
