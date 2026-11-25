using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.LocalDatabase;
using MRF.Weighment.Security;
using MRF.Weighment.Tests.Fakes;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>
/// Real application + real SQLite (in-memory, shared-cache) wired exactly like the desktop app,
/// except for a controllable clock and a fast password hasher. Each test gets its own database.
/// </summary>
public sealed class LocalDbHarness : IAsyncDisposable
{
    public const string AdminUsername = "admin";
    public const string AdminPassword = "correct-horse-42";

    private readonly SqliteConnection _keepAlive;

    private LocalDbHarness(SqliteConnection keepAlive, ServiceProvider services)
    {
        _keepAlive = keepAlive;
        Services = services;
    }

    public ServiceProvider Services { get; }

    public FakeClock Clock => (FakeClock)Services.GetRequiredService<IClock>();

    public SessionState Session => Services.GetRequiredService<SessionState>();

    public string ConnectionString { get; private init; } = string.Empty;

    /// <param name="migrate">Apply all migrations (false to start from an empty database).</param>
    /// <param name="databaseFile">Use a real database file (as in production) instead of shared-cache memory.</param>
    public static async Task<LocalDbHarness> CreateAsync(bool migrate = true, string? databaseFile = null)
    {
        var connectionString = databaseFile is not null
            ? LocalDatabaseSetup.BuildConnectionString(databaseFile)
            : new SqliteConnectionStringBuilder
            {
                DataSource = "test-" + Guid.NewGuid().ToString("N"),
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                ForeignKeys = true,
            }.ToString();

        // An in-memory database lives as long as at least one connection is open.
        var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();

        var services = new ServiceCollection()
            .AddWeighmentApplication()
            .AddLocalDatabase(connectionString)
            .AddSingleton<IClock, FakeClock>()
            .AddSingleton<IPasswordHasher>(new Pbkdf2PasswordHasher(iterations: 1_000))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        var harness = new LocalDbHarness(keepAlive, services) { ConnectionString = connectionString };
        if (migrate)
        {
            await harness.RunAsync<WeighmentDbContext>(db => LocalDatabaseSetup.InitializeAsync(db));
        }

        return harness;
    }

    /// <summary>Runs work in a fresh DI scope (fresh DbContext), like one UI operation.</summary>
    public async Task<T> RunAsync<TService, T>(Func<TService, Task<T>> work)
        where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task RunAsync<TService>(Func<TService, Task> work)
        where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task<InstallationIdentity> ProvisionAsync(string installationCode = "A1", string timeZone = "UTC") =>
        RunAsync<InstallationProvisioningService, InstallationIdentity>(s => s.ProvisionAsync(new ProvisioningRequest(
            "ACME",
            "Test Client",
            new PostalAddress("Line 1", null, "City", null, null, "India"),
            new ContactDetails(null, "+91 90000 00000", null),
            new License(LicenseStatus.Active, null, 3),
            "S1",
            "Site One",
            new PostalAddress("Site Line 1", null, "City", null, null, "India"),
            timeZone,
            installationCode,
            "WB-PC-01",
            AdminUsername,
            "First Admin",
            AdminPassword)));

    public async Task<SignedInUser> ProvisionAndSignInAsync()
    {
        await ProvisionAsync();
        return await SignInAsync(AdminUsername, AdminPassword);
    }

    /// <summary>An active, all-sites material created the first time an admin signs in.</summary>
    public Guid MaterialId { get; private set; }

    public async Task<SignedInUser> SignInAsync(string username, string password)
    {
        var user = await RunAsync<AuthenticationService, SignedInUser>(a => a.SignInAsync(username, password));
        if (MaterialId == Guid.Empty && user.Permissions.Contains(MRF.Weighment.Domain.Security.Permission.ManageMasters))
        {
            var material = await RunAsync<MasterDataService, MaterialSummary>(m =>
                m.CreateMaterialAsync(new MaterialInput("TEST-MAT", "Test material", null, [])));
            MaterialId = material.Id;
        }

        return user;
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await _keepAlive.DisposeAsync();
    }
}
