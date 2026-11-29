using System.Text;
using System.Text.Json;
using Xunit;

namespace Orbweaver.UnitTests.Muse;

// MuseReply.Result() and the transport exceptions: the only behaviour the
// contracts file carries rather than declares.
public class MuseContractsTests
{
    private static MuseReply Reply(int status, string body) =>
        new(status, Array.Empty<MuseHeader>(), Encoding.UTF8.GetBytes(body));

    [Theory]
    [InlineData(200, true)]
    [InlineData(204, true)]
    [InlineData(299, true)]
    [InlineData(199, false)]
    [InlineData(300, false)]
    [InlineData(404, false)]
    public void Ok_is_the_2xx_range(int status, bool ok) => Assert.Equal(ok, Reply(status, "").Ok);

    [Fact]
    public void Result_returns_the_result_and_it_outlives_the_document()
    {
        var result = Reply(200, "{\"ok\":true,\"result\":{\"sessions\":[{\"session_id\":\"a\"}]}}").Result();

        Assert.Equal("a", result.GetProperty("sessions")[0].GetProperty("session_id").GetString());
    }

    [Fact]
    public void An_in_band_error_names_the_status_and_code_but_not_the_message()
    {
        var e = Assert.Throws<MuseGatewayException>(() =>
            Reply(404, "{\"ok\":false,\"error\":{\"code\":\"not_found\",\"message\":\"secret words\"}}").Result());

        Assert.Equal(404, e.Status);
        Assert.Equal("not_found", e.ErrorCode);
        Assert.Null(e.ResetCode);
        Assert.Contains("404", e.Message);
        Assert.Contains("not_found", e.Message);
        Assert.DoesNotContain("secret", e.Message);
    }

    [Fact]
    public void A_numeric_error_code_is_kept_as_its_text()
    {
        var e = Assert.Throws<MuseGatewayException>(() => Reply(500, "{\"ok\":false,\"error\":{\"code\":42}}").Result());
        Assert.Equal("42", e.ErrorCode);
    }

    [Theory]
    [InlineData(200, "{\"ok\":false}", "not ok")]
    [InlineData(200, "{\"ok\":true}", "not ok")]
    [InlineData(200, "{\"result\":{}}", "not ok")]
    [InlineData(500, "{\"ok\":true,\"result\":{}}", "failed")]
    [InlineData(500, "{\"error\":\"flat\"}", "failed")]
    [InlineData(500, "{\"error\":{\"message\":\"no code\"}}", "failed")]
    public void Anything_but_ok_true_with_a_result_throws(int status, string body, string says)
    {
        var e = Assert.Throws<MuseGatewayException>(() => Reply(status, body).Result());
        Assert.Equal(status, e.Status);
        Assert.Null(e.ErrorCode);
        Assert.Contains(says, e.Message);
    }

    [Theory]
    [InlineData("not json at all", "not JSON")]
    [InlineData("", "not JSON")]
    [InlineData("[1,2]", "not a JSON object")]
    public void A_body_that_is_not_a_json_object_throws(string body, string says)
    {
        var e = Assert.Throws<MuseGatewayException>(() => Reply(200, body).Result());
        Assert.Contains(says, e.Message);
        if (body.Length > 0) Assert.DoesNotContain(body, e.Message);
    }

    [Fact]
    public void A_reset_carries_its_code_and_reason()
    {
        var e = new MuseGatewayException(new MuseReset(6, "service unavailable"));

        Assert.Equal(0, e.Status);
        Assert.Equal(6, e.ResetCode);
        Assert.Contains("service unavailable", e.Message);
    }

    [Fact]
    public void An_upgrade_refusal_names_the_status_only()
    {
        var e = new MuseUpgradeRefusedException(502);
        Assert.Equal(502, e.Status);
        Assert.Contains("502", e.Message);
        Assert.Null(e.InnerException);
    }

    [Fact]
    public void An_upgrade_refusal_without_a_status_says_so_and_keeps_its_cause()
    {
        var inner = new IOException("schannel");
        var e = new MuseUpgradeRefusedException(null, inner);
        Assert.Null(e.Status);
        Assert.DoesNotContain("HTTP", e.Message);
        Assert.Same(inner, e.InnerException);
    }

    [Fact]
    public void A_closed_socket_keeps_its_cause()
    {
        var inner = new IOException("gone");
        var e = new MuseSocketClosedException("closed", inner);
        Assert.Same(inner, e.InnerException);
        Assert.Null(new MuseSocketClosedException("closed").InnerException);
    }

    [Fact]
    public void A_request_defaults_to_the_daemon_with_no_body_or_timeout()
    {
        var r = new MuseRequest("GET", "/tasks");
        Assert.Equal(MuseService.Daemon, r.Service);
        Assert.Null(r.Body);
        Assert.Null(r.Timeout);
    }
}
