using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests;

// CB-559: the probe phone died on the first state frame without a `seq` and left itself paired. These are the
// frame shapes the desk really sends on the state class.
public sealed class PhoneStateFrameTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("""{"t":"roster","seq":1,"sessions":[]}""", true)]
    [InlineData("""{"t":"delta","seq":7,"session_id":"s","state":"idle"}""", true)]
    [InlineData("""{"t":"personas","personas":[]}""", false)]
    [InlineData("""{"t":"accounts","accounts":[]}""", false)]
    [InlineData("""{"t":"caps","caps":{}}""", false)]
    [InlineData("""{"t":"usage"}""", false)]
    [InlineData("""{"t":"roster"}""", false)]
    [InlineData("""{"t":"delta","seq":"7"}""", false)]
    [InlineData("""{"t":"chat","seq":3}""", false)]
    [InlineData("""{"seq":3}""", false)]
    [InlineData("""[1,2]""", false)]
    public void Only_a_roster_or_delta_that_says_where_it_sits_is_sequenced(string json, bool sequenced) =>
        Assert.Equal(sequenced, PhoneStateFrame.IsSequenced(J(json)));

    [Fact]
    public void Kind_and_seq_read_what_is_there_and_nothing_else()
    {
        Assert.Equal("delta", PhoneStateFrame.Kind(J("""{"t":"delta","seq":9}""")));
        Assert.Equal(9L, PhoneStateFrame.Seq(J("""{"t":"delta","seq":9}""")));
        Assert.Equal("?", PhoneStateFrame.Kind(J("""{"t":5}""")));
        Assert.Equal("?", PhoneStateFrame.Kind(J("[]")));
        Assert.Null(PhoneStateFrame.Seq(J("""{"seq":1.5}""")));
        Assert.Null(PhoneStateFrame.Seq(J("[]")));
    }

    [Fact]
    public void A_row_without_a_session_id_is_skipped_and_one_without_fields_still_prints()
    {
        Assert.Equal("abc", PhoneStateFrame.SessionId(J("""{"session_id":"abc"}""")));
        Assert.Null(PhoneStateFrame.SessionId(J("""{"title":"t"}""")));
        Assert.Null(PhoneStateFrame.SessionId(J("""{"session_id":4}""")));
        Assert.Null(PhoneStateFrame.SessionId(J("null")));

        Assert.Equal("Orbweaver=idle since 12", PhoneStateFrame.Row(J("""{"title":"Orbweaver","state":"idle","since":12}""")));
        Assert.Equal("?=? since ?", PhoneStateFrame.Row(J("""{"session_id":"x"}""")));
        Assert.Equal("?=? since ?", PhoneStateFrame.Row(J("""{"title":3,"state":null,"since":"soon"}""")));
        Assert.Equal("?=? since ?", PhoneStateFrame.Row(J("[]")));
    }
}
