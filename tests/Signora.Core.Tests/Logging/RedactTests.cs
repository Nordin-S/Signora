using Signora.Core.Logging;

namespace Signora.Core.Tests.Logging;

public sealed class RedactTests
{
    [Theory]
    [InlineData("AB12-CD34", "AB**-****")]
    [InlineData("ab12cd34", "ab******")]
    [InlineData("AB12 CD34", "AB** ****")]
    [InlineData("AB12", "****")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Code_keeps_two_characters_and_separators(string? code, string expected) =>
        Assert.Equal(expected, Redact.Code(code));

    [Fact]
    public void Token_is_a_short_sha256_fingerprint()
    {
        var fingerprint = Redact.Token("secret-token");

        Assert.Matches("^sha256:[0-9a-f]{8}$", fingerprint);
        Assert.DoesNotContain("secret", fingerprint, StringComparison.Ordinal);
        Assert.Equal(fingerprint, Redact.Token("secret-token"));
        Assert.NotEqual(fingerprint, Redact.Token("other-token"));
        Assert.Equal(string.Empty, Redact.Token(null));
    }

    [Theory]
    [InlineData(
        "https://acc.r2.cloudflarestorage.com/signora-media/ab/cd.mp4?X-Amz-Signature=deadbeef&X-Amz-Credential=key",
        "https://acc.r2.cloudflarestorage.com/signora-media/ab/cd.mp4?[redacted]")]
    [InlineData("https://user:pass@example.com:9000/path", "https://example.com:9000/path")]
    [InlineData("https://example.com/path#token=abc", "https://example.com/path#[redacted]")]
    [InlineData("https://example.com/p?sig=1#frag", "https://example.com/p?[redacted]#[redacted]")]
    [InlineData("https://example.com/path", "https://example.com/path")]
    [InlineData("not a url ?secret=1", "[redacted]")]
    [InlineData(null, "")]
    public void Url_drops_query_fragment_and_user_info(string? url, string expected) =>
        Assert.Equal(expected, Redact.Url(url));
}
