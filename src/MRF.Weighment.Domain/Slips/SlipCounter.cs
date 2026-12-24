using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Slips;

/// <summary>
/// Running slip sequence for one installation, site and period. Saved in the same local
/// transaction as the weighment that consumes the number, so a number is issued exactly once.
/// </summary>
public sealed class SlipCounter : Entity
{
    private SlipCounter()
    {
        PeriodKey = string.Empty;
    }

    private SlipCounter(Guid id, Guid siteId, Guid installationId, string periodKey)
        : base(id)
    {
        SiteId = siteId;
        InstallationId = installationId;
        PeriodKey = periodKey;
    }

    public Guid SiteId { get; private set; }

    public Guid InstallationId { get; private set; }

    public string PeriodKey { get; private set; }

    public long LastValue { get; private set; }

    public static SlipCounter Create(Guid id, Guid siteId, Guid installationId, string periodKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(periodKey);
        return new SlipCounter(id, siteId, installationId, periodKey);
    }

    /// <summary>Moves the sequence after an import has numbered slips itself.</summary>
    public void SetLastValue(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        LastValue = value;
    }

    public long Next()
    {
        LastValue = checked(LastValue + 1);
        return LastValue;
    }
}
