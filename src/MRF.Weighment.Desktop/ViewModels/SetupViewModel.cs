using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// First-run setup of this installation. Until cloud registration exists (Phase 7) the client,
/// site and first administrator are entered here; the licence is recorded as active with no
/// end date and a single installation, and will be replaced by the cloud-issued licence.
/// </summary>
public sealed partial class SetupViewModel : ViewModelBase
{
    public SetupViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
        TimeZones = new ReadOnlyCollection<TimeZoneInfo>(TimeZoneInfo.GetSystemTimeZones().ToList());
        SelectedTimeZone = TimeZoneInfo.Local;
        MachineName = Environment.MachineName;
    }

    public ReadOnlyCollection<TimeZoneInfo> TimeZones { get; }

    [ObservableProperty] private string _clientCode = string.Empty;
    [ObservableProperty] private string _clientName = string.Empty;
    [ObservableProperty] private string _addressLine1 = string.Empty;
    [ObservableProperty] private string _city = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private string _postalCode = string.Empty;
    [ObservableProperty] private string _country = string.Empty;
    [ObservableProperty] private string _phone = string.Empty;
    [ObservableProperty] private string _email = string.Empty;
    [ObservableProperty] private string _siteCode = string.Empty;
    [ObservableProperty] private string _siteName = string.Empty;
    [ObservableProperty] private TimeZoneInfo? _selectedTimeZone;
    [ObservableProperty] private string _installationCode = string.Empty;
    [ObservableProperty] private string _machineName;
    [ObservableProperty] private string _adminUsername = string.Empty;
    [ObservableProperty] private string _adminDisplayName = string.Empty;

    public async Task<bool> ProvisionAsync(string password, string confirmPassword)
    {
        if (password != confirmPassword)
        {
            ErrorMessage = "The passwords do not match.";
            return false;
        }

        if (SelectedTimeZone is null)
        {
            ErrorMessage = "Select the site's time zone.";
            return false;
        }

        var address = new PostalAddress(AddressLine1, null, City, NullIfBlank(State), NullIfBlank(PostalCode), Country);
        var request = new ProvisioningRequest(
            ClientCode,
            ClientName,
            address,
            new ContactDetails(null, NullIfBlank(Phone), NullIfBlank(Email)),
            new License(LicenseStatus.Active, ValidUntil: null, MaxInstallations: 1),
            SiteCode,
            SiteName,
            address with { },
            SelectedTimeZone.Id,
            InstallationCode,
            MachineName,
            AdminUsername,
            AdminDisplayName,
            password);

        return await RunAsync<InstallationProvisioningService>(s => s.ProvisionAsync(request)).ConfigureAwait(true);
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
