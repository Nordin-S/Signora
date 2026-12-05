using Microsoft.EntityFrameworkCore;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>
/// The status/fit defaults are not in the EF model (it would warn, #243), so only the database holds them.
/// Raw inserts that omit the column depend on them, and an <c>AlterColumn</c> would silently drop them.
/// </summary>
public sealed class ColumnDefaultTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("media_asset", "status", "uploading")]
    [InlineData("rotated_rendition", "status", "queued")]
    [InlineData("device_deployment", "status", "pending")]
    [InlineData("device_pending_assignment", "status", "preparing")]
    [InlineData("device_command", "status", "pending")]
    [InlineData("player_release", "status", "uploaded")]
    [InlineData("organization", "default_fit", "contain")]
    public async Task Enum_columns_keep_the_default_of_database_schema_md(string table, string column, string expected)
    {
        await using var db = postgres.CreateContext();

        var actual = await db.Database.SqlQuery<string>(
            $"""
            SELECT column_default AS "Value" FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = {table} AND column_name = {column}
            """).SingleAsync(Ct);

        Assert.Equal($"'{expected}'::text", actual);
    }
}
