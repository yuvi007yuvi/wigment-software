using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed record MethodOption(WeighmentMethod Method, string Label)
{
    public override string ToString() => Label;
}

public sealed record LayoutOption(WeighmentScreenLayout Layout, string Label)
{
    public override string ToString() => Label;
}

public sealed record SlipFormatOption(SlipLayout Layout, string Label)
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

    public IReadOnlyList<LayoutOption> Layouts { get; } =
    [
        new(WeighmentScreenLayout.Simple, "WSMS screen – single pass: Generate Slip; two pass: Step 1 Gross + Pending Tare Vehicles"),
        new(WeighmentScreenLayout.Standard, "Full screen – direction, sequence, supplier/customer, remarks"),
    ];

    public IReadOnlyList<SlipFormatOption> SlipFormats { get; } =
    [
        new(SlipLayout.A4, "Standard A4"),
        new(SlipLayout.Aligarh, "Aligarh – compact two-column slip"),
        new(SlipLayout.Thermal80mm, "Thermal 80mm"),
        new(SlipLayout.Thermal58mm, "Thermal 58mm"),
    ];

    [ObservableProperty] private MethodOption? _method;
    [ObservableProperty] private LayoutOption? _layout;
    [ObservableProperty] private SlipFormatOption? _slipFormat;
    [ObservableProperty] private string _sourceLabel = string.Empty;
    [ObservableProperty] private string _sourceMenuLabel = string.Empty;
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
        Layout = Layouts.First(l => l.Layout == rules.ScreenLayout);
        SlipFormat = SlipFormats.FirstOrDefault(s => s.Layout == site.Configuration.Slip.Layout) ?? SlipFormats[0];
        SourceLabel = rules.SourceLabel ?? string.Empty;
        SourceMenuLabel = rules.SourceMenuLabel ?? string.Empty;
        AllowTareOverride = rules.AllowTareOverride;
        ManualEntryAllowed = rules.ManualEntryAllowed;
        AutomaticCaptureAllowed = rules.AutomaticCaptureAllowed;
        RequireStable = rules.RequireStableAutomaticReading;
    }

    /// <summary>Fills the form with the WSMS look and names (two-step screen, "Customer Name", "Customer Master"). Press Save to apply.</summary>
    [RelayCommand]
    private void UseWsmsLook()
    {
        Layout = Layouts.First(l => l.Layout == WeighmentScreenLayout.Simple);
        Method = Methods.First(m => m.Method == WeighmentMethod.TwoPass);
        SourceLabel = "Customer Name";
        SourceMenuLabel = "Customer Master";
        LastResult = "WSMS look selected. Press Save settings to apply it.";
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
            ScreenLayout = Layout?.Layout ?? WeighmentScreenLayout.Standard,
            SourceLabel = string.IsNullOrWhiteSpace(SourceLabel) ? null : SourceLabel.Trim(),
            SourceMenuLabel = string.IsNullOrWhiteSpace(SourceMenuLabel) ? null : SourceMenuLabel.Trim(),
            AllowTareOverride = AllowTareOverride,
            ManualEntryAllowed = ManualEntryAllowed,
            AutomaticCaptureAllowed = AutomaticCaptureAllowed,
            RequireStableAutomaticReading = RequireStable,
        };

        if (await RunAsync<ConfigurationService>(async config =>
            {
                var profile = await config.GetProfileAsync().ConfigureAwait(true);
                var existing = profile.SiteOverrides.GetValueOrDefault(siteId) ?? new SiteOverride();
                var slip = (existing.Slip ?? _site.Configuration.Slip) with
                {
                    Layout = SlipFormat?.Layout ?? SlipLayout.A4,
                };
                await config.SetSiteOverrideAsync(siteId, existing with { Weighment = rules, Slip = slip }, profile.Revision, "Weighing settings changed").ConfigureAwait(true);
            }).ConfigureAwait(true))
        {
            LastResult = "Weighing settings saved for this site.";
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Deletes every slip of this site and restarts numbering at plain 1. Asks first; cannot be undone.</summary>
    [RelayCommand]
    private async Task DeleteAllSlipsAsync()
    {
        LastResult = null;
        if (_site is null)
        {
            return;
        }

        if (MessageBox.Show(
                "Delete ALL slips (every weighment and print record) of this site and start the slip number again from 1?\n\nThis cannot be undone. Slip numbers will be plain numbers (1, 2, 3 …) with no prefix.",
                "Delete all slips",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        var siteId = _site.Site.Id;
        var removed = 0;
        if (await RunAsync<SlipResetService>(async s => removed = await s.DeleteAllAndRestartAsync(siteId).ConfigureAwait(true)).ConfigureAwait(true))
        {
            LastResult = $"Deleted {removed} slip(s). The next slip number is 1.";
            Saved?.Invoke(this, EventArgs.Empty);
        }
    }
}
