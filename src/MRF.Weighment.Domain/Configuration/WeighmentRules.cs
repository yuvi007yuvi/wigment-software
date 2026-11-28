using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Domain.Configuration;

public enum DuplicateVehicleRule
{
    /// <summary>A vehicle may have several open weighments at the same site.</summary>
    Allow = 0,

    /// <summary>A vehicle may not start a new weighment while one is still open at the site.</summary>
    BlockWhileOpen = 1,
}

[Flags]
public enum WeighmentField
{
    None = 0,
    Party = 1,
    DriverName = 2,
    DriverMobile = 4,
    Remarks = 8,
    Vehicle = 16,
    Source = 32,
    Destination = 64,
}

/// <summary>How the weighment screen is laid out (the weighing rules are the same).</summary>
public enum WeighmentScreenLayout
{
    /// <summary>All fields: direction, sequence, supplier/customer, remarks, unregistered vehicles; open list below.</summary>
    Standard = 0,

    /// <summary>
    /// WSMS look: only the fields WSMS shows. Single pass gives "Generate Slip"; two pass gives
    /// "Step 1: Gross" / "Final Slip (Step 2)" with a Pending Tare Vehicles panel and a tare box.
    /// </summary>
    Simple = 1,
}

/// <summary>
/// Per-site weighment configuration. Instances come from the client configuration
/// profile; the defaults below are permissive and must be reviewed per client.
/// </summary>
public sealed record WeighmentRules
{
    public bool InwardEnabled { get; init; } = true;

    public bool OutwardEnabled { get; init; } = true;

    /// <summary>Two-pass (first/second weight) or single pass with the vehicle's stored tare.</summary>
    public WeighmentMethod Method { get; init; } = WeighmentMethod.TwoPass;

    /// <summary>Single-pass only: an operator may type a tare that overrides the stored one (needs manual-entry rights).</summary>
    public bool AllowTareOverride { get; init; } = true;

    public WeighmentSequence DefaultSequence { get; init; } = WeighmentSequence.GrossFirst;

    /// <summary>When false, operators must use <see cref="DefaultSequence"/>.</summary>
    public bool AllowSequenceOverride { get; init; } = true;

    public bool ManualEntryAllowed { get; init; } = true;

    public bool AutomaticCaptureAllowed { get; init; } = true;

    /// <summary>Automatic readings must be flagged stable by the indicator/stability detector.</summary>
    public bool RequireStableAutomaticReading { get; init; } = true;

    public Weight MinimumWeight { get; init; } = Weight.Zero;

    /// <summary>Null means no upper limit is configured.</summary>
    public Weight? MaximumWeight { get; init; }

    public DuplicateVehicleRule DuplicateVehicleRule { get; init; } = DuplicateVehicleRule.BlockWhileOpen;

    public WeighmentField RequiredFields { get; init; } = WeighmentField.None;

    public WeighmentScreenLayout ScreenLayout { get; init; } = WeighmentScreenLayout.Standard;

    /// <summary>What this client calls the source field, e.g. "Ward and Work" or "Customer Name". Null = "Source".</summary>
    public string? SourceLabel { get; init; }

    /// <summary>Menu name of the source master, e.g. "Ward and Work" or "Customer Master". Null = "Sources".</summary>
    public string? SourceMenuLabel { get; init; }

    public const int LabelMaxLength = 40;

    public void EnsureValid()
    {
        if (!InwardEnabled && !OutwardEnabled)
        {
            throw new DomainException("rules.no_direction", "At least one of inward or outward weighment must be enabled.");
        }

        if (!ManualEntryAllowed && !AutomaticCaptureAllowed)
        {
            throw new DomainException("rules.no_capture_mode", "At least one weight capture mode must be enabled.");
        }

        if (SourceLabel?.Length > LabelMaxLength || SourceMenuLabel?.Length > LabelMaxLength)
        {
            throw new DomainException("rules.label_too_long", $"Labels may be at most {LabelMaxLength} characters.");
        }

        if (MaximumWeight is { } max && max <= MinimumWeight)
        {
            throw new DomainException("rules.weight_range", "Maximum weight must be greater than minimum weight.");
        }
    }

    public void EnsureDirectionAllowed(WeighmentDirection direction)
    {
        var allowed = direction == WeighmentDirection.Inward ? InwardEnabled : OutwardEnabled;
        if (!allowed)
        {
            throw new DomainException("rules.direction_disabled", $"{direction} weighment is disabled for this site.");
        }
    }

    public WeighmentSequence ResolveSequence(WeighmentSequence? requested)
    {
        if (requested is null || requested == DefaultSequence)
        {
            return DefaultSequence;
        }

        if (!AllowSequenceOverride)
        {
            throw new DomainException("rules.sequence_fixed", $"This site only allows the {DefaultSequence} sequence.");
        }

        return requested.Value;
    }

    public void EnsureReadingAcceptable(WeightReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);

        switch (reading.Mode)
        {
            case WeightCaptureMode.Manual when !ManualEntryAllowed:
                throw new DomainException("rules.manual_disabled", "Manual weight entry is disabled for this site.");
            case WeightCaptureMode.Automatic when !AutomaticCaptureAllowed:
                throw new DomainException("rules.automatic_disabled", "Automatic weight capture is disabled for this site.");
            case WeightCaptureMode.Automatic when RequireStableAutomaticReading && !reading.WasStable:
                throw new DomainException("rules.unstable_reading", "The weighbridge reading is not stable yet.");
        }

        if (reading.Weight < MinimumWeight)
        {
            throw new DomainException("rules.below_minimum", $"Weight {reading.Weight} is below the minimum of {MinimumWeight}.");
        }

        if (MaximumWeight is { } max && reading.Weight > max)
        {
            throw new DomainException("rules.above_maximum", $"Weight {reading.Weight} is above the maximum of {max}.");
        }
    }

    public void EnsureRequiredFields(Guid? partyId, string? driverName, string? driverMobile, string? remarks, Guid? vehicleId = null, Guid? sourceId = null, Guid? destinationId = null)
    {
        var missing = new List<string>();
        if ((RequiredFields.HasFlag(WeighmentField.Vehicle) || Method == WeighmentMethod.SinglePassStoredTare) && vehicleId is null)
        {
            missing.Add("vehicle");
        }

        if (RequiredFields.HasFlag(WeighmentField.Source) && sourceId is null)
        {
            missing.Add("source");
        }

        if (RequiredFields.HasFlag(WeighmentField.Destination) && destinationId is null)
        {
            missing.Add("destination");
        }

        if (RequiredFields.HasFlag(WeighmentField.Party) && partyId is null)
        {
            missing.Add("supplier/customer");
        }

        if (RequiredFields.HasFlag(WeighmentField.DriverName) && string.IsNullOrWhiteSpace(driverName))
        {
            missing.Add("driver name");
        }

        if (RequiredFields.HasFlag(WeighmentField.DriverMobile) && string.IsNullOrWhiteSpace(driverMobile))
        {
            missing.Add("driver mobile");
        }

        if (RequiredFields.HasFlag(WeighmentField.Remarks) && string.IsNullOrWhiteSpace(remarks))
        {
            missing.Add("remarks");
        }

        if (missing.Count > 0)
        {
            throw new DomainException("rules.required_fields", "Required fields missing: " + string.Join(", ", missing) + ".");
        }
    }
}
