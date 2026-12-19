using System.Globalization;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.ClientConfiguration;

/// <summary>
/// Formats and parses weights and times using the site's effective general settings
/// (unit KG/MT, decimals, date/time format, site time zone). Weights are always exact decimals.
/// </summary>
public sealed class DisplayFormat
{
    private readonly GeneralSettings _settings;
    private readonly TimeZoneInfo _timeZone;

    public DisplayFormat(GeneralSettings settings, TimeZoneInfo timeZone)
    {
        _settings = settings;
        _timeZone = timeZone;
    }

    public static DisplayFormat Default { get; } = new(new GeneralSettings(), TimeZoneInfo.Local);

    public string UnitLabel => _settings.WeightUnit == WeightUnit.Tonne ? "MT" : "kg";

    public TimeZoneInfo TimeZone => _timeZone;

    /// <summary>Formats a weight; an indicator reading just below zero shows with a minus sign instead of failing.</summary>
    public string Weight(decimal? kilograms) =>
        kilograms is null
            ? string.Empty
            : kilograms.Value < 0
                ? "-" + Weight(-kilograms.Value)
                : Domain.Weighing.Weight.FromKilograms(kilograms.Value).Format(_settings.WeightUnit, _settings.WeightDecimals, CultureInfo.CurrentCulture);

    /// <summary>A weight as a number in the display unit, rounded to the configured decimals (for spreadsheets).</summary>
    public decimal WeightValue(decimal kilograms) =>
        decimal.Round(_settings.WeightUnit == WeightUnit.Tonne ? kilograms / 1000m : kilograms, _settings.WeightDecimals, MidpointRounding.AwayFromZero);

    public string WeightWithUnit(decimal? kilograms) => kilograms is null ? string.Empty : $"{Weight(kilograms)} {UnitLabel}";

    public string Time(DateTimeOffset? utc) =>
        utc is null
            ? string.Empty
            : TimeZoneInfo.ConvertTime(utc.Value, _timeZone).ToString(_settings.DateFormat + " " + _settings.TimeFormat, CultureInfo.CurrentCulture);

    /// <summary>A calendar day written in the site's date format (for example 19-12-2026).</summary>
    public string Date(DateTime localDate) => localDate.ToString(_settings.DateFormat, CultureInfo.CurrentCulture);

    /// <summary>The site-local calendar day [start, end) as UTC instants, for date filters.</summary>
    public (DateTimeOffset StartUtc, DateTimeOffset EndUtc) DayRangeUtc(DateTime localDate)
    {
        var start = DateTime.SpecifyKind(localDate.Date, DateTimeKind.Unspecified);
        return (ToUtc(start), ToUtc(start.AddDays(1)));
    }

    /// <summary>Parses an operator-entered weight in the display unit and returns kilograms.</summary>
    public bool TryParseWeight(string? text, out decimal kilograms, out string? error)
    {
        kilograms = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Enter a weight.";
            return false;
        }

        if (!decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            && !decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            error = $"'{text}' is not a number.";
            return false;
        }

        kilograms = _settings.WeightUnit == WeightUnit.Tonne ? value * 1000m : value;
        if (kilograms < 0)
        {
            error = "Weight cannot be negative.";
            return false;
        }

        if (decimal.Round(kilograms, Domain.Weighing.Weight.MaxKilogramDecimals) != kilograms)
        {
            error = "Weight cannot be more precise than 1 gram.";
            return false;
        }

        return true;
    }

    private DateTimeOffset ToUtc(DateTime local)
    {
        var offset = _timeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
