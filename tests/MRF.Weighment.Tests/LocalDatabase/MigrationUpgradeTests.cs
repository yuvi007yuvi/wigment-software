using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>Upgrading a database that already holds data, the way a deployed installation is upgraded.</summary>
public class MigrationUpgradeTests
{
    [Fact]
    public async Task Upgrade_from_initial_schema_backs_up_first_and_keeps_data_and_triggers()
    {
        // A real file database, as deployed: VACUUM INTO from an in-memory database writes to memory, not disk.
        var workDir = Path.Combine(Path.GetTempPath(), "mrf-weighment-tests", Guid.NewGuid().ToString("N"));
        var backupDir = Path.Combine(workDir, "backups");
        Directory.CreateDirectory(workDir);
        var h = await LocalDbHarness.CreateAsync(migrate: false, databaseFile: Path.Combine(workDir, "weighment.db"));

        try
        {
            // An installation provisioned on the first released schema.
            await h.RunAsync<WeighmentDbContext>(db => db.GetService<IMigrator>().MigrateAsync("20261125131622_InitialCreate"));
            // Provisioning writes through the current model, which has columns added since; add them
            // for the insert only, then remove them so the database is back at the old schema.
            await h.RunAsync<WeighmentDbContext>(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE users ADD COLUMN custom_role_id TEXT NULL"));
            await h.ProvisionAsync();
            await h.RunAsync<WeighmentDbContext>(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE users DROP COLUMN custom_role_id"));

            var backup = await h.RunAsync<WeighmentDbContext, string?>(db => LocalDatabaseSetup.InitializeAsync(db, backupDir));

            Assert.NotNull(backup);
            var found = Directory.Exists(backupDir) ? string.Join(", ", Directory.GetFiles(backupDir)) : "(no directory)";
            Assert.True(File.Exists(backup), $"Expected {backup}; found: {found}");
            Assert.Contains("InitialCreate", Path.GetFileName(backup), StringComparison.Ordinal);

            // The backup is a readable database at the old version, holding the provisioned client.
            await using (var copy = new SqliteConnection($"Data Source={backup};Mode=ReadOnly;Pooling=False"))
            {
                await copy.OpenAsync();
                await using var cmd = copy.CreateCommand();
                cmd.CommandText = "SELECT code FROM clients";
                Assert.Equal("ACME", await cmd.ExecuteScalarAsync());
            }

            await h.RunAsync<WeighmentDbContext>(async db =>
            {
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
                Assert.Equal("ACME", (await db.Clients.SingleAsync()).Code);
                var triggers = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'trigger'").ToListAsync();
                Assert.Contains("trg_weighment_transactions_no_delete", triggers);
                Assert.Contains("trg_audit_entries_no_update", triggers);
            });

            // Signing in still works on the upgraded database.
            await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        }
        finally
        {
            await h.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Fresh_database_needs_no_backup()
    {
        await using var h = await LocalDbHarness.CreateAsync(migrate: false);
        var backupDir = Path.Combine(Path.GetTempPath(), "mrf-weighment-tests", Guid.NewGuid().ToString("N"));

        var backup = await h.RunAsync<WeighmentDbContext, string?>(db => LocalDatabaseSetup.InitializeAsync(db, backupDir));

        Assert.Null(backup);
        Assert.False(Directory.Exists(backupDir));
    }
}
