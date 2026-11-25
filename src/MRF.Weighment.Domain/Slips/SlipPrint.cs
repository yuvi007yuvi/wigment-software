using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Slips;

public enum SlipOutput
{
    Printer = 0,
    Pdf = 1,
}

/// <summary>
/// One print (or PDF export) of a weighment slip. Print number 1 is the original; every later
/// print is a duplicate and carries the reprint watermark. Immutable: the print history is the
/// evidence of how many copies of a slip exist.
/// </summary>
public sealed class SlipPrint : Entity, ISiteEntity
{
    private SlipPrint()
    {
    }

    public SlipPrint(Guid id, Guid clientId, Guid siteId, Guid weighmentId, int printNumber, SlipOutput output, string? printerName, Guid printedByUserId, DateTimeOffset printedAtUtc)
        : base(id)
    {
        if (printNumber < 1)
        {
            throw new DomainException("slip.print_number", "Print numbers start at 1.");
        }

        ClientId = clientId;
        SiteId = siteId;
        WeighmentId = weighmentId;
        PrintNumber = printNumber;
        Output = output;
        PrinterName = string.IsNullOrWhiteSpace(printerName) ? null : printerName.Trim();
        PrintedByUserId = printedByUserId;
        PrintedAtUtc = printedAtUtc;
    }

    public Guid ClientId { get; private set; }

    public Guid SiteId { get; private set; }

    public Guid WeighmentId { get; private set; }

    public int PrintNumber { get; private set; }

    public bool IsDuplicate => PrintNumber > 1;

    public SlipOutput Output { get; private set; }

    public string? PrinterName { get; private set; }

    public Guid PrintedByUserId { get; private set; }

    public DateTimeOffset PrintedAtUtc { get; private set; }
}
