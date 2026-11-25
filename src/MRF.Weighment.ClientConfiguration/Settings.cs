using System.Collections.Immutable;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.ClientConfiguration;

/// <summary>Display and locale preferences.</summary>
public sealed record GeneralSettings
{
    public string DateFormat { get; init; } = "dd-MM-yyyy";

    public string TimeFormat { get; init; } = "HH:mm:ss";

    public WeightUnit WeightUnit { get; init; } = WeightUnit.Kilogram;

    /// <summary>Decimal places shown for weights in <see cref="WeightUnit"/>.</summary>
    public int WeightDecimals { get; init; }

    /// <summary>BCP-47 language tag for the UI, e.g. "en", "hi".</summary>
    public string Language { get; init; } = "en";
}

/// <summary>Slip numbering and content. Layout/template options are added in Phase 6.</summary>
public sealed record SlipSettings
{
    /// <summary>Default needs no client-specific value; clients typically switch to a {PREFIX} pattern.</summary>
    public string NumberPattern { get; init; } = "{SITE}/{YYYY}/{INST}/{SEQ:5}";

    public SequenceResetPolicy ResetPolicy { get; init; } = SequenceResetPolicy.Yearly;

    public string Prefix { get; init; } = string.Empty;

    public string ReprintWatermark { get; init; } = "DUPLICATE";

    public ImmutableArray<string> SignatureLabels { get; init; } = ["Operator", "Driver", "Authorized Signatory"];

    public SlipNumberFormat CreateFormat() => new(NumberPattern, ResetPolicy);
}

/// <summary>The configurable sections. More sections (hardware, printer, workflow, sync, backup) join in later phases.</summary>
public sealed record ConfigurationSections
{
    public GeneralSettings General { get; init; } = new();

    public WeighmentRules Weighment { get; init; } = new();

    public SlipSettings Slip { get; init; } = new();

    public HardwareSettings Hardware { get; init; } = new();

    /// <summary>Client-wide only; sites cannot override security.</summary>
    public SecuritySettings Security { get; init; } = new();
}

/// <summary>
/// Per-site overrides. A non-null section fully replaces the client default for that site
/// (no field-level merging), which keeps the effective configuration easy to reason about.
/// </summary>
public sealed record SiteOverride
{
    public GeneralSettings? General { get; init; }

    public WeighmentRules? Weighment { get; init; }

    public SlipSettings? Slip { get; init; }

    public HardwareSettings? Hardware { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => General is null && Weighment is null && Slip is null && Hardware is null;
}

/// <summary>
/// A client's whole configuration: client-wide defaults plus per-site overrides.
/// <see cref="Revision"/> increases on every change and is used for concurrency and sync.
/// </summary>
public sealed record ClientConfigurationProfile
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required Guid ClientId { get; init; }

    public int Revision { get; init; } = 1;

    public ConfigurationSections Defaults { get; init; } = new();

    public ImmutableDictionary<Guid, SiteOverride> SiteOverrides { get; init; } = ImmutableDictionary<Guid, SiteOverride>.Empty;

    public static ClientConfigurationProfile CreateDefault(Guid clientId) => new() { ClientId = clientId };

    public ClientConfigurationProfile WithDefaults(ConfigurationSections defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        return this with { Defaults = defaults, Revision = Revision + 1 };
    }

    public ClientConfigurationProfile WithSiteOverride(Guid siteId, SiteOverride? siteOverride) =>
        this with
        {
            SiteOverrides = siteOverride is null || siteOverride.IsEmpty
                ? SiteOverrides.Remove(siteId)
                : SiteOverrides.SetItem(siteId, siteOverride),
            Revision = Revision + 1,
        };

    public EffectiveConfiguration ResolveFor(Guid siteId)
    {
        var site = SiteOverrides.GetValueOrDefault(siteId);
        return new EffectiveConfiguration(
            ClientId,
            siteId,
            Revision,
            site?.General ?? Defaults.General,
            site?.Weighment ?? Defaults.Weighment,
            site?.Slip ?? Defaults.Slip,
            site?.Hardware ?? Defaults.Hardware,
            Defaults.Security);
    }
}

/// <summary>The settings that actually apply at one site.</summary>
public sealed record EffectiveConfiguration(
    Guid ClientId,
    Guid SiteId,
    int ProfileRevision,
    GeneralSettings General,
    WeighmentRules Weighment,
    SlipSettings Slip,
    HardwareSettings Hardware,
    SecuritySettings Security);
