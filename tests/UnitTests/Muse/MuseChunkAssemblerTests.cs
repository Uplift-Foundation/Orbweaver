using Xunit;

namespace Orbweaver.UnitTests.Muse;

public class MuseChunkAssemblerTests
{
    private static MuseTransportFrame F(long id, uint index, uint total, params byte[] payload) =>
        new(id, index, total, payload);

    [Fact]
    public void A_single_chunk_reply_passes_straight_through()
    {
        var a = new MuseChunkAssembler();

        Assert.Equal(new byte[] { 1 }, a.Offer(F(5, 0, 1, 1)));
        // total_chunks absent decodes as 0 and means one.
        Assert.Equal(new byte[] { 2 }, a.Offer(F(5, 0, 0, 2)));
        Assert.Equal(0, a.PendingCount);
    }

    [Fact]
    public void Chunks_join_in_index_order_whatever_order_they_arrive_in()
    {
        var a = new MuseChunkAssembler();

        Assert.Null(a.Offer(F(7, 2, 3, 5, 6)));
        Assert.Null(a.Offer(F(7, 0, 3, 1, 2)));
        Assert.Equal(1, a.PendingCount);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, a.Offer(F(7, 1, 3, 3, 4)));
        Assert.Equal(0, a.PendingCount);
    }

    [Fact]
    public void Interleaved_replies_are_kept_apart_by_chunk_id()
    {
        var a = new MuseChunkAssembler();

        Assert.Null(a.Offer(F(1, 0, 2, 10)));
        Assert.Null(a.Offer(F(-9, 0, 2, 20)));
        Assert.Equal(new byte[] { 99 }, a.Offer(F(3, 0, 1, 99)));
        Assert.Equal(new byte[] { 20, 21 }, a.Offer(F(-9, 1, 2, 21)));
        Assert.Equal(new byte[] { 10, 11 }, a.Offer(F(1, 1, 2, 11)));
    }

    [Fact]
    public void A_reply_bigger_than_one_noise_message_reassembles_byte_for_byte()
    {
        var whole = new byte[150_000];
        new Random(521).NextBytes(whole);

        var a = new MuseChunkAssembler();
        const int size = MuseNoiseCipher.MaxPlaintextLength;
        byte[]? joined = null;

        for (uint i = 0; i < 3; i++)
            joined = a.Offer(F(4, i, 3, whole.AsSpan((int)i * size, Math.Min(size, whole.Length - (int)i * size)).ToArray()));

        Assert.Equal(whole, joined);
    }

    [Fact]
    public void A_repeated_chunk_replaces_the_earlier_one_without_completing_early()
    {
        var a = new MuseChunkAssembler(maxBytes: 4);

        Assert.Null(a.Offer(F(1, 0, 2, 1, 1, 1)));
        Assert.Null(a.Offer(F(1, 0, 2, 7)));
        Assert.Equal(new byte[] { 7, 8, 8, 8 }, a.Offer(F(1, 1, 2, 8, 8, 8)));
    }

    [Fact]
    public void Frames_that_cannot_belong_to_a_well_formed_reply_are_refused()
    {
        var a = new MuseChunkAssembler();

        Assert.Throws<InvalidDataException>(() => a.Offer(F(1, 2, 2, 0)));
        Assert.Throws<InvalidDataException>(() => a.Offer(F(1, 0, MuseChunkAssembler.MaxChunks + 1, 0)));

        Assert.Null(a.Offer(F(2, 0, 3, 0)));
        Assert.Throws<InvalidDataException>(() => a.Offer(F(2, 1, 4, 0)));
    }

    [Fact]
    public void Held_bytes_and_incomplete_replies_are_both_bounded()
    {
        var bytes = new MuseChunkAssembler(maxBytes: 3);
        Assert.Null(bytes.Offer(F(1, 0, 2, 1, 2)));
        Assert.Throws<InvalidDataException>(() => bytes.Offer(F(2, 0, 2, 3, 4)));

        var pending = new MuseChunkAssembler(maxPending: 2);
        Assert.Null(pending.Offer(F(1, 0, 2, 1)));
        Assert.Null(pending.Offer(F(2, 0, 2, 1)));
        Assert.Throws<InvalidDataException>(() => pending.Offer(F(3, 0, 2, 1)));

        // Finishing one frees its slot and its bytes.
        Assert.NotNull(pending.Offer(F(1, 1, 2, 1)));
        Assert.Null(pending.Offer(F(3, 0, 2, 1)));
    }
}
