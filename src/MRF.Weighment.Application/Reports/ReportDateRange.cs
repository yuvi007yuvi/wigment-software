namespace MRF.Weighment.Application.Reports;

/// <summary>
/// The From/To date limits of the Reports screen. Both are whole days at the site, both included, the same
/// as the Slip History dates: the screen turns the From day into the start of that day and the To day into
/// the start of the day after it (as UTC instants), and a slip is in the report when its time is at or after
/// the first and before the second. A blank date does not limit.
/// </summary>
public static class ReportDateRange
{
    /// <summary>What is shown when the From date is after the To date.</summary>
    public const string OrderMessage = "The From date is after the To date. Enter the earlier date in From and the later one in To.";

    /// <summary>The message to show when the From day is after the To day; null when the dates are usable (or one is blank).</summary>
    public static string? Validate(DateTime? fromDate, DateTime? toDate) =>
        fromDate is { } from && toDate is { } to && from.Date > to.Date ? OrderMessage : null;

    /// <summary>The same check on the UTC limits the service receives, where the To limit is the (excluded) end of the To day.</summary>
    public static string? ValidateLimits(DateTimeOffset? fromUtc, DateTimeOffset? toUtc) =>
        fromUtc is { } from && toUtc is { } to && from >= to ? OrderMessage : null;

    /// <summary>The dates in words for report headings: "all dates", "from 01-12-2026", "up to 19-12-2026", "19-12-2026" or "01-12-2026 to 19-12-2026".</summary>
    public static string Describe(DateTime? fromDate, DateTime? toDate, Func<DateTime, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return (fromDate?.Date, toDate?.Date) switch
        {
            (null, null) => "all dates",
            ({ } start, null) => "from " + format(start),
            (null, { } end) => "up to " + format(end),
            ({ } start, { } end) when start == end => format(start),
            ({ } start, { } end) => format(start) + " to " + format(end),
        };
    }
}
