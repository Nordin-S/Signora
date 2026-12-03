using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Core.Tests.Database;

public sealed class ModelTests
{
    public enum DeploymentState
    {
        Ready,
        InsufficientStorage,
    }

    [Fact]
    public void Email_is_lowercased_on_assignment()
    {
        var user = new AppUser { Email = "Alice@Example.COM" };

        Assert.Equal("alice@example.com", user.Email);
    }

    [Theory]
    [InlineData(DeploymentState.Ready, "ready")]
    [InlineData(DeploymentState.InsufficientStorage, "insufficient_storage")]
    public void Enums_round_trip_as_snake_case(DeploymentState value, string text)
    {
        Assert.Equal(text, SnakeCaseEnumConverter<DeploymentState>.ToText(value));
        Assert.Equal(value, SnakeCaseEnumConverter<DeploymentState>.FromText(text));
    }

    [Theory]
    [InlineData(RenditionProfile.H264_1080p30, "h264_1080p30")]
    [InlineData(RenditionProfile.Image_1080p, "image_1080p")]
    public void Rendition_profiles_match_the_check(RenditionProfile value, string text)
    {
        Assert.Equal(text, SnakeCaseEnumConverter<RenditionProfile>.ToText(value));
        Assert.Equal(value, SnakeCaseEnumConverter<RenditionProfile>.FromText(text));
    }

    [Fact]
    public void Unknown_enum_text_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => SnakeCaseEnumConverter<Role>.FromText("superuser"));
    }
}
