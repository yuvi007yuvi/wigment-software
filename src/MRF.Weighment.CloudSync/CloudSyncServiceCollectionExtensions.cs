using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MRF.Weighment.CloudSync;

public static class CloudSyncServiceCollectionExtensions
{
    /// <summary>
    /// Registers the sync engine. Credentials live in <paramref name="credentialFile"/>, DPAPI-encrypted.
    /// The engine is not started here: call <see cref="SyncEngine.Start"/> once the local database is ready.
    /// </summary>
    public static IServiceCollection AddCloudSync(this IServiceCollection services, string credentialFile, string appVersion)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ICloudCredentialStore>(_ => new DpapiCredentialStore(credentialFile));
        services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        services.AddSingleton<ICloudAccountProvisioner>(sp => new SupabaseAccountProvisioner(sp.GetRequiredService<HttpClient>()));
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<HttpClient>();
            var time = sp.GetRequiredService<TimeProvider>();
            return new SyncEngine(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ICloudCredentialStore>(),
                settings => new SupabaseSyncClient(http, settings, time),
                time,
                sp.GetRequiredService<ILogger<SyncEngine>>(),
                appVersion,
                sp.GetRequiredService<ICloudAccountProvisioner>());
        });
        return services;
    }
}
