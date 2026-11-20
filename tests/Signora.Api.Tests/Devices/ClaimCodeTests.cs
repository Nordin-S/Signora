using Signora.Api.Devices;

namespace Signora.Api.Tests.Devices;

public sealed class ClaimCodeTests
{
    [Theory]
    [InlineData("7KQ3M9XD", "7KQ3M9XD")]
    [InlineData("7kq3-m9xd", "7KQ3M9XD")]
    [InlineData(" 7KQ3 M9XD ", "7KQ3M9XD")]
    [InlineData("OIL0-1abc", "01101ABC")]
    [InlineData("7KQ3M9X", null)]
    [InlineData("7KQ3M9XDA", null)]
    [InlineData("7KQ3M9XU", null)]
    [InlineData("7KQ3M9X!", null)]
    [InlineData("7KQ3M9XÄ", null)]
    [InlineData("", null)]
    public void Codes_are_read_as_typed(string input, string? expected)
    {
        Assert.Equal(expected, ClaimCode.Normalize(input));
    }
}
