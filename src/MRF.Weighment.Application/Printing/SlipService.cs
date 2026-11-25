using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Printing;

/// <summary>One weight row on a slip, already formatted for display.</summary>
public sealed record SlipWeightLine(string Label, string Weight, string Time, string CaptureMode, string Operator);

/// <summary>Everything a slip shows, fully formatted. Rendering never re-derives business data.</summary>
public sealed record SlipData(
    SlipSettings Template,
    string CompanyName,
    string CompanyAddress,
    string? CompanyContact,
    ReadOnlyMemory<byte> CompanyLogo,
    string SiteName,
    string SlipNumber,
    string Direction,
    string VehicleNumber,
    string Material,
    string PartyLabel,
    string? PartyName,
    string? DriverName,
    string? DriverMobile,
    string? Remarks,
    SlipWeightLine Gross,
    SlipWeightLine Tare,
    string NetWeight,
    string? Watermark,
    int PrintNumber,
    string PrintedAt,
    string PrintedBy)
{
    public string? VehicleType { get; init; }

    public string? Source { get; init; }

    public string? Destination { get; init; }
}

/// <summary>
/// Prepares slips and records every print. The first print of a completed weighment is the
/// original; any later print is a duplicate, needs <see cref="Permission.ReprintSlip"/>, and
/// carries the reprint watermark. Cancelled weighments always print marked CANCELLED.
/// </summary>
public sealed class SlipService
{
    public const string EntityType = "slip_print";
    public const string CancelledWatermark = "CANCELLED";

