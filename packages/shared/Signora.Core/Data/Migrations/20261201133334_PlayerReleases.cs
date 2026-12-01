using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PlayerReleases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "player_release",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    version = table.Column<string>(type: "text", nullable: false),
                    storage_key = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    signature = table.Column<string>(type: "text", nullable: false),
                    signing_key_id = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'uploaded'"),
                    notes = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("player_release_pkey", x => x.id);
                    table.CheckConstraint("player_release_sha256_check", "sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("player_release_status_check", "status IN ('uploaded','current','retired')");
                    table.CheckConstraint("player_release_version_check", "version ~ '^\\d+\\.\\d+\\.\\d+$'");
                    table.ForeignKey(
                        name: "player_release_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "player_release_version_key",
                table: "player_release",
                column: "version",
                unique: true);

            // Not in the EF model (EF cannot model an index over a constant). At most one current
            // release: publishing retires the old one in the same transaction (database-schema.md §2.9).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX player_release_current_key ON player_release ((true)) WHERE status = 'current';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "player_release");
        }
    }
}
