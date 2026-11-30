using System.Collections.ObjectModel;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Common;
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

    public const int LastStep = 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClientStep), nameof(IsSiteStep), nameof(IsAdminStep), nameof(IsLastStep), nameof(CanGoBack), nameof(StepTitle))]
    private int _step;

    [ObservableProperty] private string? _generatedPasswordNote;

    public bool IsClientStep => Step == 0;

    public bool IsSiteStep => Step == 1;

    public bool IsAdminStep => Step == 2;

    public bool IsLastStep => Step == LastStep;

    public bool CanGoBack => Step > 0;

    public string StepTitle => $"Step {Step + 1} of {LastStep + 1}: " + Step switch { 0 => "Client", 1 => "Site and installation", _ => "First administrator" };

    /// <summary>Raised when auto-fill generates a password, so the window can put it into the password boxes.</summary>
    public event EventHandler<string>? PasswordGenerated;

    [RelayCommand]
    private void Back()
    {
        ErrorMessage = null;
        Step = Math.Max(0, Step - 1);
    }

    /// <summary>Moves to the next step once the current one is complete. Returns false (with a message) if not.</summary>
    public bool TryNext()
    {
        ErrorMessage = null;
        var missing = Step switch
        {
            0 => FirstBlank(("Client code", ClientCode), ("Company name", ClientName), ("Address", AddressLine1), ("City", City), ("Country", Country)),
            1 => FirstBlank(("Site code", SiteCode), ("Site name", SiteName), ("Installation code", InstallationCode)),
            _ => null,
        };
        if (missing is not null)
        {
            ErrorMessage = $"Enter {missing}, or press Auto fill.";
            return false;
        }

        if (Step == 0 && string.IsNullOrWhiteSpace(Phone) && string.IsNullOrWhiteSpace(Email))
        {
            ErrorMessage = "Enter a phone number or an email address, or press Auto fill.";
            return false;
        }

        Step = Math.Min(LastStep, Step + 1);
        return true;
    }

    /// <summary>
    /// Fills the blank fields of the current step with sensible values (codes made from the names,
    /// this PC's country, time zone and name). Anything already typed is kept.
    /// </summary>
    [RelayCommand]
    private void AutoFill()
    {
        ErrorMessage = null;
        switch (Step)
        {
            case 0:
                if (string.IsNullOrWhiteSpace(ClientName))
                {
                    ClientName = "My Company";
                }

                if (string.IsNullOrWhiteSpace(ClientCode))
                {
                    ClientCode = CodeSuggester.FromName(ClientName, Client.CodeMaxLength);
                }

                Fill(() => AddressLine1, v => AddressLine1 = v, "To be updated");
                Fill(() => City, v => City = v, "To be updated");
                Fill(() => Country, v => Country = v, CodeSuggester.CurrentCountry() is { Length: > 0 } c ? c : "India");
                if (string.IsNullOrWhiteSpace(Phone) && string.IsNullOrWhiteSpace(Email))
                {
                    Phone = "0000000000";
                }

                break;

            case 1:
                if (string.IsNullOrWhiteSpace(SiteName))
                {
                    SiteName = string.IsNullOrWhiteSpace(City) || City == "To be updated" ? "Main MRF" : City.Trim() + " MRF";
                }

                if (string.IsNullOrWhiteSpace(SiteCode))
                {
                    SiteCode = CodeSuggester.FromName(SiteName, Site.CodeMaxLength);
                }

                Fill(() => InstallationCode, v => InstallationCode = v, "A1");
                Fill(() => MachineName, v => MachineName = v, Environment.MachineName);
                SelectedTimeZone ??= TimeZoneInfo.Local;
                break;

            default:
                Fill(() => AdminUsername, v => AdminUsername = v, "admin");
                Fill(() => AdminDisplayName, v => AdminDisplayName = v, "Administrator");
                var password = GeneratePassword();
                GeneratedPasswordNote = $"Generated password (write it down, it is not shown again): {password}";
                PasswordGenerated?.Invoke(this, password);
                break;
        }
    }

    private static void Fill(Func<string> get, Action<string> set, string value)
    {
        if (string.IsNullOrWhiteSpace(get()))
        {
            set(value);
        }
    }

    private static string? FirstBlank(params (string Label, string Value)[] fields) =>
        fields.FirstOrDefault(f => string.IsNullOrWhiteSpace(f.Value)).Label;

    /// <summary>16 characters from an unambiguous alphabet (no 0/O, 1/l/I), with at least one letter and one digit.</summary>
    internal static string GeneratePassword()
    {
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz";
        const string digits = "23456789";
        const string all = letters + digits;
        var chars = new char[16];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        chars[RandomNumberGenerator.GetInt32(chars.Length)] = letters[RandomNumberGenerator.GetInt32(letters.Length)];
        var digitAt = RandomNumberGenerator.GetInt32(chars.Length);
        chars[digitAt] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        if (!chars.Any(char.IsAsciiLetter))
        {
            chars[(digitAt + 1) % chars.Length] = letters[RandomNumberGenerator.GetInt32(letters.Length)];
        }

        return new string(chars);
    }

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
