using Microsoft.Extensions.Configuration;
using Npgsql;
using Signora.Core.Data;

namespace Signora.Core.Tests.Database;

public sealed class ConnectionStringTests
{
    [Fact]
    public void Password_is_read_from_the_password_file_without_its_newline()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "s3cret\n");
            var configuration = Configuration(new()
            {
                ["ConnectionStrings:Signora"] = "Host=postgres;Database=signora;Username=signora_app",
                ["Database:PasswordFile"] = file,
            });

            var builder = new NpgsqlConnectionStringBuilder(DatabaseSetup.GetConnectionString(configuration));

            Assert.Equal("s3cret", builder.Password);
            Assert.Equal("signora_app", builder.Username);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Connection_string_is_kept_without_a_password_file_and_never_probes_for_gssapi()
    {
        const string connectionString = "Host=localhost;Database=signora;Username=signora_app;Password=dev";

        var builder = new NpgsqlConnectionStringBuilder(
            DatabaseSetup.GetConnectionString(Configuration(new() { ["ConnectionStrings:Signora"] = connectionString })));

        Assert.Equal("dev", builder.Password);
        Assert.Equal("localhost", builder.Host);
        Assert.Equal(GssEncryptionMode.Disable, builder.GssEncryptionMode);
    }

    [Fact]
    public void Missing_connection_string_fails_fast()
    {
        var error = Assert.Throws<InvalidOperationException>(() => DatabaseSetup.GetConnectionString(Configuration([])));

        Assert.Contains("ConnectionStrings:Signora", error.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
