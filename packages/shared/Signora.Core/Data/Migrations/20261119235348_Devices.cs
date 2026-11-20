using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Devices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "device",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    location = table.Column<string>(type: "text", nullable: true),
                    rotation = table.Column<short>(type: "smallint", nullable: false, defaultValueSql: "0"),
                    resolution_override_width = table.Column<int>(type: "integer", nullable: true),
                    resolution_override_height = table.Column<int>(type: "integer", nullable: true),
                    default_fit = table.Column<string>(type: "text", nullable: true),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_pkey", x => x.id);
                    table.CheckConstraint("device_default_fit_check", "default_fit IN ('contain','cover','stretch','native')");
                    table.CheckConstraint("device_location_check", "length(location) <= 200");
                    table.CheckConstraint("device_name_check", "length(name) BETWEEN 1 AND 100");
                    table.CheckConstraint("device_resolution_override_check", "(resolution_override_width IS NULL) = (resolution_override_height IS NULL)");
                    table.CheckConstraint("device_resolution_override_height_check", "resolution_override_height IS NULL OR resolution_override_height BETWEEN 240 AND 4320");
                    table.CheckConstraint("device_resolution_override_width_check", "resolution_override_width IS NULL OR resolution_override_width BETWEEN 320 AND 7680");
                    table.CheckConstraint("device_rotation_check", "rotation IN (0,90,180,270)");
                    table.ForeignKey(
                        name: "device_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_revoked_by_fkey",
                        column: x => x.revoked_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_auth_challenge",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_auth_challenge_pkey", x => x.id);
                    table.CheckConstraint("device_auth_challenge_nonce_check", "length(nonce) = 32");
                });

            migrationBuilder.CreateTable(
                name: "device_heartbeat",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    player_status = table.Column<string>(type: "text", nullable: true),
                    cpu_percent = table.Column<float>(type: "real", nullable: true),
                    memory_percent = table.Column<float>(type: "real", nullable: true),
                    cpu_temp_c = table.Column<float>(type: "real", nullable: true),
                    disk_free_bytes = table.Column<long>(type: "bigint", nullable: true),
                    active_manifest_hash = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_heartbeat_pkey", x => x.id);
                    table.ForeignKey(
                        name: "device_heartbeat_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "device_heartbeat_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_pairing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    code = table.Column<string>(type: "text", nullable: false),
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    key_fingerprint = table.Column<string>(type: "text", nullable: false),
                    device_info = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'"),
                    requester_ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    claimed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_pairing_pkey", x => x.id);
                    table.CheckConstraint("device_pairing_code_check", "code ~ '^[0-9A-HJKMNP-TV-Z]{8}$'");
                    table.CheckConstraint("device_pairing_key_fingerprint_check", "key_fingerprint ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("device_pairing_public_key_check", "length(public_key) = 32");
                    table.ForeignKey(
                        name: "device_pairing_claimed_by_fkey",
                        column: x => x.claimed_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_pairing_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_pairing_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_state",
                columns: table => new
                {
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    player_version = table.Column<string>(type: "text", nullable: true),
                    boot_id = table.Column<string>(type: "text", nullable: true),
                    uptime_seconds = table.Column<long>(type: "bigint", nullable: true),
                    clock_synced = table.Column<bool>(type: "boolean", nullable: true),
                    player_status = table.Column<string>(type: "text", nullable: true),
                    active_deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    active_manifest_hash = table.Column<string>(type: "text", nullable: true),
                    previous_manifest_hash = table.Column<string>(type: "text", nullable: true),
                    current_item_id = table.Column<Guid>(type: "uuid", nullable: true),
                    current_advertisement_id = table.Column<Guid>(type: "uuid", nullable: true),
                    current_item_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sync_state = table.Column<string>(type: "text", nullable: true),
                    sync_error_code = table.Column<string>(type: "text", nullable: true),
                    sync_error_message = table.Column<string>(type: "text", nullable: true),
                    last_sync_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_playback_error_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_playback_error_code = table.Column<string>(type: "text", nullable: true),
                    update_state = table.Column<string>(type: "jsonb", nullable: true),
                    cpu_percent = table.Column<float>(type: "real", nullable: true),
                    memory_percent = table.Column<float>(type: "real", nullable: true),
                    cpu_temp_c = table.Column<float>(type: "real", nullable: true),
                    throttled_flags = table.Column<int>(type: "integer", nullable: true),
                    disk_free_bytes = table.Column<long>(type: "bigint", nullable: true),
                    disk_total_bytes = table.Column<long>(type: "bigint", nullable: true),
                    display_connected = table.Column<bool>(type: "boolean", nullable: true),
                    display_width = table.Column<int>(type: "integer", nullable: true),
                    display_height = table.Column<int>(type: "integer", nullable: true),
                    display_refresh_hz = table.Column<float>(type: "real", nullable: true),
                    inventory = table.Column<string>(type: "jsonb", nullable: true),
                    inventory_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_state_pkey", x => x.device_id);
                    table.CheckConstraint("device_state_player_status_check", "player_status IN ('pairing','idle','playing','fallback','error')");
                    table.CheckConstraint("device_state_sync_state_check", "sync_state IN ('idle','downloading','staged','failed')");
                    table.ForeignKey(
                        name: "device_state_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "device_state_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                })
                .Annotation("Npgsql:StorageParameter:fillfactor", 70);

            migrationBuilder.CreateTable(
                name: "device_credential",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    algorithm = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'ed25519'"),
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    key_fingerprint = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    pairing_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_credential_pkey", x => x.id);
                    table.CheckConstraint("device_credential_algorithm_check", "algorithm = 'ed25519'");
                    table.CheckConstraint("device_credential_key_fingerprint_check", "key_fingerprint ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("device_credential_public_key_check", "length(public_key) = 32");
                    table.CheckConstraint("device_credential_status_check", "status IN ('active','revoked')");
                    table.ForeignKey(
                        name: "device_credential_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_credential_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_credential_pairing_id_fkey",
                        column: x => x.pairing_id,
                        principalTable: "device_pairing",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "device_credential_revoked_by_fkey",
                        column: x => x.revoked_by,
                        principalTable: "app_user",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "device_access_token",
                columns: table => new
                {
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    credential_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("device_access_token_pkey", x => x.token_hash);
                    table.CheckConstraint("device_access_token_token_hash_check", "length(token_hash) = 32");
                    table.ForeignKey(
                        name: "device_access_token_credential_id_fkey",
                        column: x => x.credential_id,
                        principalTable: "device_credential",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_access_token_device_id_fkey",
                        column: x => x.device_id,
                        principalTable: "device",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "device_access_token_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "device_org_location_idx",
                table: "device",
                columns: new[] { "organization_id", "location" });

            migrationBuilder.CreateIndex(
                name: "device_org_name_idx",
                table: "device",
                columns: new[] { "organization_id", "name" });

            migrationBuilder.CreateIndex(
                name: "device_access_token_device_idx",
                table: "device_access_token",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "device_access_token_expires_idx",
                table: "device_access_token",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "device_credential_key_fingerprint_key",
                table: "device_credential",
                column: "key_fingerprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "device_credential_one_active_key",
                table: "device_credential",
                column: "device_id",
                unique: true,
                filter: "status = 'active'");

            migrationBuilder.CreateIndex(
                name: "device_heartbeat_device_time_idx",
                table: "device_heartbeat",
                columns: new[] { "device_id", "recorded_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "device_heartbeat_time_idx",
                table: "device_heartbeat",
                column: "recorded_at");

            migrationBuilder.CreateIndex(
                name: "device_pairing_fingerprint_idx",
                table: "device_pairing",
                columns: new[] { "key_fingerprint", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "device_pairing_open_code_key",
                table: "device_pairing",
                column: "code",
                unique: true,
                filter: "claimed_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "device_access_token");

            migrationBuilder.DropTable(
                name: "device_auth_challenge");

            migrationBuilder.DropTable(
                name: "device_heartbeat");

            migrationBuilder.DropTable(
                name: "device_state");

            migrationBuilder.DropTable(
                name: "device_credential");

            migrationBuilder.DropTable(
                name: "device_pairing");

            migrationBuilder.DropTable(
                name: "device");
        }
    }
}
