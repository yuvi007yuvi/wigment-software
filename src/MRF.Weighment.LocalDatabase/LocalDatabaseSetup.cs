using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;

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
        services.AddDbContext<WeighmentDbContext>(options => options.UseSqlite(connectionString));
        services.AddScoped<LocalRepositories>();
        services.AddScoped<IClientRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISiteRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IInstallationRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IUserRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IWeighmentRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISlipCounterRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IConfigurationRepository>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IInstallationIdentityStore>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IAuditLog>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<ISyncOutbox>(sp => sp.GetRequiredService<LocalRepositories>());
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<LocalRepositories>());
        return services;
    }

    /// <summary>
    /// Applies pending migrations and enables WAL journaling (better crash safety and
    /// concurrent readers). Run once at startup before any other database access.
    /// </summary>
    public static async Task InitializeAsync(WeighmentDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Used only by the EF Core CLI to generate migrations.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<WeighmentDbContext>
{
    public WeighmentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<WeighmentDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
