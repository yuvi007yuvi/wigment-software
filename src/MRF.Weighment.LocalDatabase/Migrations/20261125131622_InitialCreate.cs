using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_entries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    occurred_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    action = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    entity_type = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    entity_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    previous_value = table.Column<string>(type: "TEXT", nullable: true),
                    new_value = table.Column<string>(type: "TEXT", nullable: true),
                    reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_entries", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "clients",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    code = table.Column<string>(type: "TEXT", maxLength: 12, nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    address_line1 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    address_line2 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    address_city = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    address_state = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    address_postal_code = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    address_country = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    contact_contact_person = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    contact_phone = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    contact_email = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    logo = table.Column<byte[]>(type: "BLOB", nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    license_status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    license_valid_until = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    license_max_installations = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_clients", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "local_installation",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    installation_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    provisioned_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_local_installation", x => x.id);
                    table.CheckConstraint("ck_local_installation_singleton", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "slip_counters",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    installation_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    period_key = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    last_value = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_slip_counters", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sync_outbox",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    entity_type = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    entity_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false),
                    operation = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    enqueued_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sync_outbox", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "configuration_profiles",
                columns: table => new
                {
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false),
                    json = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_configuration_profiles", x => x.client_id);
                    table.ForeignKey(
                        name: "fk_configuration_profiles_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sites",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    code = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    address_line1 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    address_line2 = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    address_city = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    address_state = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    address_postal_code = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    address_country = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    time_zone_id = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sites", x => x.id);
                    table.ForeignKey(
                        name: "fk_sites_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    username = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    role = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    password_hash = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    site_ids = table.Column<string>(type: "TEXT", nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false),
                    must_change_password = table.Column<bool>(type: "INTEGER", nullable: false),
                    failed_sign_in_count = table.Column<int>(type: "INTEGER", nullable: false),
                    locked_until_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    last_sign_in_at_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_users", x => x.id);
                    table.ForeignKey(
                        name: "fk_users_clients_client_id",
                        column: x => x.client_id,
                        principalTable: "clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "installations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    code = table.Column<string>(type: "TEXT", maxLength: 4, nullable: false),
                    machine_name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    registered_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    revoked_at_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_installations", x => x.id);
                    table.ForeignKey(
                        name: "fk_installations_sites_site_id",
                        column: x => x.site_id,
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "weighment_transactions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    client_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    site_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    installation_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    slip_number = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    direction = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    sequence = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    vehicle_number = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    material_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    party_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    driver_name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    driver_mobile = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    remarks = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    first_weight_g = table.Column<long>(type: "INTEGER", nullable: false),
                    first_captured_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    first_capture_mode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    first_captured_by_user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    first_was_stable = table.Column<bool>(type: "INTEGER", nullable: false),
                    second_weight_g = table.Column<long>(type: "INTEGER", nullable: true),
                    second_captured_at_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    second_capture_mode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    second_captured_by_user_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    second_was_stable = table.Column<bool>(type: "INTEGER", nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    created_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    updated_at_utc = table.Column<long>(type: "INTEGER", nullable: false),
                    cancelled_at_utc = table.Column<long>(type: "INTEGER", nullable: true),
                    cancelled_by_user_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    cancellation_reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    revision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_weighment_transactions", x => x.id);
                    table.ForeignKey(
                        name: "fk_weighment_transactions_sites_site_id",
                        column: x => x.site_id,
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_client_id_occurred_at_utc",
                table: "audit_entries",
                columns: new[] { "client_id", "occurred_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_entries_entity_type_entity_id",
                table: "audit_entries",
                columns: new[] { "entity_type", "entity_id" });

            migrationBuilder.CreateIndex(
                name: "ix_clients_code",
                table: "clients",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_installations_site_id_code",
                table: "installations",
                columns: new[] { "site_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sites_client_id_code",
                table: "sites",
                columns: new[] { "client_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_slip_counters_site_id_installation_id_period_key",
                table: "slip_counters",
                columns: new[] { "site_id", "installation_id", "period_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sync_outbox_enqueued_at_utc",
                table: "sync_outbox",
                column: "enqueued_at_utc");

            migrationBuilder.CreateIndex(
                name: "ix_sync_outbox_entity_type_entity_id",
                table: "sync_outbox",
                columns: new[] { "entity_type", "entity_id" });

            migrationBuilder.CreateIndex(
                name: "ix_users_client_id_username",
                table: "users",
                columns: new[] { "client_id", "username" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_client_id_site_id_created_at_utc",
                table: "weighment_transactions",
                columns: new[] { "client_id", "site_id", "created_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_client_id_site_id_slip_number",
                table: "weighment_transactions",
                columns: new[] { "client_id", "site_id", "slip_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_client_id_site_id_status_vehicle_number",
                table: "weighment_transactions",
                columns: new[] { "client_id", "site_id", "status", "vehicle_number" });

            migrationBuilder.CreateIndex(
                name: "ix_weighment_transactions_site_id",
                table: "weighment_transactions",
                column: "site_id");

            // Hand-written: database-level protection that holds even if application code or
            // a SQL tool tries to rewrite history. Audit rows are append-only and weighments are
            // never deleted (they are cancelled instead).
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_audit_entries_no_update BEFORE UPDATE ON audit_entries " +
                "BEGIN SELECT RAISE(ABORT, 'audit_entries is append-only'); END;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_audit_entries_no_delete BEFORE DELETE ON audit_entries " +
                "BEGIN SELECT RAISE(ABORT, 'audit_entries is append-only'); END;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_weighment_transactions_no_delete BEFORE DELETE ON weighment_transactions " +
                "BEGIN SELECT RAISE(ABORT, 'weighment transactions cannot be deleted'); END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_weighment_transactions_no_delete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_audit_entries_no_delete;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_audit_entries_no_update;");

            migrationBuilder.DropTable(
                name: "audit_entries");

            migrationBuilder.DropTable(
                name: "configuration_profiles");

            migrationBuilder.DropTable(
                name: "installations");

            migrationBuilder.DropTable(
                name: "local_installation");

            migrationBuilder.DropTable(
                name: "slip_counters");

            migrationBuilder.DropTable(
                name: "sync_outbox");

            migrationBuilder.DropTable(
                name: "users");

            migrationBuilder.DropTable(
                name: "weighment_transactions");

            migrationBuilder.DropTable(
                name: "sites");

            migrationBuilder.DropTable(
                name: "clients");
        }
    }
}
