using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Tenancy;
using MRF.Weighment.Application.Weighing;

namespace MRF.Weighment.Application;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>
    /// Registers the use cases. The session is a singleton (one per running app); use cases are
    /// scoped so each UI operation gets a fresh unit of work. Persistence and a password hasher
    /// must be registered separately.
    /// </summary>
    public static IServiceCollection AddWeighmentApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<SessionState>();
        services.AddSingleton<ISessionContext>(sp => sp.GetRequiredService<SessionState>());

        services.AddScoped<ChangeRecorder>();
        services.AddScoped<ISiteRulesProvider, ConfigurationSiteRulesProvider>();
        services.AddScoped<ISlipNumberAllocator, SlipNumberAllocator>();
        services.AddScoped<ConfigurationService>();
        services.AddScoped<ClientAdministrationService>();
        services.AddScoped<SiteManagementService>();
        services.AddScoped<WeighmentService>();
        services.AddScoped<Weighing.SlipImportService>();
        services.AddScoped<Weighing.RemoteSlipImportHandler>();
        services.AddScoped<WeighmentQueryService>();
        services.AddScoped<Reports.WeighmentReportService>();
        services.AddScoped<Masters.MasterDataService>();
        services.AddScoped<Masters.FleetService>();
        services.AddScoped<Masters.ProjectDataImportService>();
        services.AddScoped<Masters.RemoteMasterCommandHandler>();
        services.AddScoped<Weighing.RemoteWeighmentCommandHandler>();
        services.AddScoped<Printing.SlipService>();
        services.AddScoped<Printing.SlipResetService>();
        services.AddScoped<AuthenticationService>();
        services.AddScoped<UserManagementService>();
        services.AddScoped<RoleManagementService>();
        services.AddScoped<RemoteUserCommandHandler>();
        services.AddScoped<InstallationProvisioningService>();
        return services;
    }
}
