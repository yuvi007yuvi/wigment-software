using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Reports;

namespace MRF.Weighment.LocalDatabase;

public static class LocalDatabaseSetup
{
    public static string BuildConnectionString(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        return new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            DefaultTimeout = 30,
            Pooling = true,
        }.ToString();
    }

    /// <summary>Registers the DbContext and all repository ports as scoped services.</summary>
    public static IServiceCollection AddLocalDatabase(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<WeighmentDbContext>(options => options
            .UseSqlite(connectionString)
            .ConfigureWarnings(w => w.Log((RelationalEventId.NonTransactionalMigrationOperationWarning, LogLevel.Information))));
        // ^ SQLite table rebuilds toggle PRAGMA foreign_keys outside the migration transaction.
        //   That risk is covered by the automatic pre-migration backup in InitializeAsync.
        services.AddScoped<LocalRepositories>();
        services.AddScoped<IClientRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISiteRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IInstallationRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IUserRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IWeighmentRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISlipCounterRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IConfigurationRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IMasterRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISlipPrintRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISlipResetStore>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISlipImportStore>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IWeighmentQueries, WeighmentQueries>();
        services.AddScoped<IWeighmentReportQueries, WeighmentReportQueries>();
        services.AddScoped<IInstallationIdentityStore>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IAuditLog>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISyncOutbox>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<LocalRepositories>());
        return services;
    }

    /// <summary>
    /// Applies pending migrations and enables WAL journaling (better crash safety and
    /// concurrent readers). Run once at startup before any other database access.
    ///
    /// If an existing database is about to be upgraded and <paramref name="backupDirectory"/> is
    /// given, a consistent copy is taken first (SQLite <c>VACUUM INTO</c>), because some SQLite
    /// schema changes cannot run inside a single transaction. Returns the backup path, if any.
    /// </summary>
    public static async Task<string?> InitializeAsync(WeighmentDbContext db, string? backupDirectory = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        string? backupPath = null;
        var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        if (backupDirectory is not null && applied.Count > 0 && pending.Count > 0)
        {
            Directory.CreateDirectory(backupDirectory);
            backupPath = Path.Combine(
                backupDirectory,
                $"pre-migration-{applied[^1]}-{DateTime.UtcNow:yyyyMMddHHmmss}.db");

            // VACUUM INTO takes a transactionally consistent snapshot, safe while WAL is in use.
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {backupPath}", cancellationToken).ConfigureAwait(false);
        }

        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        return backupPath;
    }
}

/// <summary>Used only by the EF Core CLI to generate migrations.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<WeighmentDbContext>
{
    public WeighmentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<WeighmentDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
