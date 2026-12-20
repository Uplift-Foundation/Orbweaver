using System.Text.Json;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-577 (frames-v30): a roster row may carry `color` after `warn` (a /color name), and the desk sends a sealed
/// `orb_colors` frame. The vectors are Orbweaver-Mobile's (contracts/frames-v30-vectors.json); the desktop has no
/// generator for them. Every row the desktop could write is rebuilt through the shipped RelayRoster.RosterJson and must
/// match byte for byte, the rows a phone must drop are rows this desktop never writes (its own SessionColor filter
/// refuses the same values), and the frames it writes are rebuilt through RelayOrbColors.Frame. The palette and the
/// resolution are the phones' to prove.
/// </summary>
public class RelayV30VectorTests
{
    private static readonly JsonElement V = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "relay", "frames-v30-vectors.json"))).RootElement;

    private static string? Opt(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<JsonElement> RowCases => V.GetProperty("rows").GetProperty("cases").EnumerateArray();

    private static RelaySession SessionOf(JsonElement row) => new(
        row.GetProperty("session_id").GetString()!, row.GetProperty("cli").GetString()!, row.GetProperty("title").GetString()!,
        row.GetProperty("cwd").GetString()!, row.GetProperty("state").GetString()!, Opt(row, "parent_session_id"), null,
        Host: Opt(row, "host"), Warn: Opt(row, "warn"), Color: Opt(row, "color"))
    {
        Since = DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("since").GetInt64()),
    };

    private static string RowBytes(RelaySession s) =>
        JsonDocument.Parse(RelayRoster.RosterJson(1, [s])).RootElement.GetProperty("sessions")[0].GetRawText();

    [Fact]
    public void The_vectors_are_version_30_and_name_every_colour_the_desktop_draws()
    {
        Assert.Equal(30, V.GetProperty("version").GetInt32());
        Assert.Equal(RelayRoster.PersonaColors, V.GetProperty("inputs").GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToArray());
    }

    [Fact]
    public void Every_row_the_desktop_can_write_is_written_byte_for_byte()
    {
        var written = 0;
        foreach (var c in RowCases)
        {
            var row = c.GetProperty("row");
            // A row a phone drops carries a colour this desktop would never send; only the others are the desktop's to write.
            if (row.TryGetProperty("color", out _) && c.GetProperty("phone_color").ValueKind == JsonValueKind.Null) continue;
            Assert.Equal(JsonSerializer.Serialize(row), RowBytes(SessionOf(row)));
            written++;
        }
        Assert.Equal(17, written);   // 14 names, host+warn+color, a paperclip row and the older row
    }

    [Fact]
    public void A_colour_the_phone_drops_is_a_colour_the_desktop_does_not_send_either()
    {
        foreach (var c in RowCases)
        {
            var row = c.GetProperty("row");
            if (!row.TryGetProperty("color", out var color) || color.ValueKind != JsonValueKind.String) continue;
            var phone = c.GetProperty("phone_color");
            // The desktop normalises (trim, lowercase) before it sends, so "Blue " would be sent as "blue"; the phone
            // is stricter and drops the unnormalised string, which is why the vector says null for it.
            if (phone.ValueKind == JsonValueKind.Null && RelayRoster.PersonaColors.Contains(color.GetString()!.Trim().ToLowerInvariant())) continue;
            Assert.Equal(phone.ValueKind == JsonValueKind.Null ? null : phone.GetString(), RelayRoster.PersonaColor(color.GetString()));
        }
    }

    [Fact]
    public void The_orb_colors_frames_the_desktop_writes_are_written_byte_for_byte()
    {
        var frames = V.GetProperty("orb_colors").GetProperty("cases").EnumerateArray()
            .ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal(frames["all_three"].GetProperty("frame").GetString(), RelayOrbColors.Frame(1794100000, "#5F87D7", "#AF5FD7", "#D7875F"));
        Assert.Equal(frames["one_state"].GetProperty("frame").GetString(), RelayOrbColors.Frame(1794100001, null, "#AF5FD7", null));
        Assert.Equal(frames["every_state_built_in"].GetProperty("frame").GetString(), RelayOrbColors.Frame(0, null, null, null));
    }

    [Fact]
    public void The_sealed_boxes_carry_the_frames_the_desktop_writes()
    {
        var boxes = V.GetProperty("sealed").GetProperty("boxes").EnumerateArray().ToArray();
        Assert.Equal(2, boxes.Length);
        Assert.Equal("orb_colors", boxes[0].GetProperty("ck_name").GetString());
        Assert.All(boxes, b =>
        {
            Assert.Equal("state", b.GetProperty("class").GetString());
            Assert.Equal("none", b.GetProperty("push").GetString());
        });
        Assert.Equal(RelayOrbColors.Frame(1794100000, "#5F87D7", "#AF5FD7", "#D7875F"), boxes[0].GetProperty("plaintext").GetString());
        Assert.Equal(RelayOrbColors.Frame(0, null, null, null), boxes[1].GetProperty("plaintext").GetString());
    }

    [Fact]
    public void Color_is_part_of_the_shape_and_never_a_delta()
    {
        var bare = SessionOf(RowCases.First(c => c.GetProperty("name").GetString() == "absent_is_the_old_row").GetProperty("row"));
        var blue = bare with { Color = "blue" };
        Assert.False(bare.SameShape(blue));
        Assert.True(blue.SameShape(blue with { State = "generating" }));
        Assert.DoesNotContain("color", System.Text.Encoding.UTF8.GetString(
            RelayRoster.DeltaJson(2, new RelayDelta("claude:s1", "generating", null, null, false))));
    }
}
