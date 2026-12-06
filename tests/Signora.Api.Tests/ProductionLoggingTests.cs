using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Signora.Api.Tests;

/// <summary>#266: with the committed appsettings.json (Production, no Development file) EF's SQL command log is quiet.</summary>
public sealed class ProductionLoggingTests
{
    private const string Command = "Microsoft.EntityFrameworkCore.Database.Command";

    [Theory]
    [InlineData("apps/api/Signora.Api/appsettings.json")]
    [InlineData("apps/worker/Signora.Worker/appsettings.json")]
    public void Executed_DbCommand_is_not_logged_but_failures_are(string appsettings)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Signora.slnx")))
        {
            dir = dir.Parent ?? throw new InvalidOperationException("Signora.slnx not found");
        }

        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(dir.FullName, appsettings)).Build();
        using var factory = LoggerFactory.Create(b => b.AddConfiguration(configuration.GetSection("Logging")).AddProvider(new EnabledProvider()));
        var logger = factory.CreateLogger(Command);

        Assert.False(logger.IsEnabled(LogLevel.Information)); // "Executed DbCommand"
        Assert.True(logger.IsEnabled(LogLevel.Warning));
        Assert.True(logger.IsEnabled(LogLevel.Error)); // "Failed executing DbCommand"
        // Other categories keep Information (auth, pairing, sync).
        Assert.True(factory.CreateLogger("Signora.Api.Anything").IsEnabled(LogLevel.Information));
    }

    private sealed class EnabledProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink();
        public void Dispose() { }

        private sealed class Sink : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        }
    }
}