    private readonly ISessionContext _session;
    private readonly IWeighmentRepository _weighments;
    private readonly IMasterRepository _masters;
    private readonly IClientRepository _clients;
    private readonly ISiteRepository _sites;
    private readonly IUserRepository _users;
    private readonly IConfigurationRepository _configurations;
    private readonly ISlipPrintRepository _prints;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public SlipService(
        ISessionContext session,
        IWeighmentRepository weighments,
        IMasterRepository masters,
        IClientRepository clients,
        ISiteRepository sites,
        IUserRepository users,
        IConfigurationRepository configurations,
        ISlipPrintRepository prints,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _weighments = weighments;
        _masters = masters;
        _clients = clients;
        _sites = sites;
        _users = users;
        _configurations = configurations;
        _prints = prints;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    /// <summary>Builds the slip for preview. Nothing is recorded until <see cref="RecordPrintAsync"/>.</summary>
    public async Task<SlipData> PrepareAsync(Guid weighmentId, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.PrintSlip);
        var weighment = await LoadPrintableAsync(weighmentId, cancellationToken).ConfigureAwait(false);
        var previousPrints = await _prints.CountAsync(_session.ClientId, weighmentId, cancellationToken).ConfigureAwait(false);
        var printNumber = previousPrints + 1;
        RequireReprintPermissionIfNeeded(weighment, printNumber);

        var client = await _clients.FindAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Client", _session.ClientId);
        var site = await _sites.FindAsync(_session.ClientId, weighment.SiteId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Site", weighment.SiteId);
        var profile = await _configurations.GetAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)
            ?? ClientConfigurationProfile.CreateDefault(_session.ClientId);
        var config = profile.ResolveFor(site.Id);
        var format = new DisplayFormat(config.General, site.TimeZone);

        var material = await _masters.FindMaterialAsync(_session.ClientId, weighment.MaterialId, cancellationToken).ConfigureAwait(false);
        var party = weighment.PartyId is { } partyId
            ? await _masters.FindPartyAsync(_session.ClientId, partyId, cancellationToken).ConfigureAwait(false)
            : null;

        async Task<SlipWeightLine> LineAsync(string label, WeightReading reading)
        {
            var user = await _users.FindAsync(_session.ClientId, reading.CapturedByUserId, cancellationToken).ConfigureAwait(false);
            return new SlipWeightLine(
                label,
                format.WeightWithUnit(reading.Weight.Kilograms),
                format.Time(reading.CapturedAtUtc),
                reading.Mode switch
                {
                    WeightCaptureMode.Automatic => "Indicator",
                    WeightCaptureMode.StoredTare => "Stored tare",
                    _ => "Manual",
                },
                user?.DisplayName ?? "(unknown user)");
        }

        var vehicle = weighment.VehicleId is { } vehicleId
            ? await _masters.FindVehicleAsync(_session.ClientId, vehicleId, cancellationToken).ConfigureAwait(false)
            : null;
        var vehicleType = vehicle is null ? null : await _masters.FindVehicleTypeAsync(_session.ClientId, vehicle.VehicleTypeId, cancellationToken).ConfigureAwait(false);
        var source = weighment.SourceId is { } sourceId ? await _masters.FindSourceAsync(_session.ClientId, sourceId, cancellationToken).ConfigureAwait(false) : null;
        var destination = weighment.DestinationId is { } destinationId ? await _masters.FindDestinationAsync(_session.ClientId, destinationId, cancellationToken).ConfigureAwait(false) : null;

        var gross = await LineAsync("Gross", weighment.GrossReading!).ConfigureAwait(false);
        var tare = await LineAsync("Tare", weighment.TareReading!).ConfigureAwait(false);
        var address = string.Join(", ", new[] { client.Address.Line1, client.Address.Line2, client.Address.City, client.Address.State, client.Address.PostalCode }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        var contact = string.Join("  ·  ", new[] { client.Contact.Phone, client.Contact.Email }.Where(s => !string.IsNullOrWhiteSpace(s)));

        return new SlipData(
            config.Slip,
            client.Name,
            address,
            contact.Length == 0 ? null : contact,
            config.Slip.ShowLogo && client.Logo is { } logo ? logo.Content : ReadOnlyMemory<byte>.Empty,
            $"{site.Name} ({site.Code})",
            weighment.SlipNumber,
            weighment.Direction.ToString(),
            weighment.VehicleNumber.Value,
            material?.Name ?? "(unknown material)",
            weighment.Direction == WeighmentDirection.Inward ? "Supplier" : "Customer",
            party?.Name,
            weighment.DriverName,
            weighment.DriverMobile,
            weighment.Status == WeighmentStatus.Cancelled ? $"Cancelled: {weighment.CancellationReason}" : weighment.Remarks,
            gross,
            tare,
            format.WeightWithUnit(weighment.NetWeight!.Value.Kilograms),
            WatermarkFor(weighment, printNumber, config.Slip),
            printNumber,
            format.Time(_recorder.Now),
            await NameOfAsync(_session.UserId, cancellationToken).ConfigureAwait(false))
        {
            VehicleType = vehicleType?.Name,
            Source = source?.Name,
            Destination = destination?.Name,
        };
    }

    /// <summary>
    /// Records that the prepared slip was printed or exported. <paramref name="expectedPrintNumber"/>
    /// is the number shown in the preview: if another installation or user printed in between, the
    /// preview's original/duplicate marking would be wrong, so the call is refused.
    /// </summary>
    public async Task RecordPrintAsync(Guid weighmentId, int expectedPrintNumber, SlipOutput output, string? printerName, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.PrintSlip);
        var weighment = await LoadPrintableAsync(weighmentId, cancellationToken).ConfigureAwait(false);
        var printNumber = await _prints.CountAsync(_session.ClientId, weighmentId, cancellationToken).ConfigureAwait(false) + 1;
        if (printNumber != expectedPrintNumber)
        {
            throw new ConcurrencyException($"Slip {weighment.SlipNumber} was printed elsewhere in the meantime. Open the preview again.");
        }

        RequireReprintPermissionIfNeeded(weighment, printNumber);

        var now = _recorder.Now;
        var print = new SlipPrint(Entity.NewId(), weighment.ClientId, weighment.SiteId, weighment.Id, printNumber, output, printerName, _session.UserId, now);
        _prints.Add(print);
        _recorder.Record(
            print.IsDuplicate ? AuditAction.SlipReprinted : AuditAction.SlipPrinted,
            weighment.ClientId,
            weighment.SiteId,
            EntityType,
            print.Id,
            1,
            null,
            ChangeRecorder.Snapshot(new { weighment.SlipNumber, print.PrintNumber, Output = output.ToString(), print.PrinterName }),
            null,
            now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<WeighmentTransaction> LoadPrintableAsync(Guid weighmentId, CancellationToken cancellationToken)
    {
        var weighment = await _weighments.FindAsync(_session.ClientId, _session.SiteId, weighmentId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Weighment", weighmentId);

        if (weighment.Status == WeighmentStatus.Open || weighment.SecondReading is null)
        {
            throw new DomainException("slip.not_completed", $"Slip {weighment.SlipNumber} cannot be printed until both weights are captured.");
        }

        return weighment;
    }

    private void RequireReprintPermissionIfNeeded(WeighmentTransaction weighment, int printNumber)
    {
        if ((printNumber > 1 || weighment.Status == WeighmentStatus.Cancelled) && !_session.Permissions.Contains(Permission.ReprintSlip))
        {
            throw new AccessDeniedException(printNumber > 1
                ? $"Slip {weighment.SlipNumber} has already been printed. Reprinting needs supervisor permission."
                : $"Slip {weighment.SlipNumber} is cancelled. Printing it needs supervisor permission.");
        }
    }

    private static string? WatermarkFor(WeighmentTransaction weighment, int printNumber, SlipSettings slip) =>
        weighment.Status == WeighmentStatus.Cancelled ? CancelledWatermark
        : printNumber > 1 ? slip.ReprintWatermark
        : null;

    private async Task<string> NameOfAsync(Guid userId, CancellationToken cancellationToken) =>
        (await _users.FindAsync(_session.ClientId, userId, cancellationToken).ConfigureAwait(false))?.DisplayName ?? string.Empty;
}
