using System.Globalization;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.ClientConfiguration;

namespace MRF.Weighment.Tests.Application;

public class ReportDateRangeTests
{
    private static readonly DateTime Dec1 = new(2026, 12, 1);
    private static readonly DateTime Dec19 = new(2026, 12, 19);

    private static string Format(DateTime d) => d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

    // ---------------- From must not be after To ----------------

    [Fact]
    public void A_from_date_after_the_to_date_is_refused_with_a_clear_message()
    {
        var message = ReportDateRange.Validate(Dec19, Dec1);

        Assert.Equal(ReportDateRange.OrderMessage, message);
        Assert.Contains("From", message, StringComparison.Ordinal);
        Assert.Contains("To", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Dates_in_order_the_same_day_or_with_a_blank_side_are_accepted()
    {
        Assert.Null(ReportDateRange.Validate(Dec1, Dec19));
        Assert.Null(ReportDateRange.Validate(Dec19, Dec19));
        Assert.Null(ReportDateRange.Validate(null, null));
        Assert.Null(ReportDateRange.Validate(Dec19, null));
        Assert.Null(ReportDateRange.Validate(null, Dec1));
    }

    [Fact]
    public void Only_the_day_counts_not_the_time_of_day()
    {
        Assert.Null(ReportDateRange.Validate(Dec19.AddHours(23), Dec19));
        Assert.Null(ReportDateRange.Validate(Dec19, Dec19.AddHours(1)));
        Assert.NotNull(ReportDateRange.Validate(Dec19.AddHours(1), Dec19.AddDays(-1).AddHours(23)));
    }

    [Fact]
    public void The_utc_limits_are_checked_with_the_end_of_the_to_day_excluded()
    {
        var start = new DateTimeOffset(2026, 12, 18, 18, 30, 0, TimeSpan.Zero); // 19 Dec 00:00 at UTC+5:30
        var endOfSameDay = start.AddDays(1);

        Assert.Null(ReportDateRange.ValidateLimits(start, endOfSameDay)); // one whole day
        Assert.Null(ReportDateRange.ValidateLimits(null, null));
        Assert.Null(ReportDateRange.ValidateLimits(start, null));
        Assert.Null(ReportDateRange.ValidateLimits(null, endOfSameDay));
        Assert.Equal(ReportDateRange.OrderMessage, ReportDateRange.ValidateLimits(start, start)); // nothing is left between them
        Assert.Equal(ReportDateRange.OrderMessage, ReportDateRange.ValidateLimits(endOfSameDay, start));
    }

    // ---------------- wording for headings ----------------

    [Fact]
    public void The_dates_are_described_in_words_for_the_report_heading()
    {
        Assert.Equal("all dates", ReportDateRange.Describe(null, null, Format));
        Assert.Equal("from 01-12-2026", ReportDateRange.Describe(Dec1, null, Format));
        Assert.Equal("up to 19-12-2026", ReportDateRange.Describe(null, Dec19, Format));
        Assert.Equal("01-12-2026 to 19-12-2026", ReportDateRange.Describe(Dec1, Dec19, Format));
        Assert.Equal("19-12-2026", ReportDateRange.Describe(Dec19, Dec19.AddHours(5), Format)); // one day, shown once
    }

    // ---------------- the site's date format ----------------

    [Fact]
    public void A_day_is_written_in_the_sites_date_format()
    {
        var standard = new DisplayFormat(new GeneralSettings(), TimeZoneInfo.Utc);
        Assert.Equal("19-12-2026", standard.Date(new DateTime(2026, 12, 19, 23, 59, 0)));

        var iso = new DisplayFormat(new GeneralSettings { DateFormat = "yyyy-MM-dd" }, TimeZoneInfo.Utc);
        Assert.Equal("2026-12-19", iso.Date(Dec19));
    }

    [Fact]
    public void A_picked_day_becomes_the_whole_site_day_in_utc()
    {
        var ist = TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST");
        var format = new DisplayFormat(new GeneralSettings(), ist);

        var (start, end) = format.DayRangeUtc(new DateTime(2026, 12, 19, 14, 0, 0)); // the time of day on the picker is ignored

        Assert.Equal(new DateTimeOffset(2026, 12, 18, 18, 30, 0, TimeSpan.Zero), start);
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 18, 30, 0, TimeSpan.Zero), end);
    }
}
