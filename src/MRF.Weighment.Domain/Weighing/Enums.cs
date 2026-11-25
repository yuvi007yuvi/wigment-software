namespace MRF.Weighment.Domain.Weighing;

public enum WeighmentDirection
{
    Inward = 0,
    Outward = 1,
}

/// <summary>Which reading comes first for a transaction.</summary>
public enum WeighmentSequence
{
    /// <summary>Loaded vehicle weighed first (gross), empty vehicle second (tare).</summary>
    GrossFirst = 0,

    /// <summary>Empty vehicle weighed first (tare), loaded vehicle second (gross).</summary>
    TareFirst = 1,
}

public enum WeightCaptureMode
{
    Manual = 0,
    Automatic = 1,
}

public enum WeighmentStatus
{
    /// <summary>First weight captured; waiting for the second weight.</summary>
    Open = 0,
    Completed = 1,
    Cancelled = 2,
}
