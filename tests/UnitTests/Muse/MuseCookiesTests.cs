using System;
using Xunit;

namespace Orbweaver.UnitTests.Muse
{
    public class MuseCookiesTests
    {
        private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        // Synthetic stand-in, 120 chars, nothing like a real token.
        private static readonly string Value = new string('a', 60) + new string('B', 60);

        private static MuseSignIn? P(string? t) => MuseCookies.Parse(t, Now);

        [Fact]
        public void Jar_HttpOnlyPrefixIsStrippedNotTreatedAsComment()
        {
            var jar = "# Netscape HTTP Cookie File\n"
                + "#HttpOnly_.muse.ai\tTRUE\t/\tTRUE\t1795000000\thatch_sess\t" + Value + "\n"
                + ".muse.ai\tTRUE\t/\tTRUE\t0\tdatr\tzzz\n";
            var s = P(jar)!;
            Assert.Equal(Value, s.HatchSess);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795000000).UtcDateTime, s.ExpiresUtc);
            Assert.Equal("paste", s.Source);
            Assert.Equal(Now, s.ImportedUtc);
        }

        [Fact]
        public void Jar_SessionCookieHasNullExpiry_AndCrLfIsTolerated()
        {
            var s = P("muse.ai\tFALSE\t/\tTRUE\t0\thatch_sess\t" + Value + "\r\n")!;
            Assert.Null(s.ExpiresUtc);
        }

        [Fact]
        public void Jar_AbsurdOrUnparseableExpiryIsUnknown()
        {
            Assert.Null(P("muse.ai\tF\t/\tT\t99999999999999\thatch_sess\t" + Value)!.ExpiresUtc);
            Assert.Null(P("muse.ai\tF\t/\tT\tsoon\thatch_sess\t" + Value)!.ExpiresUtc);
        }

        [Fact]
        public void Jar_IgnoresWrongHostShortRowsOtherNamesAndBlankLines()
        {
            var jar = "\n"
                + "example.com\tF\t/\tT\t0\thatch_sess\tevil\n"
                + "notmuse.ai\tF\t/\tT\t0\thatch_sess\tevil\n"
                + "muse.ai\tF\t/\tT\t0\thatch_sess\n"             // six columns
                + ".muse.ai\tF\t/\tT\t0\txhatch_sess\tevil\n"
                + "# comment\tF\t/\tT\t0\thatch_sess\tevil\n";
            Assert.Null(P(jar));
        }

        [Fact]
        public void Json_NestedAndFlat()
        {
            Assert.Equal(Value, P("{\"cookies\":{\"hatch_sess\":\"" + Value + "\",\"datr\":\"x\"}}")!.HatchSess);
            Assert.Equal(Value, P("{\"hatch_sess\":\" " + Value + " \"}")!.HatchSess);
            Assert.Null(P("{\"hatch_sess\":\"" + Value + "\"}")!.ExpiresUtc);
        }

        [Theory]
        [InlineData("{\"datr\":\"x\"}")]
        [InlineData("{\"hatch_sess\":42}")]
        [InlineData("{\"cookies\":[1,2]}")]
        [InlineData("{not json")]
        [InlineData("{}")]
        public void Json_RejectsShapesWithoutAStringHatchSess(string text) => Assert.Null(P(text));

        [Fact]
        public void CookieLine_WithAndWithoutHeaderPrefix()
        {
            Assert.Equal(Value, P("datr=abc; hatch_sess=" + Value + "; theme=dark")!.HatchSess);
            Assert.Equal(Value, P("Cookie: hatch_sess=" + Value)!.HatchSess);
            Assert.Equal(Value, P("cookie:hatch_sess=" + Value)!.HatchSess);
        }

        [Fact]
        public void CookieLine_MatchesWholeNameOnly()
        {
            Assert.Null(P("datr=hatch_sess=" + Value));
            Assert.Null(P("xhatch_sess=" + Value));
            Assert.Null(P("=" + Value));
            Assert.Null(P("a=b; c=d"));
        }

        [Fact]
        public void BareValue_AtThreshold_AndBelow()
        {
            Assert.Equal(new string('q', 100), P(new string('q', 100))!.HatchSess);
            Assert.Equal(Value, P("  " + Value + "\n")!.HatchSess);
            Assert.Null(P(new string('q', 99)));
        }

        [Fact]
        public void BareValue_WithWhitespaceInside_OrEquals_IsRejected()
        {
            Assert.Null(P(new string('q', 60) + " " + new string('q', 60)));
            Assert.Null(P(new string('q', 120) + "="));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \n ")]
        [InlineData("hello")]
        public void Garbage_IsNull(string? text) => Assert.Null(P(text));

        [Fact]
        public void EmptyValueIsNull()
        {
            Assert.Null(P("hatch_sess="));
            Assert.Null(P("muse.ai\tF\t/\tT\t0\thatch_sess\t "));
        }

        [Fact]
        public void SourceLabelIsCarried()
            => Assert.Equal("cookies file", MuseCookies.Parse(Value, Now, "cookies file")!.Source);

        [Theory]
        [InlineData("ab;cd")]
        [InlineData("ab cd")]
        [InlineData("ab,cd")]
        [InlineData("ab\\\"cd")]
        [InlineData("ab\\\\cd")]
        [InlineData("ab\\r\\ncd")]
        [InlineData("ab\\u0001cd")]
        [InlineData("ab\\u00e9cd")]
        public void JsonValueWithAnIllegalCookieOctet_IsRefused(string escaped) =>
            Assert.Null(MuseCookies.Parse("{\"hatch_sess\":\"" + escaped + "\"}", new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc)));

        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("abc123%-._~+/", true)]
        [InlineData("a=b", true)]
        [InlineData("a\tb", false)]
        [InlineData("a\u007fb", false)]
        public void IsCookieValue_Boundaries(string? v, bool ok) => Assert.Equal(ok, MuseCookies.IsCookieValue(v));

        [Fact]
        public void Jar_WithBlankLinesAndCommentsAroundTheCookie_StillFindsIt()
        {
            var jar = "# Netscape HTTP Cookie File\n\n#a comment\r\n\n.muse.ai\tTRUE\t/\tTRUE\t0\thatch_sess\tvalue-abc\n";
            Assert.Equal("value-abc", MuseCookies.Parse(jar, new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc))!.HatchSess);
        }

        [Fact]
        public void Jar_WithOnlyBlankAndCommentLines_HasNoCookie() =>
            Assert.Null(MuseCookies.Parse("\n# nothing here\n\n\t\n", new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc)));
    }
}
