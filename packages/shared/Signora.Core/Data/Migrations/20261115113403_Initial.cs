using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Signora.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-written: privileges and an expression index, which EF Core does not model
            // (database-schema.md §1, §2.1, §2.8). The grants to signora_app are default
            // privileges of signora_owner, so running as any other role would leave the app
            // without access: refuse. Default privileges come first, so they cover every table
            // created below and in later migrations.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                  IF current_user <> 'signora_owner' THEN
                    RAISE EXCEPTION 'Run migrations as signora_owner, not %', current_user;
                  END IF;
                END
                $$;
                ALTER DEFAULT PRIVILEGES FOR ROLE signora_owner IN SCHEMA public
                  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO signora_app;
                """);

            migrationBuilder.CreateTable(
                name: "app_user",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    email = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    oidc_issuer = table.Column<string>(type: "text", nullable: true),
                    oidc_subject = table.Column<string>(type: "text", nullable: true),
                    is_platform_admin = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    last_login_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("app_user_pkey", x => x.id);
                    table.CheckConstraint("app_user_oidc_check", "(oidc_issuer IS NULL) = (oidc_subject IS NULL)");
                });

            migrationBuilder.CreateTable(
                name: "organization",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    name = table.Column<string>(type: "text", nullable: false),
                    default_fit = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'contain'"),
                    default_background_color = table.Column<string>(type: "text", nullable: false, defaultValueSql: "'#000000'"),
                    fallback_asset_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("organization_pkey", x => x.id);
                    table.CheckConstraint("organization_default_background_color_check", "default_background_color ~ '^#[0-9a-f]{6}$'");
                    table.CheckConstraint("organization_default_fit_check", "default_fit IN ('contain','cover','stretch','native')");
                    table.CheckConstraint("organization_name_check", "length(name) BETWEEN 1 AND 200");
                });

            migrationBuilder.CreateTable(
                name: "audit_log",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    target_type = table.Column<string>(type: "text", nullable: true),
                    target_id = table.Column<Guid>(type: "uuid", nullable: true),
                    details = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'"),
                    ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    user_agent = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("audit_log_pkey", x => x.id);
                    table.CheckConstraint("audit_log_actor_type_check", "actor_type IN ('user','device','system')");
                    table.ForeignKey(
                        name: "audit_log_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "membership",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("membership_pkey", x => x.id);
                    table.CheckConstraint("membership_role_check", "role IN ('owner','administrator','editor','viewer')");
                    table.ForeignKey(
                        name: "membership_created_by_fkey",
                        column: x => x.created_by,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "membership_organization_id_fkey",
                        column: x => x.organization_id,
                        principalTable: "organization",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "membership_user_id_fkey",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "app_user_oidc_key",
                table: "app_user",
                columns: new[] { "oidc_issuer", "oidc_subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "audit_log_org_time_idx",
                table: "audit_log",
                columns: new[] { "organization_id", "occurred_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "audit_log_target_idx",
                table: "audit_log",
                columns: new[] { "target_type", "target_id" });

            migrationBuilder.CreateIndex(
                name: "membership_organization_id_user_id_key",
                table: "membership",
                columns: new[] { "organization_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "membership_user_id_idx",
                table: "membership",
                column: "user_id");

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX app_user_email_key ON app_user (lower(email));
                REVOKE UPDATE, DELETE, TRUNCATE ON audit_log FROM signora_app;
                -- The readiness check (api-spec.md §9) asks, as signora_app, whether migrations are pending.
                GRANT SELECT ON "__EFMigrationsHistory" TO signora_app;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                REVOKE SELECT ON "__EFMigrationsHistory" FROM signora_app;
                ALTER DEFAULT PRIVILEGES FOR ROLE signora_owner IN SCHEMA public
                  REVOKE SELECT, INSERT, UPDATE, DELETE ON TABLES FROM signora_app;
                """);

            migrationBuilder.DropTable(
                name: "audit_log");

            migrationBuilder.DropTable(
                name: "membership");

            migrationBuilder.DropTable(
                name: "app_user");

            migrationBuilder.DropTable(
                name: "organization");
        }
    }
}
