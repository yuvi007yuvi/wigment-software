using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Hardware;

/// <summary>
/// Decides whether the weight has settled. Software stability: at least
/// <see cref="StabilitySettings.MinimumSamples"/> readings covering most of the window, all within
/// <see cref="StabilitySettings.ThresholdKg"/> of each other. Combined with the indicator's own
/// stable flag according to <see cref="StabilitySettings.Source"/>.
/// </summary>
public sealed class StabilityDetector
{
    private readonly StabilitySettings _settings;
    private readonly Queue<(DateTimeOffset At, decimal Kg)> _window = new();

    public StabilityDetector(StabilitySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    public bool Add(ParsedReading reading, DateTimeOffset atUtc)
    {
        var windowLength = TimeSpan.FromMilliseconds(_settings.WindowMilliseconds);
        _window.Enqueue((atUtc, reading.Kilograms));
        while (_window.Count > 0 && atUtc - _window.Peek().At > windowLength)
        {
            _window.Dequeue();
        }

        var software = IsSoftwareStable(atUtc, windowLength);
        return _settings.Source switch
        {
            StabilitySource.IndicatorFlag => reading.IndicatorStable == true,
            StabilitySource.Both => software && reading.IndicatorStable == true,
            _ => software,
        };
    }

    public void Reset() => _window.Clear();

    private bool IsSoftwareStable(DateTimeOffset now, TimeSpan windowLength)
    {
        if (_window.Count < _settings.MinimumSamples)
        {
            return false;
        }

        // Require the samples to span most of the window, so a burst of identical frames
        // right after the weight changed does not count as "settled".
        if (now - _window.Peek().At < windowLength * 0.75)
        {
            return false;
        }

        var min = decimal.MaxValue;
        var max = decimal.MinValue;
        foreach (var (_, kg) in _window)
        {
            min = Math.Min(min, kg);
            max = Math.Max(max, kg);
        }

        return max - min <= _settings.ThresholdKg;
    }
}
