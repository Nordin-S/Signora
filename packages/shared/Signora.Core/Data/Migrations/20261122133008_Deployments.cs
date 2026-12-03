using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Deployments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "playlist",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("playlist_pkey", x => x.id);
                    table.CheckConstraint("playlist_name_check", "length(name) BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "playlist_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "playlist_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "campaign",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    playlist_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("campaign_pkey", x => x.id);
                    table.CheckConstraint("campaign_name_check", "length(name) BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "campaign_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "campaign_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "campaign_playlist_id_fkey",
                        column: x => x.playlist_id,
                        principalTable: "playlist",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "playlist_item",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    playlist_id = table.Column<Guid>(type: "uuid", nullable: false),
                    advertisement_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    duration_seconds_override = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("playlist_item_pkey", x => x.id);
                    table.CheckConstraint("playlist_item_duration_seconds_override_check", "duration_seconds_override BETWEEN 1 AND 3600");
                    table.CheckConstraint("playlist_item_position_check", "position >= 0");
                    table.ForeignKey(
                        name: "playlist_item_advertisement_id_fkey",
                        column: x => x.advertisement_id,
                        principalTable: "advertisement",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "playlist_item_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "playlist_item_playlist_id_fkey",
                        column: x => x.playlist_id,
                        principalTable: "playlist",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "campaign_target",
                columns: table => new
                {
                    campaign_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("campaign_target_pkey", x => new { x.campaign_id, x.device_id });
                    table.ForeignKey(
                        name: "campaign_target_campaign_id_fkey",
                        column: x => x.campaign_id,
                        principalTable: "campaign",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "campaign_target_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "campaign_target_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "deployment",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    campaign_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    playlist_id = table.Column<Guid>(type: "uuid", nullable: false),
                    snapshot = table.Column<string>(type: "jsonb", nullable: false),
                    target_device_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    item_count = table.Column<int>(type: "integer", nullable: false),
                    total_bytes = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("deployment_pkey", x => x.id);
                    table.ForeignKey(
                        name: "deployment_campaign_id_fkey",
                        column: x => x.campaign_id,
                        principalTable: "campaign",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "deployment_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "deployment_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "deployment_manifest",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    content_hash = table.Column<string>(type: "text", nullable: false),
                    manifest_json = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("deployment_manifest_pkey", x => x.id);
                    table.CheckConstraint("deployment_manifest_content_hash_check", "content_hash ~ '^[0-9a-f]{64}$'");
                    table.ForeignKey(
                        name: "deployment_manifest_deployment_id_fkey",
                        column: x => x.deployment_id,
                        principalTable: "deployment",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "deployment_manifest_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_pending_assignment",
                columns: table => new
                {
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'preparing'"),
                    error_code = table.Column<string>(type: "text", nullable: true),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    assigned_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_pending_assignment_pkey", x => x.device_id);
                    table.CheckConstraint("device_pending_assignment_status_check", "status IN ('preparing','failed')");
                    table.ForeignKey(
                        name: "device_pending_assignment_assigned_by_fkey",
                        column: x => x.assigned_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_pending_assignment_deployment_id_fkey",
                        column: x => x.deployment_id,
                        principalTable: "deployment",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_pending_assignment_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "device_pending_assignment_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_deployment",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    manifest_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'pending'"),
                    bytes_total = table.Column<long>(type: "bigint", nullable: true),
                    bytes_done = table.Column<long>(type: "bigint", nullable: true),
                    files_total = table.Column<int>(type: "integer", nullable: true),
                    files_done = table.Column<int>(type: "integer", nullable: true),
                    error_code = table.Column<string>(type: "text", nullable: true),
                    error_message = table.Column<string>(type: "text", nullable: true),
                    assigned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    assigned_by = table.Column<Guid>(type: "uuid", nullable: true),
                    status_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_deployment_pkey", x => x.id);
                    table.CheckConstraint("device_deployment_status_check", "status IN ('pending','downloading','staged','active','failed')");
                    table.ForeignKey(
                        name: "device_deployment_assigned_by_fkey",
                        column: x => x.assigned_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_deployment_deployment_id_fkey",
                        column: x => x.deployment_id,
                        principalTable: "deployment",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_deployment_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "device_deployment_manifest_id_fkey",
                        column: x => x.manifest_id,
                        principalTable: "deployment_manifest",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_deployment_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "campaign_target_device_key",
                table: "campaign_target",
                column: "device_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "deployment_campaign_id_version_key",
                table: "deployment",
                columns: new[] { "campaign_id", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "deployment_org_created_idx",
                table: "deployment",
                columns: new[] { "organization_id", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "deployment_manifest_deployment_id_content_hash_key",
                table: "deployment_manifest",
                columns: new[] { "deployment_id", "content_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "device_deployment_deployment_idx",
                table: "device_deployment",
                column: "deployment_id");

            migrationBuilder.CreateIndex(
                name: "device_deployment_open_key",
                table: "device_deployment",
                column: "device_id",
                unique: true,
                filter: "superseded_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "device_pending_assignment_deployment_idx",
                table: "device_pending_assignment",
                column: "deployment_id");

            migrationBuilder.CreateIndex(
                name: "playlist_org_name_idx",
                table: "playlist",
                columns: new[] { "organization_id", "name" });

            migrationBuilder.CreateIndex(
                name: "playlist_item_ad_idx",
                table: "playlist_item",
                column: "advertisement_id");

            // Not in the EF model (EF cannot express DEFERRABLE, and a model index would break
            // swapping positions in one SaveChanges). The deferred constraint lets PUT /playlists/{id}
            // rewrite the positions of a whole list in one transaction (database-schema.md §2.5).
            migrationBuilder.Sql(
                """
                ALTER TABLE playlist_item
                    ADD CONSTRAINT playlist_item_position_key UNIQUE (playlist_id, position) DEFERRABLE INITIALLY DEFERRED;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "campaign_target");

            migrationBuilder.DropTable(
                name: "device_deployment");

            migrationBuilder.DropTable(
                name: "device_pending_assignment");

            migrationBuilder.DropTable(
                name: "playlist_item");

            migrationBuilder.DropTable(
                name: "deployment_manifest");

            migrationBuilder.DropTable(
                name: "deployment");

            migrationBuilder.DropTable(
                name: "campaign");

            migrationBuilder.DropTable(
                name: "playlist");
        }
    }
}
