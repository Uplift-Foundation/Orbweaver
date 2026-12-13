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
}
