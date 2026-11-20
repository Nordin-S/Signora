using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Media : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "media_asset",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    original_filename = table.Column<string>(type: "text", nullable: false),
                    mime_type = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    storage_key = table.Column<string>(type: "text", nullable: false),
                    checksum_sha256 = table.Column<string>(type: "text", nullable: true),
                    width = table.Column<int>(type: "integer", nullable: true),
                    height = table.Column<int>(type: "integer", nullable: true),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    probe = table.Column<string>(type: "jsonb", nullable: true),
                    thumbnail_key = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'uploading'"),
                    failure_code = table.Column<string>(type: "text", nullable: true),
                    failure_message = table.Column<string>(type: "text", nullable: true),
                    uploaded_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("media_asset_pkey", x => x.id);
                    table.CheckConstraint("media_asset_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("media_asset_kind_check", "kind IN ('image','video')");
                    table.CheckConstraint("media_asset_mime_type_check", "mime_type IN ('image/jpeg','image/png','image/webp','video/mp4','video/quicktime')");
                    table.CheckConstraint("media_asset_size_bytes_check", "size_bytes > 0");
                    table.CheckConstraint("media_asset_status_check", "status IN ('uploading','processing','ready','failed')");
                    table.ForeignKey(
                        name: "media_asset_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "media_asset_uploaded_by_fkey",
                        column: x => x.uploaded_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "rotated_rendition",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    base_checksum = table.Column<string>(type: "text", nullable: false),
                    rotation = table.Column<short>(type: "smallint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'queued'"),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    storage_key = table.Column<string>(type: "text", nullable: true),
                    checksum_sha256 = table.Column<string>(type: "text", nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    width = table.Column<int>(type: "integer", nullable: true),
                    height = table.Column<int>(type: "integer", nullable: true),
                    failure_code = table.Column<string>(type: "text", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValueSql: "0"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("rotated_rendition_pkey", x => x.id);
                    table.CheckConstraint("rotated_rendition_base_checksum_check", "base_checksum ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("rotated_rendition_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("rotated_rendition_ready_check", "status <> 'ready' OR (storage_key IS NOT NULL AND checksum_sha256 IS NOT NULL AND size_bytes IS NOT NULL)");
                    table.CheckConstraint("rotated_rendition_rotation_check", "rotation IN (90,180,270)");
                    table.CheckConstraint("rotated_rendition_status_check", "status IN ('queued','processing','ready','failed')");
                    table.ForeignKey(
                        name: "rotated_rendition_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "advertisement",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    media_asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    duration_seconds = table.Column<int>(type: "integer", nullable: true),
                    fit = table.Column<string>(type: "text", nullable: true),
                    background_color = table.Column<string>(type: "text", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValueSql: "true"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("advertisement_pkey", x => x.id);
                    table.CheckConstraint("advertisement_background_color_check", "background_color ~ '^#[0-9a-f]{6}$'");
                    table.CheckConstraint("advertisement_duration_seconds_check", "duration_seconds BETWEEN 1 AND 3600");
                    table.CheckConstraint("advertisement_fit_check", "fit IN ('contain','cover','stretch','native')");
                    table.CheckConstraint("advertisement_name_check", "length(name) BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "advertisement_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "advertisement_media_asset_id_fkey",
                        column: x => x.media_asset_id,
                        principalTable: "media_asset",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "advertisement_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "media_rendition",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    media_asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    profile = table.Column<string>(type: "text", nullable: false),
                    storage_key = table.Column<string>(type: "text", nullable: false),
                    checksum_sha256 = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    mime_type = table.Column<string>(type: "text", nullable: false),
                    width = table.Column<int>(type: "integer", nullable: false),
                    height = table.Column<int>(type: "integer", nullable: false),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("media_rendition_pkey", x => x.id);
                    table.CheckConstraint("media_rendition_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("media_rendition_mime_type_check", "mime_type IN ('image/jpeg','image/png','video/mp4')");
                    table.CheckConstraint("media_rendition_profile_check", "profile IN ('h264_1080p30','image_1080p')");
                    table.ForeignKey(
                        name: "media_rendition_media_asset_id_fkey",
                        column: x => x.media_asset_id,
                        principalTable: "media_asset",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "media_rendition_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "advertisement_media_idx",
                table: "advertisement",
                column: "media_asset_id");

            migrationBuilder.CreateIndex(
                name: "advertisement_org_name_idx",
                table: "advertisement",
                columns: new[] { "organization_id", "name" });

            migrationBuilder.CreateIndex(
                name: "media_asset_checksum_idx",
                table: "media_asset",
                columns: new[] { "organization_id", "checksum_sha256" });

            migrationBuilder.CreateIndex(
                name: "media_asset_org_created_idx",
                table: "media_asset",
                columns: new[] { "organization_id", "created_at" },
                descending: new[] { false, true },
                filter: "deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "media_rendition_checksum_idx",
                table: "media_rendition",
                column: "checksum_sha256");

            migrationBuilder.CreateIndex(
                name: "media_rendition_media_asset_id_profile_key",
                table: "media_rendition",
                columns: new[] { "media_asset_id", "profile" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "rotated_rendition_checksum_idx",
                table: "rotated_rendition",
                column: "checksum_sha256");

            migrationBuilder.CreateIndex(
                name: "rotated_rendition_organization_id_base_checksum_rotation_key",
                table: "rotated_rendition",
                columns: new[] { "organization_id", "base_checksum", "rotation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "rotated_rendition_queued_idx",
                table: "rotated_rendition",
                column: "created_at",
                filter: "status IN ('queued','processing')");

            migrationBuilder.AddForeignKey(
                name: "organization_fallback_asset_id_fkey",
                table: "organization",
                column: "fallback_asset_id",
                principalTable: "media_asset",
                principalColumn: "id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "organization_fallback_asset_id_fkey",
                table: "organization");

            migrationBuilder.DropTable(
                name: "advertisement");

            migrationBuilder.DropTable(
                name: "media_rendition");

            migrationBuilder.DropTable(
                name: "rotated_rendition");

            migrationBuilder.DropTable(
                name: "media_asset");
        }
    }
}
