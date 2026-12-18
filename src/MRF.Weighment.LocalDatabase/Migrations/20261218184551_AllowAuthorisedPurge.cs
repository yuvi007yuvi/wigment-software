using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <summary>
    /// Hand-written. A slip may be removed completely when an authorised web user orders it (the PC
    /// applies the request and keeps an audit entry). The delete triggers stay in force for everything
    /// else: a weighment, or its slip prints, can only be deleted while its id is listed in
    /// purge_authorisations, and the application lists it only for the length of that one transaction.
    /// No table is rebuilt here, so the triggers are not lost (see RestoreWeighmentTriggers).
    /// </summary>
    public partial class AllowAuthorisedPurge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE TABLE IF NOT EXISTS purge_authorisations (entity_id TEXT NOT NULL PRIMARY KEY);");

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_weighment_transactions_no_delete;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_weighment_transactions_no_delete BEFORE DELETE ON weighment_transactions " +
                "WHEN NOT EXISTS (SELECT 1 FROM purge_authorisations a WHERE a.entity_id = OLD.id COLLATE NOCASE) " +
                "BEGIN SELECT RAISE(ABORT, 'weighment transactions cannot be deleted'); END;");

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_slip_prints_no_delete;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_slip_prints_no_delete BEFORE DELETE ON slip_prints " +
                "WHEN NOT EXISTS (SELECT 1 FROM purge_authorisations a WHERE a.entity_id = OLD.weighment_id COLLATE NOCASE) " +
                "BEGIN SELECT RAISE(ABORT, 'slip_prints is append-only'); END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_slip_prints_no_delete;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_slip_prints_no_delete BEFORE DELETE ON slip_prints " +
                "BEGIN SELECT RAISE(ABORT, 'slip_prints is append-only'); END;");

            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_weighment_transactions_no_delete;");
            migrationBuilder.Sql(
                "CREATE TRIGGER trg_weighment_transactions_no_delete BEFORE DELETE ON weighment_transactions " +
                "BEGIN SELECT RAISE(ABORT, 'weighment transactions cannot be deleted'); END;");

            migrationBuilder.Sql("DROP TABLE IF EXISTS purge_authorisations;");
        }
    }
}
