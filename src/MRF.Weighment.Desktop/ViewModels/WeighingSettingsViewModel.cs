using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed record MethodOption(WeighmentMethod Method, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Site weighing settings (method, tare override, manual/automatic entry), saved as a site override.</summary>
public sealed partial class WeighingSettingsViewModel : ViewModelBase
{
    private SiteContext? _site;

    public WeighingSettingsViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public event EventHandler? Saved;

    public IReadOnlyList<MethodOption> Methods { get; } =
    [
        new(WeighmentMethod.SinglePassStoredTare, "Single pass – tare from vehicle master (WSMS default)"),
        new(WeighmentMethod.TwoPass, "Two pass – first weight and second weight"),
    ];

    [ObservableProperty] private MethodOption? _method;
    [ObservableProperty] private bool _allowTareOverride;
    [ObservableProperty] private bool _manualEntryAllowed;
    [ObservableProperty] private bool _automaticCaptureAllowed;
    [ObservableProperty] private bool _requireStable;
    [ObservableProperty] private string? _lastResult;

    public void Load(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _site = site;
        var rules = site.Configuration.Weighment;
        Method = Methods.First(m => m.Method == rules.Method);
        AllowTareOverride = rules.AllowTareOverride;
        ManualEntryAllowed = rules.ManualEntryAllowed;
        AutomaticCaptureAllowed = rules.AutomaticCaptureAllowed;
        RequireStable = rules.RequireStableAutomaticReading;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        if (_site is null || Method is null)
        {
            return;
        }

        var siteId = _site.Site.Id;
        var rules = _site.Configuration.Weighment with
        {
            Method = Method.Method,
            AllowTareOverride = AllowTareOverride,
            ManualEntryAllowed = ManualEntryAllowed,
            AutomaticCaptureAllowed = AutomaticCaptureAllowed,
            RequireStableAutomaticReading = RequireStable,
        };

        if (await RunAsync<ConfigurationService>(async config =>
            {
                var profile = await config.GetProfileAsync().ConfigureAwait(true);
                var existing = profile.SiteOverrides.GetValueOrDefault(siteId) ?? new SiteOverride();
                await config.SetSiteOverrideAsync(siteId, existing with { Weighment = rules }, profile.Revision, "Weighing settings changed").ConfigureAwait(true);
            }).ConfigureAwait(true))
        {
            LastResult = "Weighing settings saved for this site.";
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }
}
