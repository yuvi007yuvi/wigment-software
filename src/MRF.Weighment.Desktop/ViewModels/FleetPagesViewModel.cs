using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Masters;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Groups the WSMS-style master pages and tells the shell when any of them changed.</summary>
public sealed class FleetPagesViewModel
{
    public FleetPagesViewModel(IServiceScopeFactory scopes)
    {
        Vehicles = new VehiclesPageViewModel(scopes, Raise);
        VehicleTypes = new VehicleTypesPageViewModel(scopes, Raise);
        Sources = new SourcesPageViewModel(scopes, Raise);
        Destinations = new DestinationsPageViewModel(scopes, Raise);
    }

    public event EventHandler? Changed;

    public VehiclesPageViewModel Vehicles { get; }

    public VehicleTypesPageViewModel VehicleTypes { get; }

    public SourcesPageViewModel Sources { get; }

    public DestinationsPageViewModel Destinations { get; }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    internal static decimal? ParseKg(string? text, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var kg) && kg >= 0)
        {
            return kg;
        }

        error = $"'{text}' is not a valid weight in kg.";
        return null;
    }

    internal static string Kg(decimal? kg) => kg is null ? string.Empty : kg.Value.ToString("0.###", CultureInfo.CurrentCulture);
}

public sealed partial class VehiclesPageViewModel : ViewModelBase
{
    private readonly Action _changed;

    public VehiclesPageViewModel(IServiceScopeFactory scopes, Action changed)
        : base(scopes)
    {
        _changed = changed;
    }

    public ObservableCollection<VehicleSummary> Items { get; } = [];

    public ObservableCollection<VehicleTypeSummary> Types { get; } = [];
    public ObservableCollection<MaterialSummary> Materials { get; } = [];
    [ObservableProperty] private MaterialSummary? _defaultMaterial;

    [ObservableProperty] private VehicleSummary? _selected;
    [ObservableProperty] private string _number = string.Empty;
    [ObservableProperty] private VehicleTypeSummary? _type;
    [ObservableProperty] private string _driverName = string.Empty;
    [ObservableProperty] private string _driverMobile = string.Empty;
    [ObservableProperty] private string _owner = string.Empty;
    [ObservableProperty] private string _tareKg = string.Empty;
    [ObservableProperty] private string? _lastResult;

    public bool IsEditing => Selected is not null;

    public async Task LoadAsync()
    {
        await RunAsync<FleetService>(async f =>
        {
            Replace(Types, await f.ListVehicleTypesAsync(activeOnly: true).ConfigureAwait(true));
            Replace(Items, await f.ListVehiclesAsync(availableHereOnly: false).ConfigureAwait(true));
        }).ConfigureAwait(true);
        await RunAsync<MasterDataService>(async m => Replace(Materials, await m.ListAvailableMaterialsAsync().ConfigureAwait(true))).ConfigureAwait(true);
    }

    partial void OnSelectedChanged(VehicleSummary? value)
    {
        Number = value?.Number ?? string.Empty;
        Type = value is null ? null : Types.FirstOrDefault(t => t.Id == value.VehicleTypeId);
        DefaultMaterial = value?.DefaultMaterialId is { } mid ? Materials.FirstOrDefault(m => m.Id == mid) : null;
        DriverName = value?.DriverName ?? string.Empty;
        DriverMobile = value?.DriverMobile ?? string.Empty;
        Owner = value?.Owner ?? string.Empty;
        TareKg = FleetPagesViewModel.Kg(value?.StoredTareKg);
        OnPropertyChanged(nameof(IsEditing));
    }

    [RelayCommand]
    private void New() => Selected = null;

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        if (Type is null)
        {
            ErrorMessage = "Select a vehicle type.";
            return;
        }

        var tare = FleetPagesViewModel.ParseKg(TareKg, out var error);
        if (error is not null)
        {
            ErrorMessage = error;
            return;
        }

        var input = new VehicleInput(Number, Type.Id, DriverName, DriverMobile, Owner, tare, DefaultMaterial?.Id);
        var selected = Selected;
        VehicleSummary? saved = null;
        if (await RunAsync<FleetService>(async f => saved = await f.SaveVehicleAsync(selected?.Id, selected?.Revision ?? 0, input).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            Selected = Items.FirstOrDefault(v => v.Id == saved!.Id);
            LastResult = $"Vehicle {saved!.Number} saved.";
            _changed();
        }
    }

    [RelayCommand]
    private async Task ToggleActiveAsync()
    {
        if (Selected is not { } v)
        {
            ErrorMessage = "Select a vehicle.";
            return;
        }

        if (await RunAsync<FleetService>(f => f.SetVehicleActiveAsync(v.Id, v.Revision, !v.IsActive)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            LastResult = $"Vehicle {v.Number} {(v.IsActive ? "deactivated" : "activated")}.";
            _changed();
        }
    }

    internal static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}

public sealed partial class VehicleTypesPageViewModel : ViewModelBase
{
    private readonly Action _changed;

