using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Domain.Masters;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Materials and suppliers/customers administration. Records are available at all sites from
/// this screen; per-site restriction is supported by the service and gets UI with site admin.
/// </summary>
public sealed partial class MastersViewModel : ViewModelBase
{
    public MastersViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public event EventHandler? MastersChanged;

    public ObservableCollection<MaterialSummary> Materials { get; } = [];

    public ObservableCollection<PartySummary> Parties { get; } = [];

    // Material form
    [ObservableProperty] private MaterialSummary? _selectedMaterial;
    [ObservableProperty] private string _materialCode = string.Empty;
    [ObservableProperty] private string _materialName = string.Empty;
    [ObservableProperty] private string _materialCategory = string.Empty;

    // Party form
    [ObservableProperty] private PartySummary? _selectedParty;
    [ObservableProperty] private string _partyCode = string.Empty;
    [ObservableProperty] private string _partyName = string.Empty;
    [ObservableProperty] private bool _partyIsSupplier = true;
    [ObservableProperty] private bool _partyIsCustomer;
    [ObservableProperty] private string _partyPhone = string.Empty;
    [ObservableProperty] private string _partyAddress = string.Empty;
    [ObservableProperty] private string _partyTaxId = string.Empty;

    [ObservableProperty] private string? _lastResult;

    public async Task LoadAsync()
    {
        await RunAsync<MasterDataService>(async masters =>
        {
            Replace(Materials, await masters.ListMaterialsAsync().ConfigureAwait(true));
            Replace(Parties, await masters.ListPartiesAsync().ConfigureAwait(true));
        }).ConfigureAwait(true);
    }

    partial void OnSelectedMaterialChanged(MaterialSummary? value)
    {
        MaterialCode = value?.Code ?? string.Empty;
        MaterialName = value?.Name ?? string.Empty;
        MaterialCategory = value?.Category ?? string.Empty;
    }

    partial void OnSelectedPartyChanged(PartySummary? value)
    {
        PartyCode = value?.Code ?? string.Empty;
        PartyName = value?.Name ?? string.Empty;
        PartyIsSupplier = value is null || value.Roles.HasFlag(PartyRoles.Supplier);
        PartyIsCustomer = value?.Roles.HasFlag(PartyRoles.Customer) ?? false;
        PartyPhone = value?.Phone ?? string.Empty;
        PartyAddress = value?.Address ?? string.Empty;
        PartyTaxId = value?.TaxId ?? string.Empty;
    }

    [RelayCommand]
    private void NewMaterial() => SelectedMaterial = null;

    [RelayCommand]
    private async Task SaveMaterialAsync()
    {
        var input = new MaterialInput(MaterialCode, MaterialName, MaterialCategory, SelectedMaterial?.SiteIds ?? []);
        var selected = SelectedMaterial;
        MaterialSummary? saved = null;
        if (await RunAsync<MasterDataService>(async m => saved = selected is null
                ? await m.CreateMaterialAsync(input).ConfigureAwait(true)
                : await m.UpdateMaterialAsync(selected.Id, selected.Revision, input).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await AfterChangeAsync($"Material {saved!.Code} saved.").ConfigureAwait(true);
            SelectedMaterial = Materials.FirstOrDefault(x => x.Id == saved.Id);
        }
    }

    [RelayCommand]
    private async Task ToggleMaterialActiveAsync()
    {
        if (SelectedMaterial is not { } selected)
        {
            ErrorMessage = "Select a material.";
            return;
        }

        if (await RunAsync<MasterDataService>(m => m.SetMaterialActiveAsync(selected.Id, selected.Revision, !selected.IsActive)).ConfigureAwait(true))
        {
            await AfterChangeAsync($"Material {selected.Code} {(selected.IsActive ? "deactivated" : "activated")}.").ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void NewParty() => SelectedParty = null;

    [RelayCommand]
    private async Task SavePartyAsync()
    {
        var roles = (PartyIsSupplier ? PartyRoles.Supplier : PartyRoles.None) | (PartyIsCustomer ? PartyRoles.Customer : PartyRoles.None);
        var input = new PartyInput(PartyCode, PartyName, roles, PartyPhone, PartyAddress, PartyTaxId, SelectedParty?.SiteIds ?? []);
        var selected = SelectedParty;
        PartySummary? saved = null;
        if (await RunAsync<MasterDataService>(async m => saved = selected is null
                ? await m.CreatePartyAsync(input).ConfigureAwait(true)
                : await m.UpdatePartyAsync(selected.Id, selected.Revision, input).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await AfterChangeAsync($"{saved!.Code} saved.").ConfigureAwait(true);
            SelectedParty = Parties.FirstOrDefault(x => x.Id == saved.Id);
        }
    }

    [RelayCommand]
    private async Task TogglePartyActiveAsync()
    {
        if (SelectedParty is not { } selected)
        {
            ErrorMessage = "Select a supplier/customer.";
            return;
        }

        if (await RunAsync<MasterDataService>(m => m.SetPartyActiveAsync(selected.Id, selected.Revision, !selected.IsActive)).ConfigureAwait(true))
        {
            await AfterChangeAsync($"{selected.Code} {(selected.IsActive ? "deactivated" : "activated")}.").ConfigureAwait(true);
        }
    }

    private async Task AfterChangeAsync(string message)
    {
        await LoadAsync().ConfigureAwait(true);
        LastResult = message;
        MastersChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
