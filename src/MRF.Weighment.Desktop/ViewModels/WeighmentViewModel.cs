using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Desktop.Services;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Weighment screen in the WeighT360Pro layout. The site's configured method decides the flow:
/// <list type="bullet">
/// <item>Single pass: pick a vehicle (its stored tare fills in), live gross, Save &amp; Print.</item>
/// <item>Two pass: capture the first weight, then complete from the open list with the second.</item>
/// </list>
/// Automatic weights are always taken from the indicator monitor, never from the display text.
/// </summary>
public sealed partial class WeighmentViewModel : ViewModelBase
{
    private readonly ISessionContext _session;
    private readonly SlipPreviewLauncher _slips;
    private WeighmentRules _rules = new();
    private List<VehicleSummary> _allVehicles = [];

    public WeighmentViewModel(IServiceScopeFactory scopes, ISessionContext session, LiveWeightViewModel live, SlipPreviewLauncher slips)
        : base(scopes)
    {
        _session = session;
        _slips = slips;
        Live = live;
        Live.Updated += (_, _) => RecalculateSummary();
        OpenWeighments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoPending));
        Localizer.Instance.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(MethodLabel));
            OnPropertyChanged(nameof(PartyLabel));
            OnPropertyChanged(nameof(SourceLabel));
            OnPropertyChanged(nameof(Step1Label));
        };
    }

    public LiveWeightViewModel Live { get; }

    public DisplayFormat Format { get; private set; } = DisplayFormat.Default;

    public ObservableCollection<WeighmentDirection> Directions { get; } = [];

    public ObservableCollection<WeighmentSequence> Sequences { get; } = [WeighmentSequence.GrossFirst, WeighmentSequence.TareFirst];

    /// <summary>First entry is the "All types" filter (empty id).</summary>
    public ObservableCollection<VehicleTypeSummary> VehicleTypes { get; } = [];

    private static readonly VehicleTypeSummary AllTypes = new(Guid.Empty, string.Empty, "All types", null, true, 0);

    public ObservableCollection<VehicleSummary> Vehicles { get; } = [];

    public ObservableCollection<MaterialSummary> Materials { get; } = [];

    public ObservableCollection<PartySummary> Parties { get; } = [];

    public ObservableCollection<SourceSummary> Sources { get; } = [];

    public ObservableCollection<DestinationSummary> Destinations { get; } = [];

    public ObservableCollection<WeighmentRow> OpenWeighments { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTwoPass), nameof(MethodLabel), nameof(IsStandardSingle), nameof(IsStandardTwo), nameof(IsSimpleSingle), nameof(IsSimpleTwo), nameof(ShowManualGross), nameof(ShowManualFirst), nameof(ShowTypeThenVehicle))]
    private bool _isSinglePass;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStandard), nameof(IsStandardSingle), nameof(IsStandardTwo), nameof(IsSimpleSingle), nameof(IsSimpleTwo), nameof(ShowManualGross), nameof(ShowManualFirst), nameof(ShowTypeThenVehicle))]
    private bool _isSimple;

    public bool IsTwoPass => !IsSinglePass;

    public bool IsStandard => !IsSimple;

    public bool IsStandardSingle => IsStandard && IsSinglePass;

    public bool IsStandardTwo => IsStandard && IsTwoPass;

    /// <summary>WSMS one-step layout (e.g. Nature Green): Generate Slip.</summary>
    public bool IsSimpleSingle => IsSimple && IsSinglePass;

    /// <summary>WSMS two-step layout (e.g. Aligarh): Step 1 Gross, Pending Tare Vehicles, Final Slip.</summary>
    public bool IsSimpleTwo => IsSimple && IsTwoPass;

    /// <summary>Vehicle type filter before the vehicle; the two-step layout shows vehicle first, type auto-filled.</summary>
    public bool ShowTypeThenVehicle => !IsSimpleTwo;

    public bool ShowManualGross => IsSinglePass || IsSimple;

    public bool ShowManualFirst => IsStandardTwo;

    /// <summary>Configured name of the source field ("Ward and Work", "Customer Name", ...).</summary>
    public string SourceLabel => (string.IsNullOrWhiteSpace(_rules.SourceLabel) ? Localizer.Instance["Source"] : _rules.SourceLabel).ToUpper(CultureInfo.CurrentCulture);

    public string Step1Label => _rules.DefaultSequence == WeighmentSequence.GrossFirst ? Localizer.Instance["Step1Gross"] : Localizer.Instance["Step1Tare"];

    /// <summary>Two-step layout: the second weight (tare, typed or captured from the indicator).</summary>
    [ObservableProperty] private string _tareText = string.Empty;

    private decimal? _capturedTareKg;

    public string MethodLabel => Localizer.Instance[IsSinglePass ? "MethodSingle" : "MethodTwo"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PartyLabel))]
    private WeighmentDirection _direction;

    [ObservableProperty] private WeighmentSequence _sequence;
    [ObservableProperty] private bool _canChooseSequence;
    [ObservableProperty] private VehicleTypeSummary? _vehicleTypeFilter;
    [ObservableProperty] private VehicleSummary? _selectedVehicle;
    [ObservableProperty] private string _vehicleSearchText = string.Empty;

    partial void OnVehicleSearchTextChanged(string value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (SelectedVehicle is not null && (string.Equals(trimmed, SelectedVehicle.Number, StringComparison.OrdinalIgnoreCase) || string.Equals(trimmed, SelectedVehicle.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var matches = string.IsNullOrEmpty(trimmed)
            ? _allVehicles
            : _allVehicles.Where(v => v.Number.Contains(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();

        Vehicles.Clear();
        foreach (var v in matches)
        {
            Vehicles.Add(v);
        }
    }
    [ObservableProperty] private string _vehicleNumber = string.Empty;
    [ObservableProperty] private MaterialSummary? _selectedMaterial;
    [ObservableProperty] private PartySummary? _selectedParty;
    [ObservableProperty] private SourceSummary? _selectedSource;
    [ObservableProperty] private DestinationSummary? _selectedDestination;
    [ObservableProperty] private string _driverName = string.Empty;
    [ObservableProperty] private string _driverMobile = string.Empty;
    [ObservableProperty] private string _remarks = string.Empty;

    [ObservableProperty] private bool _manualEntryAllowed = true;

    private SiteContext? _siteContext;

    /// <summary>Raised after the shortcut changed the site's manual-entry rule, so other screens reload it.</summary>
    public event EventHandler? RulesChanged;

    /// <summary>Set by the shortcut so the screen stays in manual mode after it reloads the saved rule.</summary>
    private bool _manualRequested;

    /// <summary>
    /// Shortcut (Ctrl+Shift+M) that really turns manual weight entry on or off for this site. The site rule is
    /// what the weighing service enforces, so the rule itself is saved. Any user who may enter manual weights can use it.
    /// </summary>
    [RelayCommand]
    private async Task ToggleManualEntryAsync()
    {
        if (_siteContext is not { } site)
        {
            return;
        }

        // Pressing it while typing weights returns to the indicator; otherwise it switches to typing weights.
        var enable = !ManualMode;
        _manualRequested = enable;
        if (_rules.ManualEntryAllowed == enable)
        {
            // The site rule already matches: only the screen mode changes.
            ManualMode = enable && ManualEntryAllowed;
            return;
        }

        var siteId = site.Site.Id;
        var rules = _rules with { ManualEntryAllowed = enable };
        if (!await RunAsync<Application.Configuration.ConfigurationService>(async config =>
            {
                await config.SetSiteManualEntryAsync(siteId, enable).ConfigureAwait(true);
            }).ConfigureAwait(true))
        {
            _manualRequested = !enable;
            return;
        }

        _rules = rules;
        ManualEntryAllowed = enable && _session.Permissions.Contains(Permission.EnterManualWeight);
        ManualMode = ManualEntryAllowed;
        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    [ObservableProperty] private bool _automaticCaptureAllowed;
    [ObservableProperty] private bool _canOverrideTare;

    /// <summary>WSMS "Manual" tick box: type the gross (and tare) instead of reading the indicator.</summary>
    [ObservableProperty] private bool _manualMode;

    [ObservableProperty] private string _manualGrossText = string.Empty;
    [ObservableProperty] private string _tareOverrideText = string.Empty;
    [ObservableProperty] private string _firstWeightText = string.Empty;

    // Vehicle info / weight summary cards
    [ObservableProperty] private string _infoNumber = "-";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoTypeText))]
    private string _infoType = "-";

    /// <summary>The read-only vehicle type box: the type of the chosen vehicle, or a hint until one is chosen.</summary>
    public string AutoTypeText => SelectedVehicle is null || InfoType == "-" ? Localizer.Instance["AutoFilledFromVehicle"] : InfoType;
    [ObservableProperty] private string _infoDriver = "-";
    [ObservableProperty] private string _infoTare = "-";
    [ObservableProperty] private string _summaryGross = "0";
    [ObservableProperty] private string _summaryTare = "0";
    [ObservableProperty] private string _summaryNet = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private WeighmentRow? _selectedOpen;

    [ObservableProperty] private string _secondWeightText = string.Empty;
    [ObservableProperty] private string _cancelReason = string.Empty;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _canPrint;
    [ObservableProperty] private string? _lastResult;
    [ObservableProperty] private string _unitLabel = "kg";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastCompleted))]
    private Guid? _lastCompletedId;

    public bool HasSelection => SelectedOpen is not null;

    public bool HasNoPending => OpenWeighments.Count == 0;

    public bool HasLastCompleted => LastCompletedId is not null && CanPrint;

    public string PartyLabel => Localizer.Instance[Direction == WeighmentDirection.Inward ? "Supplier" : "Customer"].ToUpper(CultureInfo.CurrentCulture);

    public async Task LoadAsync(SiteContext site)
    {
        ArgumentNullException.ThrowIfNull(site);
        _siteContext = site;
        Format = site.Format;
        UnitLabel = Format.UnitLabel;
        _rules = site.Configuration.Weighment;
        IsSinglePass = _rules.Method == WeighmentMethod.SinglePassStoredTare;
        IsSimple = _rules.ScreenLayout == WeighmentScreenLayout.Simple;
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(Step1Label));

        var p = _session.Permissions;
        ManualEntryAllowed = _rules.ManualEntryAllowed && p.Contains(Permission.EnterManualWeight);
        // The tare override box is only offered on the Simple layout; the Standard (normal) layout never shows it.
        CanOverrideTare = IsSinglePass && IsSimple && _rules.AllowTareOverride && p.Contains(Permission.EnterManualWeight);
        CanCancel = p.Contains(Permission.CancelTransaction);
        CanPrint = p.Contains(Permission.PrintSlip);
        LastCompletedId = null;

        await Live.StartAsync(site.Configuration.Hardware, Format).ConfigureAwait(true);
        AutomaticCaptureAllowed = _rules.AutomaticCaptureAllowed
            && site.Configuration.Hardware.Connection != IndicatorConnection.None
            && p.Contains(Permission.CaptureAutomaticWeight);
        ManualMode = ManualEntryAllowed && (!AutomaticCaptureAllowed || _manualRequested);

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
        CanChooseSequence = IsStandardTwo && _rules.AllowSequenceOverride;

        await RunAsync<FleetService>(async fleet =>
        {
            VehicleTypes.Clear();
            VehicleTypes.Add(AllTypes);
            foreach (var t in await fleet.ListVehicleTypesAsync(activeOnly: true).ConfigureAwait(true))
            {
                VehicleTypes.Add(t);
            }

            _allVehicles = (await fleet.ListVehiclesAsync(availableHereOnly: true).ConfigureAwait(true)).Where(v => v.IsActive).ToList();
            Replace(Sources, await fleet.ListSourcesAsync(availableHereOnly: true).ConfigureAwait(true));
            Replace(Destinations, await fleet.ListDestinationsAsync(availableHereOnly: true).ConfigureAwait(true));
        }).ConfigureAwait(true);
        VehicleTypeFilter = AllTypes;
        ApplyVehicleFilter();

        await RunAsync<MasterDataService>(async masters => Replace(Materials, await masters.ListAvailableMaterialsAsync().ConfigureAwait(true))).ConfigureAwait(true);
        await LoadPartiesAsync().ConfigureAwait(true);
        ResetForm();
        await RefreshAsync().ConfigureAwait(true);
    }

    partial void OnDirectionChanged(WeighmentDirection value) => _ = LoadPartiesAsync();

    partial void OnVehicleTypeFilterChanged(VehicleTypeSummary? value) => ApplyVehicleFilter();

    partial void OnSelectedVehicleChanged(VehicleSummary? value)
    {
        if (value is not null)
        {
            VehicleNumber = value.Number;

            // Auto-fill the vehicle type from the vehicle master.
            if (VehicleTypeFilter?.Id != value.VehicleTypeId
                && VehicleTypes.FirstOrDefault(t => t.Id == value.VehicleTypeId) is { } type)
            {
                VehicleTypeFilter = type;
                SelectedVehicle = Vehicles.FirstOrDefault(v => v.Id == value.Id) ?? value;
            }

            if (!string.IsNullOrWhiteSpace(value.DriverName))
            {
                DriverName = value.DriverName;
            }

            if (value.DefaultMaterialId is { } matId
                && Materials.FirstOrDefault(m => m.Id == matId) is { } mappedMaterial)
            {
                SelectedMaterial = mappedMaterial;
            }
            else if (SelectedMaterial is null
                && Materials.FirstOrDefault(m => string.Equals(m.Name, "SOLID WASTE", StringComparison.OrdinalIgnoreCase)) is { } solidWaste)
            {
                SelectedMaterial = solidWaste;
            }

            DriverMobile = value.DriverMobile ?? DriverMobile;
        }

        RecalculateSummary();
    }

    partial void OnManualModeChanged(bool value) => RecalculateSummary();

    partial void OnManualGrossTextChanged(string value) => RecalculateSummary();

    partial void OnTareOverrideTextChanged(string value) => RecalculateSummary();

    partial void OnTareTextChanged(string value) => RecalculateSummary();

    partial void OnSelectedOpenChanged(WeighmentRow? value)
    {
        if (!IsSimpleTwo)
        {
            return;
        }

        // Pending vehicle picked: show its details; the tare is captured fresh.
        TareText = string.Empty;
        _capturedTareKg = null;
        if (value is not null)
        {
            SelectedVehicle = _allVehicles.FirstOrDefault(v => v.Number == value.Vehicle);
            VehicleNumber = value.Vehicle;
            DriverName = value.Driver;
            if (!string.IsNullOrWhiteSpace(value.Material))
            {
                SelectedMaterial = Materials.FirstOrDefault(m => string.Equals(m.Name, value.Material, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(value.Party))
            {
                SelectedSource = Sources.FirstOrDefault(s => string.Equals(s.Name, value.Party, StringComparison.OrdinalIgnoreCase));
            }
        }

        RecalculateSummary();
    }

    // ---------------- WSMS two-step layout ----------------

    /// <summary>"Step 1: Gross": hold the loaded vehicle in the Pending Tare Vehicles list.</summary>
    [RelayCommand]
    private async Task SaveStep1Async()
    {
        LastResult = null;
        if (SelectedVehicle is null)
        {
            ErrorMessage = "Select a vehicle.";
            return;
        }

        if (TryGetGross(out var weight))
        {
            await StartTwoPassAsync(weight).ConfigureAwait(true);
        }
    }

    /// <summary>"Capture Tare": copy the stable indicator weight into the tare box.</summary>
    [RelayCommand]
    private void CaptureTare()
    {
        ErrorMessage = null;
        if (!Live.Monitor.TryGetCapturableWeight(out var kg, out var reason))
        {
            ErrorMessage = reason;
            return;
        }

        _capturedTareKg = kg;
        TareText = Format.Weight(kg);
    }

    /// <summary>"Final Slip (Step 2)": complete the selected pending vehicle with the tare and print.</summary>
    [RelayCommand]
    private async Task FinalSlipAsync()
    {
        LastResult = null;
        if (SelectedOpen is null)
        {
            ErrorMessage = "Select a vehicle from Pending Tare Vehicles.";
            return;
        }

        CapturedWeight weight;
        if (string.IsNullOrWhiteSpace(TareText))
        {
            if (!Live.Monitor.TryGetCapturableWeight(out var live, out var reason))
            {
                ErrorMessage = reason;
                return;
            }

            weight = new CapturedWeight(live, WeightCaptureMode.Automatic, WasStable: true);
        }
        else if (!Format.TryParseWeight(TareText, out var kg, out var error))
        {
            ErrorMessage = "Tare: " + error;
            return;
        }
        else
        {
            // An unchanged captured value is an indicator reading; anything typed is manual.
            weight = _capturedTareKg == kg
                ? new CapturedWeight(kg, WeightCaptureMode.Automatic, WasStable: true)
                : new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false);
        }

        await CompleteTwoPassAsync(weight).ConfigureAwait(true);
    }

    // ---------------- Single pass ----------------

    [RelayCommand]
    private async Task SaveSinglePassAsync()
    {
        LastResult = null;
        if (SelectedVehicle is null)
        {
            ErrorMessage = "Select a vehicle.";
            return;
        }

        if (SelectedMaterial is null)
        {
            ErrorMessage = "Select a material.";
            return;
        }

        if (!TryGetGross(out var gross))
        {
            return;
        }

        decimal? tareOverride = null;
        if (!string.IsNullOrWhiteSpace(TareOverrideText))
        {
            if (!Format.TryParseWeight(TareOverrideText, out var t, out var error))
            {
                ErrorMessage = "Tare: " + error;
                return;
            }

            tareOverride = t;
        }

        var command = new SinglePassCommand(Direction, SelectedVehicle.Id, SelectedMaterial.Id, SelectedParty?.Id, NullIfBlank(DriverName), NullIfBlank(DriverMobile), NullIfBlank(Remarks), gross, tareOverride)
        {
            SourceId = SelectedSource?.Id,
            DestinationId = SelectedDestination?.Id,
        };

        WeighmentSummary? result = null;
        if (await RunAsync<WeighmentService>(async s => result = await s.RecordSinglePassAsync(command).ConfigureAwait(true)).ConfigureAwait(true))
        {
            await AfterCompletedAsync(result!).ConfigureAwait(true);
        }
    }

    // ---------------- Two pass ----------------

    [RelayCommand]
    private async Task CaptureFirstWeightAsync()
    {
        LastResult = null;
        if (!Format.TryParseWeight(FirstWeightText, out var kg, out var error))
        {
            ErrorMessage = error;
            return;
        }

        await StartTwoPassAsync(new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false)).ConfigureAwait(true);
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

        await StartTwoPassAsync(new CapturedWeight(kg, WeightCaptureMode.Automatic, WasStable: true)).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CaptureSecondWeightAsync()
    {
        LastResult = null;
        if (!Format.TryParseWeight(SecondWeightText, out var kg, out var error))
        {
            ErrorMessage = error;
            return;
        }

        await CompleteTwoPassAsync(new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false)).ConfigureAwait(true);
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

        await CompleteTwoPassAsync(new CapturedWeight(kg, WeightCaptureMode.Automatic, WasStable: true)).ConfigureAwait(true);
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

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsSinglePass)
        {
            OpenWeighments.Clear();
            return;
        }

        var selectedId = SelectedOpen?.Item.Id;
        await RunAsync<WeighmentQueryService>(async queries =>
            Replace(OpenWeighments, (await queries.ListOpenAsync().ConfigureAwait(true)).Select(o => new WeighmentRow(o, Format)))).ConfigureAwait(true);
        SelectedOpen = OpenWeighments.FirstOrDefault(o => o.Item.Id == selectedId);
    }

    [RelayCommand]
    private async Task PrintLastSlipAsync()
    {
        if (LastCompletedId is { } id)
        {
            if (await _slips.ShowAsync(id).ConfigureAwait(true) is { } error)
            {
                ErrorMessage = error;
            }
            else
            {
                LastResult = _slips.LastSentMessage;
            }
        }
    }

    [RelayCommand]
    private void ClearForm() => ResetForm();

    private async Task StartTwoPassAsync(CapturedWeight weight)
    {
        if (SelectedMaterial is null)
        {
            ErrorMessage = "Select a material.";
            return;
        }

        var command = new StartWeighmentCommand(
            Direction,
            CanChooseSequence ? Sequence : null,
            SelectedVehicle?.Number ?? VehicleNumber,
            SelectedMaterial.Id,
            SelectedParty?.Id,
            NullIfBlank(DriverName),
            NullIfBlank(DriverMobile),
            NullIfBlank(Remarks),
            weight)
        {
            VehicleId = SelectedVehicle?.Id,
            SourceId = SelectedSource?.Id,
            DestinationId = SelectedDestination?.Id,
        };

        WeighmentSummary? result = null;
        if (await RunAsync<WeighmentService>(async s => result = await s.StartAsync(command).ConfigureAwait(true)).ConfigureAwait(true))
        {
            var first = result!.Sequence == WeighmentSequence.GrossFirst ? "gross" : "tare";
            LastResult = $"Slip {result.SlipNumber}: {result.VehicleNumber} {first} weight {Format.WeightWithUnit(weight.Kilograms)} saved. Waiting for second weight.";
            ResetForm();
            await RefreshAsync().ConfigureAwait(true);
        }
    }

    private async Task CompleteTwoPassAsync(CapturedWeight weight)
    {
        if (SelectedOpen is null)
        {
            ErrorMessage = "Select an open weighment.";
            return;
        }

        var open = SelectedOpen.Item;
        WeighmentSummary? result = null;
        if (await RunAsync<WeighmentService>(async s => result = await s.CompleteAsync(new CompleteWeighmentCommand(open.Id, open.Revision, weight)).ConfigureAwait(true)).ConfigureAwait(true))
        {
            SecondWeightText = string.Empty;
            await RefreshAsync().ConfigureAwait(true);
            await AfterCompletedAsync(result!).ConfigureAwait(true);
        }
    }

    /// <summary>Like WSMS: after a completed weighment the slip opens for printing straight away.</summary>
    private async Task AfterCompletedAsync(WeighmentSummary result)
    {
        LastResult = $"Slip {result.SlipNumber} completed: gross {Format.WeightWithUnit(result.GrossKg)}, tare {Format.WeightWithUnit(result.TareKg)}, net {Format.WeightWithUnit(result.NetKg)}.";
        LastCompletedId = result.Id;
        if (IsSinglePass || IsSimpleTwo)
        {
            ResetForm();
        }

        if (CanPrint)
        {
            await PrintLastSlipAsync().ConfigureAwait(true);
        }
    }

    private bool TryGetGross(out CapturedWeight gross)
    {
        gross = default!;
        if (ManualMode)
        {
            if (!Format.TryParseWeight(ManualGrossText, out var kg, out var error))
            {
                ErrorMessage = "Gross: " + error;
                return false;
            }

            gross = new CapturedWeight(kg, WeightCaptureMode.Manual, WasStable: false);
            return true;
        }

        if (!Live.Monitor.TryGetCapturableWeight(out var live, out var reason))
        {
            ErrorMessage = reason;
            return false;
        }

        gross = new CapturedWeight(live, WeightCaptureMode.Automatic, WasStable: true);
        return true;
    }

    private void RecalculateSummary()
    {
        var v = SelectedVehicle;
        InfoNumber = v?.Number ?? (string.IsNullOrWhiteSpace(VehicleNumber) ? "-" : VehicleNumber.ToUpperInvariant());
        InfoType = v?.VehicleTypeName ?? "-";
        InfoDriver = string.IsNullOrWhiteSpace(DriverName) ? v?.DriverName ?? "-" : DriverName;

        decimal? tare = null;
        decimal? gross;
        if (IsSimpleTwo && SelectedOpen is { } pending)
        {
            // Pending vehicle: the held first weight, and the tare being captured now.
            decimal? second = Format.TryParseWeight(TareText, out var typed, out _) ? typed : Live.Kilograms;
            decimal? first = pending.Item.FirstWeightKg;
            (gross, tare) = pending.Item.Sequence == WeighmentSequence.GrossFirst
                ? (first, second)
                : (second, first);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(TareOverrideText) && Format.TryParseWeight(TareOverrideText, out var overrideKg, out _))
            {
                tare = overrideKg;
            }
            else if (IsSinglePass)
            {
                tare = v?.EffectiveTareKg;
            }

            gross = ManualMode
                ? (Format.TryParseWeight(ManualGrossText, out var manual, out _) ? manual : null)
                : Live.Kilograms;
        }

        InfoTare = tare is { } t ? Format.WeightWithUnit(t) : "-";
        SummaryGross = gross is { } g ? (g < 0 ? $"Under zero ({Format.Weight(-g)})" : Format.WeightWithUnit(g)) : Format.WeightWithUnit(0);
        SummaryTare = tare is { } tt
            ? (tt < 0 ? $"Under zero ({Format.Weight(-tt)})" : (tt == 0 ? Format.WeightWithUnit(0) : "-" + Format.WeightWithUnit(tt)))
            : Format.WeightWithUnit(0);
        SummaryNet = Format.WeightWithUnit(Math.Max(0, (gross ?? 0) - (tare ?? 0)));
    }

    private void ApplyVehicleFilter()
    {
        var keep = SelectedVehicle?.Id;
        Replace(Vehicles, _allVehicles.Where(v => VehicleTypeFilter is null || VehicleTypeFilter.Id == Guid.Empty || v.VehicleTypeId == VehicleTypeFilter.Id));
        SelectedVehicle = Vehicles.FirstOrDefault(v => v.Id == keep);
    }

    private async Task LoadPartiesAsync()
    {
        var direction = Direction;
        var keep = SelectedParty?.Id;
        await RunAsync<MasterDataService>(async masters => Replace(Parties, await masters.ListAvailablePartiesAsync(direction).ConfigureAwait(true))).ConfigureAwait(true);
        SelectedParty = Parties.FirstOrDefault(p => p.Id == keep);
    }

    private void ResetForm()
    {
        SelectedVehicle = null;
        VehicleNumber = string.Empty;
        SelectedParty = null;
        SelectedSource = null;
        SelectedDestination = Destinations.FirstOrDefault(d => d.IsDefault);
        DriverName = string.Empty;
        DriverMobile = string.Empty;
        Remarks = string.Empty;
        FirstWeightText = string.Empty;
        ManualGrossText = string.Empty;
        TareOverrideText = string.Empty;
        TareText = string.Empty;
        _capturedTareKg = null;
        if (IsSimpleTwo)
        {
            SelectedOpen = null;
        }

        RecalculateSummary();
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
