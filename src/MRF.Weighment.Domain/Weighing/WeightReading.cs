namespace MRF.Weighment.Domain.Weighing;

/// <summary>A single weight captured on the weighbridge, with who captured it, when and how.</summary>
public sealed record WeightReading(
    Weight Weight,
    DateTimeOffset CapturedAtUtc,
    WeightCaptureMode Mode,
    Guid CapturedByUserId,
    bool WasStable);
