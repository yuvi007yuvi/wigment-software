using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MRF.Weighment.LocalDatabase.Migrations
{
    /// <summary>
    /// Hand-written. Restores the no-delete trigger on weighment_transactions, which the
    /// SQLite table rebuild in AddMasters dropped. It has to be its own migration: EF Core runs
    /// SQLite table rebuilds at the end of a migration, after any custom SQL in that migration.
    /// The test Protective_triggers_exist_after_all_migrations guards this.
    /// </summary>
    public partial class RestoreWeighmentTriggers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "CREATE TRIGGER IF NOT EXISTS trg_weighment_transactions_no_delete BEFORE DELETE ON weighment_transactions " +
                "BEGIN SELECT RAISE(ABORT, 'weighment transactions cannot be deleted'); END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_weighment_transactions_no_delete;");
        }
    }
}
