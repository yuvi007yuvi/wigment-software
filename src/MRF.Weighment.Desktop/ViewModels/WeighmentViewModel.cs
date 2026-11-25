using MRF.Weighment.ClientConfiguration;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Operator screen: open a weighment with its first weight, then complete it with the second
/// weight. Weights are entered manually in this phase; indicator capture arrives in Phase 5.
/// </summary>
public sealed partial class WeighmentViewModel : ViewModelBase
{
    private readonly ISessionContext _session;
    private WeighmentRules _rules = new();

    private readonly SlipPreviewLauncher _slips;

    public WeighmentViewModel(IServiceScopeFactory scopes, ISessionContext session, LiveWeightViewModel live, SlipPreviewLauncher slips)
        : base(scopes)
    {
        _session = session;
        _slips = slips;
        Live = live;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastCompleted))]
    private Guid? _lastCompletedId;

    [ObservableProperty] private bool _canPrint;

    public bool HasLastCompleted => LastCompletedId is not null && CanPrint;

    [RelayCommand]
    private async Task PrintLastSlipAsync()
    {
        if (LastCompletedId is { } id && await _slips.ShowAsync(id).ConfigureAwait(true) is { } error)
        {
            ErrorMessage = error;
        }
    }

    public LiveWeightViewModel Live { get; }

    public DisplayFormat Format { get; private set; } = DisplayFormat.Default;

    [ObservableProperty] private bool _automaticCaptureAllowed;

    public ObservableCollection<WeighmentDirection> Directions { get; } = [];

    public ObservableCollection<WeighmentSequence> Sequences { get; } = [WeighmentSequence.GrossFirst, WeighmentSequence.TareFirst];

    public ObservableCollection<MaterialSummary> Materials { get; } = [];

    public ObservableCollection<PartySummary> Parties { get; } = [];

    public ObservableCollection<WeighmentRow> OpenWeighments { get; } = [];

    [ObservableProperty] private WeighmentDirection _direction;
    [ObservableProperty] private WeighmentSequence _sequence;
    [ObservableProperty] private bool _canChooseSequence;
    [ObservableProperty] private string _vehicleNumber = string.Empty;
    [ObservableProperty] private MaterialSummary? _selectedMaterial;
    [ObservableProperty] private PartySummary? _selectedParty;
    [ObservableProperty] private string _driverName = string.Empty;
    [ObservableProperty] private string _driverMobile = string.Empty;
    [ObservableProperty] private string _remarks = string.Empty;
    [ObservableProperty] private string _firstWeightText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private WeighmentRow? _selectedOpen;

    [ObservableProperty] private string _secondWeightText = string.Empty;
    [ObservableProperty] private string _cancelReason = string.Empty;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _manualEntryAllowed = true;
    [ObservableProperty] private string? _lastResult;
    [ObservableProperty] private string _unitLabel = "kg";

    public bool HasSelection => SelectedOpen is not null;

    public string PartyLabel => Direction == WeighmentDirection.Inward ? "Supplier" : "Customer";

    public async Task LoadAsync(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        Format = site.Format;
        UnitLabel = Format.UnitLabel;
        _rules = site.Configuration.Weighment;
        ManualEntryAllowed = _rules.ManualEntryAllowed && _session.Permissions.Contains(Permission.EnterManualWeight);
        CanCancel = _session.Permissions.Contains(Permission.CancelTransaction);
        CanPrint = _session.Permissions.Contains(Permission.PrintSlip);
        LastCompletedId = null;

        await Live.StartAsync(site.Configuration.Hardware, Format).ConfigureAwait(true);
        AutomaticCaptureAllowed = _rules.AutomaticCaptureAllowed
            && site.Configuration.Hardware.Connection != ClientConfiguration.IndicatorConnection.None
            && _session.Permissions.Contains(Permission.CaptureAutomaticWeight);

        Directions.Clear();
        if (_rules.InwardEnabled)
        {
            Directions.Add(WeighmentDirection.Inward);
        }

        if (_rules.OutwardEnabled)
        {
            Directions.Add(WeighmentDirection.Outward);
        }

        Direction = Directions.FirstOrDefault();
        Sequence = _rules.DefaultSequence;
        CanChooseSequence = _rules.AllowSequenceOverride;

        await RunAsync<MasterDataService>(async masters =>
        {
            Replace(Materials, await masters.ListAvailableMaterialsAsync().ConfigureAwait(true));
        }).ConfigureAwait(true);
        await LoadPartiesAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    partial void OnDirectionChanged(WeighmentDirection value)
    {
        OnPropertyChanged(nameof(PartyLabel));
        _ = LoadPartiesAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var selectedId = SelectedOpen?.Item.Id;
        await RunAsync<WeighmentQueryService>(async queries =>
        {
            var open = await queries.ListOpenAsync().ConfigureAwait(true);
            Replace(OpenWeighments, open.Select(o => new WeighmentRow(o, Format)));
        }).ConfigureAwait(true);
        SelectedOpen = OpenWeighments.FirstOrDefault(o => o.Item.Id == selectedId);
    }

    [RelayCommand]
    private async Task CaptureFirstWeightAsync()
    {
        LastResult = null;
        if (!Format.TryParseWeight(FirstWeightText, out var kg, out var error))
        {
            ErrorMessage = error;
            return;
        }

        await StartWeighmentAsync(new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false)).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CaptureFirstFromIndicatorAsync()
    {
        LastResult = null;
        if (!Live.Monitor.TryGetCapturableWeight(out var kg, out var reason))
        {
            ErrorMessage = reason;
            return;
        }

        await StartWeighmentAsync(new CapturedWeight(kg, WeightCaptureMode.Automatic, WasStable: true)).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CaptureSecondFromIndicatorAsync()
    {
        LastResult = null;
        if (!Live.Monitor.TryGetCapturableWeight(out var kg, out var reason))
        {
            ErrorMessage = reason;
            return;
        }

        await CompleteWeighmentAsync(new CapturedWeight(kg, WeightCaptureMode.Automatic, WasStable: true)).ConfigureAwait(true);
    }

    private async Task StartWeighmentAsync(CapturedWeight weight)
    {
        var kg = weight.Kilograms;
        if (SelectedMaterial is null)
        {
            ErrorMessage = "Select a material.";
            return;
        }

        var command = new StartWeighmentCommand(
            Direction,
            CanChooseSequence ? Sequence : null,
            VehicleNumber,
            SelectedMaterial.Id,
            SelectedParty?.Id,
            DriverName,
            DriverMobile,
            Remarks,
            weight);

        WeighmentSummary? result = null;
        if (await RunAsync<WeighmentService>(async s => result = await s.StartAsync(command).ConfigureAwait(true)).ConfigureAwait(true))
        {
            var first = result!.Sequence == WeighmentSequence.GrossFirst ? "gross" : "tare";
            LastResult = $"Slip {result.SlipNumber}: {result.VehicleNumber} {first} weight {Format.WeightWithUnit(kg)} saved. Waiting for second weight.";
            ClearNewForm();
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task CaptureSecondWeightAsync()
    {
        LastResult = null;
        if (SelectedOpen is null)
        {
            ErrorMessage = "Select an open weighment.";
            return;
        }

        if (!Format.TryParseWeight(SecondWeightText, out var kg, out var error))
        {
            ErrorMessage = error;
            return;
        }

        await CompleteWeighmentAsync(new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false)).ConfigureAwait(true);
    }

    private async Task CompleteWeighmentAsync(CapturedWeight weight)
    {
        if (SelectedOpen is null)
        {
            ErrorMessage = "Select an open weighment.";
            return;
        }

        var open = SelectedOpen.Item;
        WeighmentSummary? result = null;
        var command = new CompleteWeighmentCommand(open.Id, open.Revision, weight);
        if (await RunAsync<WeighmentService>(async s => result = await s.CompleteAsync(command).ConfigureAwait(true)).ConfigureAwait(true))
        {
            LastResult = $"Slip {result!.SlipNumber} completed: gross {Format.WeightWithUnit(result.GrossKg)}, tare {Format.WeightWithUnit(result.TareKg)}, net {Format.WeightWithUnit(result.NetKg)}.";
            LastCompletedId = result.Id;
            SecondWeightText = string.Empty;
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task CancelSelectedAsync()
    {
        LastResult = null;
        if (SelectedOpen is null)
        {
            ErrorMessage = "Select an open weighment.";
            return;
        }

        var open = SelectedOpen.Item;
        if (await RunAsync<WeighmentService>(s => s.CancelAsync(new CancelWeighmentCommand(open.Id, open.Revision, CancelReason))).ConfigureAwait(true))
        {
            LastResult = $"Slip {open.SlipNumber} cancelled.";
            CancelReason = string.Empty;
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    private async Task LoadPartiesAsync()
    {
        var direction = Direction;
        await RunAsync<MasterDataService>(async masters =>
        {
            Replace(Parties, await masters.ListAvailablePartiesAsync(direction).ConfigureAwait(true));
        }).ConfigureAwait(true);
        // Re-select by id: reloaded items are new instances.
        SelectedParty = SelectedParty is { } previous ? Parties.FirstOrDefault(p => p.Id == previous.Id) : null;
    }

    private void ClearNewForm()
    {
        VehicleNumber = string.Empty;
        SelectedParty = null;
        DriverName = string.Empty;
        DriverMobile = string.Empty;
        Remarks = string.Empty;
        FirstWeightText = string.Empty;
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