    public VehicleTypesPageViewModel(IServiceScopeFactory scopes, Action changed)
        : base(scopes)
    {
        _changed = changed;
    }

    public ObservableCollection<VehicleTypeSummary> Items { get; } = [];

    [ObservableProperty] private VehicleTypeSummary? _selected;
    [ObservableProperty] private string _code = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _defaultTareKg = string.Empty;
    [ObservableProperty] private string? _lastResult;

    public async Task LoadAsync() =>
        await RunAsync<FleetService>(async f => VehiclesPageViewModel.Replace(Items, await f.ListVehicleTypesAsync(activeOnly: false).ConfigureAwait(true))).ConfigureAwait(true);

    partial void OnSelectedChanged(VehicleTypeSummary? value)
    {
        Code = value?.Code ?? string.Empty;
        Name = value?.Name ?? string.Empty;
        DefaultTareKg = FleetPagesViewModel.Kg(value?.DefaultTareKg);
    }

    [RelayCommand]
    private void New() => Selected = null;

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        var tare = FleetPagesViewModel.ParseKg(DefaultTareKg, out var error);
        if (error is not null)
        {
            ErrorMessage = error;
            return;
        }

        var selected = Selected;
        VehicleTypeSummary? saved = null;
        if (await RunAsync<FleetService>(async f => saved = await f.SaveVehicleTypeAsync(selected?.Id, selected?.Revision ?? 0, Code, Name, tare).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            Selected = Items.FirstOrDefault(t => t.Id == saved!.Id);
            LastResult = $"Vehicle type {saved!.Name} saved.";
            _changed();
        }
    }
}

public sealed partial class SourcesPageViewModel : ViewModelBase
{
    private readonly Action _changed;

    public SourcesPageViewModel(IServiceScopeFactory scopes, Action changed)
        : base(scopes)
    {
        _changed = changed;
    }

    public ObservableCollection<SourceSummary> Items { get; } = [];

    [ObservableProperty] private SourceSummary? _selected;
    [ObservableProperty] private string _code = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _location = string.Empty;
    [ObservableProperty] private string? _lastResult;

    public async Task LoadAsync() =>
        await RunAsync<FleetService>(async f => VehiclesPageViewModel.Replace(Items, await f.ListSourcesAsync(availableHereOnly: false).ConfigureAwait(true))).ConfigureAwait(true);

    partial void OnSelectedChanged(SourceSummary? value)
    {
        Code = value?.Code ?? string.Empty;
        Name = value?.Name ?? string.Empty;
        Location = value?.Location ?? string.Empty;
    }

    [RelayCommand]
    private void New() => Selected = null;

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        var selected = Selected;
        SourceSummary? saved = null;
        if (await RunAsync<FleetService>(async f => saved = await f.SaveSourceAsync(selected?.Id, selected?.Revision ?? 0, Code, Name, Location).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            Selected = Items.FirstOrDefault(s => s.Id == saved!.Id);
            LastResult = $"Source {saved!.Name} saved.";
            _changed();
        }
    }
}

public sealed partial class DestinationsPageViewModel : ViewModelBase
{
    private readonly Action _changed;

    public DestinationsPageViewModel(IServiceScopeFactory scopes, Action changed)
        : base(scopes)
    {
        _changed = changed;
    }

    public ObservableCollection<DestinationSummary> Items { get; } = [];

    [ObservableProperty] private DestinationSummary? _selected;
    [ObservableProperty] private string _code = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _location = string.Empty;
    [ObservableProperty] private bool _isDefault;
    [ObservableProperty] private string? _lastResult;

    public async Task LoadAsync() =>
        await RunAsync<FleetService>(async f => VehiclesPageViewModel.Replace(Items, await f.ListDestinationsAsync(availableHereOnly: false).ConfigureAwait(true))).ConfigureAwait(true);

    partial void OnSelectedChanged(DestinationSummary? value)
    {
        Code = value?.Code ?? string.Empty;
        Name = value?.Name ?? string.Empty;
        Location = value?.Location ?? string.Empty;
        IsDefault = value?.IsDefault ?? false;
    }

    [RelayCommand]
    private void New() => Selected = null;

    [RelayCommand]
    private async Task SaveAsync()
    {
        LastResult = null;
        var selected = Selected;
        DestinationSummary? saved = null;
        if (await RunAsync<FleetService>(async f => saved = await f.SaveDestinationAsync(selected?.Id, selected?.Revision ?? 0, Code, Name, Location, IsDefault).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await LoadAsync().ConfigureAwait(true);
            Selected = Items.FirstOrDefault(d => d.Id == saved!.Id);
            LastResult = $"Destination {saved!.Name} saved.";
            _changed();
        }
    }
}
