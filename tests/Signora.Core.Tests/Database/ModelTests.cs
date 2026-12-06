using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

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

    [Fact]
    public void Model_validation_logs_no_sentinel_warning()
    {
        var logs = new List<(EventId Id, string Message)>();
        var options = new DbContextOptionsBuilder<SignoraDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .UseLoggerFactory(LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new CaptureProvider(logs))))
            .Options;
        using var db = new SignoraDbContext(options, new TenantContext());

        _ = db.Model;

        // 20601: a database-generated default on a property with no sentinel (the enum status columns).
        Assert.DoesNotContain(logs, l => l.Id.Id == 20601);
    }

    private sealed class CaptureProvider(List<(EventId, string)> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(logs);
        public void Dispose() { }

        private sealed class Capture(List<(EventId, string)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Add((eventId, formatter(state, exception)));
        }
    }
}
