using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <param name="FirstSequence">Where numbering of the imported slips starts; empty continues after the last slip before <paramref name="From"/>.</param>
/// <param name="RenumberLaterSlips">Also give the slips after <paramref name="To"/> new numbers, so the sequence has no clash or gap.</param>
public sealed record SlipImportRequest(DateOnly From, DateOnly To, long? FirstSequence, bool RenumberLaterSlips);

public sealed record SlipImportDay(DateOnly Date, int Removed, decimal RemovedNetKg, int Added, decimal AddedNetKg);

/// <summary>What an import would do. Nothing has been changed when this is returned by the preview.</summary>
public sealed record SlipImportPreview(
    IReadOnlyList<SlipImportDay> Days,
    string FirstNumber,
    string LastNumber,
    int OpenSlipsRemoved,
    int LaterSlipsRenumbered,
    IReadOnlyList<string> NewMasters,
    string BackupCsv,
    string CloudCleanupSql)
{
    public int Removed => Days.Sum(d => d.Removed);

    public int Added => Days.Sum(d => d.Added);
}

/// <summary>
/// Replaces the slips of chosen days with those of a weighbridge sheet, at this PC's site. The removed slips
/// stay in the audit trail; the new ones upload through normal cloud sync. The cloud never deletes on its
/// own, so the preview also carries the SQL a Super Admin runs to remove the old cloud copies.
/// Needs <see cref="Permission.ManageClientSettings"/>.
/// </summary>
public sealed partial class SlipImportService
{
    private const string AuditReason = "Replaced by slips imported from a weighbridge sheet";

    private readonly ISessionContext _session;
    private readonly ISlipImportStore _store;
    private readonly IWeighmentRepository _weighments;
    private readonly IMasterRepository _masters;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly IConfigurationRepository _configurations;
    private readonly ISlipCounterRepository _counters;
    private readonly ISiteRulesProvider _rules;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;
    private readonly MasterDataService _materials;
    private readonly FleetService _fleet;

    public SlipImportService(
        ISessionContext session,
        ISlipImportStore store,
        IWeighmentRepository weighments,
        IMasterRepository masters,
        ISiteRepository sites,
        IInstallationRepository installations,
        IConfigurationRepository configurations,
        ISlipCounterRepository counters,
        ISiteRulesProvider rules,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder,
        MasterDataService materials,
        FleetService fleet)
    {
        _session = session;
        _store = store;
        _weighments = weighments;
        _masters = masters;
        _sites = sites;
        _installations = installations;
        _configurations = configurations;
        _counters = counters;
        _rules = rules;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
        _materials = materials;
        _fleet = fleet;
    }

    /// <summary>Added to every audit reason, to mark the changes of one remote request.</summary>
    public string? RequestTag { get; init; }

    private string Tagged(string reason) => RequestTag is null ? reason : reason + " " + RequestTag;

    public async Task<SlipImportPreview> PreviewAsync(IReadOnlyList<string[]> rows, SlipImportRequest request, CancellationToken cancellationToken = default) =>
        (await PlanAsync(rows, request, cancellationToken).ConfigureAwait(false)).Preview;

    /// <summary>A full copy of this PC's data, to be taken before an import.</summary>
    public Task SaveDatabaseCopyAsync(string path, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);
        return _store.SaveCopyAsync(path, cancellationToken);
    }

    public async Task<SlipImportPreview> ImportAsync(IReadOnlyList<string[]> rows, SlipImportRequest request, CancellationToken cancellationToken = default)
    {
        var plan = await PlanAsync(rows, request, cancellationToken).ConfigureAwait(false);

        // Masters first: they only add records, so a failure here leaves every slip as it was.
        var ids = await EnsureMastersAsync(plan.Slips, cancellationToken).ConfigureAwait(false);
        await _store.InTransactionAsync(() => ApplyAsync(plan, ids, cancellationToken), cancellationToken).ConfigureAwait(false);
        return plan.Preview;
    }

    private async Task ApplyAsync(Plan plan, MasterIds ids, CancellationToken cancellationToken)
    {
        var clientId = _session.ClientId;
        var siteId = _session.SiteId;
        var now = _recorder.Now;

        foreach (var old in plan.Removed)
        {
            _recorder.RecordAs(
                _session.UserId, AuditAction.WeighmentDeleted, clientId, siteId, WeighmentService.EntityType, old.Id, old.Revision,
                Snapshot(old), null, Tagged(AuditReason), now, enqueueSync: false);
            await _weighments.PurgeAsync(old, cancellationToken).ConfigureAwait(false);
        }

        // Two passes, because a slip may take the number another one is about to give up.
        foreach (var (slip, _) in plan.Renumbered)
        {
            slip.Renumber("~" + slip.Id.ToString("N"), now);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var (slip, number) in plan.Renumbered)
        {
            slip.Renumber(number, now);
            _recorder.Record(
                AuditAction.WeighmentAmended, clientId, siteId, WeighmentService.EntityType, slip.Id, slip.Revision,
                null, Snapshot(slip), Tagged("Slip renumbered after a sheet import"), now);
        }

        foreach (var (row, number, firstUtc, secondUtc) in plan.Slips)
        {
            var transaction = WeighmentTransaction.Start(Entity.NewId(), new WeighmentStart(
                clientId,
                siteId,
                _session.InstallationId,
                number,
                WeighmentDirection.Inward,
                row.FirstKg >= row.SecondKg ? WeighmentSequence.GrossFirst : WeighmentSequence.TareFirst,
                row.Vehicle,
                ids.Materials[row.MaterialName],
                row.PartyName.Length == 0 ? null : ids.Parties[row.PartyName],
                null,
                null,
                null,
                Reading(row.FirstKg, firstUtc))
            {
                VehicleId = ids.Vehicles.GetValueOrDefault(row.Vehicle.Value),
            });
            transaction.CaptureSecondReading(Reading(row.SecondKg, secondUtc));
            _weighments.Add(transaction);
            _recorder.Record(
                AuditAction.WeighmentCreated, clientId, siteId, WeighmentService.EntityType, transaction.Id, transaction.Revision,
                null, Snapshot(transaction), Tagged("Imported from weighbridge sheet, sheet slip " + row.SheetNumber), now);
        }

        foreach (var (periodKey, last) in plan.LastSequences)
        {
            var counter = await _counters.GetOrCreateAsync(siteId, _session.InstallationId, periodKey, cancellationToken).ConfigureAwait(false);
            counter.SetLastValue(plan.RenumberedLater ? last : Math.Max(last, counter.LastValue));
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private WeightReading Reading(decimal kilograms, DateTimeOffset atUtc) =>
        new(Weight.FromKilograms(kilograms), atUtc, WeightCaptureMode.Manual, _session.UserId, WasStable: false);

    // ---------------- planning (reads only) ----------------
    private async Task<Plan> PlanAsync(IReadOnlyList<string[]> rows, SlipImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(request);
        _recorder.Require(Permission.ManageClientSettings);
        if (request.To < request.From)
        {
            throw new DomainException("import.dates", "The 'to' date is before the 'from' date.");
        }

        if (request.FirstSequence is < 1)
        {
            throw new DomainException("import.first_number", "The first slip number must be 1 or more.");
        }

        var clientId = _session.ClientId;
        var siteId = _session.SiteId;
        var zone = (await _rules.GetAsync(clientId, siteId, cancellationToken).ConfigureAwait(false));
        var parsed = SlipSheet.Parse(rows, request.From, request.To);
        if (parsed.Count == 0)
        {
            throw new DomainException("import.nothing", "The file has no slips for those dates, so nothing would be replaced.");
        }

        var missingDay = Enumerable.Range(0, request.To.DayNumber - request.From.DayNumber + 1)
            .Select(request.From.AddDays)
            .FirstOrDefault(d => parsed.All(s => DateOnly.FromDateTime(s.FirstLocal) != d));
        if (missingDay != default)
        {
            throw new DomainException("import.day_missing", string.Create(CultureInfo.InvariantCulture, $"The file has no slips for {missingDay:dd/MM/yyyy}. Choose only days that are in the file."));
        }

        var site = await _sites.FindAsync(clientId, siteId, cancellationToken).ConfigureAwait(false)
            ?? throw new DomainException("import.site", "This PC's site was not found.");
        var installation = await _installations.FindAsync(clientId, _session.InstallationId, cancellationToken).ConfigureAwait(false)
            ?? throw new DomainException("import.installation", "This PC is not set up yet.");
        var profile = await _configurations.GetAsync(clientId, cancellationToken).ConfigureAwait(false)
            ?? ClientConfigurationProfile.CreateDefault(clientId);
        var settings = profile.ResolveFor(siteId).Slip;
        var format = settings.CreateFormat();
        string Format(DateOnly date, long sequence) =>
            format.Format(new SlipNumberContext(settings.Prefix, site.Code, installation.Code, date), sequence);
        DateOnly LocalDate(WeighmentTransaction t) => zone.LocalDate(t.CreatedAtUtc);

        // The sequence inside an existing number, or nothing when it was not made by the current pattern.
        long? SequenceOf(WeighmentTransaction t)
        {
            var digits = TrailingDigits().Match(t.SlipNumber);
            return digits.Success && long.TryParse(digits.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value >= 1 && Format(LocalDate(t), value) == t.SlipNumber
                ? value
                : null;
        }

        var all = await _store.ListSiteSlipsAsync(clientId, siteId, cancellationToken).ConfigureAwait(false);
        var removed = all.Where(t => LocalDate(t) >= request.From && LocalDate(t) <= request.To).OrderBy(t => t.CreatedAtUtc).ToList();
        var kept = all.Except(removed).ToList();
        var mine = kept.Where(t => t.InstallationId == _session.InstallationId).ToList();

        var last = new Dictionary<string, long>(StringComparer.Ordinal);
        long Next(DateOnly date)
        {
            var key = format.PeriodKey(date);
            if (!last.TryGetValue(key, out var value))
            {
                var before = mine.Where(t => LocalDate(t) < request.From && format.PeriodKey(LocalDate(t)) == key).ToList();
                var sequences = before.Select(SequenceOf).OfType<long>().ToList();
                if (before.Count > 0 && sequences.Count == 0 && request.FirstSequence is null)
                {
                    throw new DomainException("import.number_unreadable", "Cannot work out the next slip number from the earlier slips. Enter the first slip number.");
                }

                value = date == DateOnly.FromDateTime(parsed[0].FirstLocal) && request.FirstSequence is { } first
                    ? first - 1
                    : sequences.DefaultIfEmpty(0).Max();
            }

            last[key] = ++value;
            return value;
        }

        var slips = new List<PlannedSlip>(parsed.Count);
        foreach (var row in parsed.OrderBy(s => s.FirstLocal))
        {
            var date = DateOnly.FromDateTime(row.FirstLocal);
            var firstUtc = ToUtc(row.FirstLocal, zone.TimeZone);
            var secondUtc = ToUtc(row.SecondLocal, zone.TimeZone);
            if (secondUtc > _recorder.Now)
            {
                throw new DomainException("import.future", $"Row {row.Line}: the time is in the future.");
            }

            slips.Add(new PlannedSlip(row, Format(date, Next(date)), firstUtc, secondUtc));
        }

        var later = mine.Where(t => LocalDate(t) > request.To).OrderBy(t => t.CreatedAtUtc).ThenBy(t => SequenceOf(t)).ToList();
        var renumbered = new List<(WeighmentTransaction Slip, string Number)>();
        if (request.RenumberLaterSlips)
        {
            foreach (var slip in later)
            {
                var date = LocalDate(slip);
                var number = Format(date, Next(date));
                if (number != slip.SlipNumber)
                {
                    renumbered.Add((slip, number));
                }
            }
        }

        var moving = renumbered.Select(r => r.Slip.Id).ToHashSet();
        var taken = kept.Where(t => !moving.Contains(t.Id)).Select(t => t.SlipNumber).ToHashSet(StringComparer.Ordinal);
        var clashes = slips.Select(s => s.Number).Concat(renumbered.Select(r => r.Number)).Where(taken.Contains).ToList();
        if (clashes.Count > 0)
        {
            throw new DomainException(
                "import.number_clash",
                string.Create(CultureInfo.InvariantCulture, $"{clashes.Count} slip number(s) are already used by slips outside these days, for example {clashes[0]}. Turn on 'renumber later slips' or enter another first number."));
        }

        var days = slips.Select(s => DateOnly.FromDateTime(s.Row.FirstLocal)).Distinct().Order()
            .Select(date =>
            {
                var gone = removed.Where(t => LocalDate(t) == date).ToList();
                var added = slips.Where(s => DateOnly.FromDateTime(s.Row.FirstLocal) == date).ToList();
                return new SlipImportDay(
                    date,
                    gone.Count,
                    gone.Where(t => t.Status != WeighmentStatus.Cancelled).Sum(t => t.NetWeight?.Kilograms ?? 0),
                    added.Count,
                    added.Sum(s => Math.Abs(s.Row.FirstKg - s.Row.SecondKg)));
            })
            .ToList();

        var preview = new SlipImportPreview(
            days,
            slips[0].Number,
            slips[^1].Number,
            removed.Count(t => t.Status == WeighmentStatus.Open),
            renumbered.Count,
            await NewMastersAsync(slips, cancellationToken).ConfigureAwait(false),
            Backup(removed, renumbered),
            CleanupSql(clientId, removed));
        return new Plan(preview, slips, removed, renumbered, last, request.RenumberLaterSlips);
    }

    private static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone), TimeSpan.Zero);

    // ---------------- masters ----------------
    private async Task<IReadOnlyList<string>> NewMastersAsync(IReadOnlyList<PlannedSlip> slips, CancellationToken cancellationToken)
    {
        var clientId = _session.ClientId;
        var materials = Names((await _masters.ListMaterialsAsync(clientId, cancellationToken).ConfigureAwait(false)).Select(m => m.Name));
        var parties = Names((await _masters.ListPartiesAsync(clientId, cancellationToken).ConfigureAwait(false)).Select(p => p.Name));
        var vehicles = (await _masters.ListVehiclesAsync(clientId, cancellationToken).ConfigureAwait(false)).Select(v => v.Number.Value).ToHashSet(StringComparer.Ordinal);

        var missing = new List<string>();
        missing.AddRange(slips.Select(s => s.Row.MaterialName).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !materials.Contains(n)).Select(n => "Waste type: " + n));
        missing.AddRange(slips.Select(s => s.Row.PartyName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !parties.Contains(n)).Select(n => "Supplier: " + n));
        missing.AddRange(slips.Select(s => s.Row.Vehicle.Value).Distinct().Where(n => !vehicles.Contains(n)).Select(n => "Vehicle: " + n));
        return missing;

        static HashSet<string> Names(IEnumerable<string> names) => names.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<MasterIds> EnsureMastersAsync(IReadOnlyList<PlannedSlip> slips, CancellationToken cancellationToken)
    {
        var clientId = _session.ClientId;
        var siteId = _session.SiteId;

        var materials = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var knownMaterials = await _masters.ListMaterialsAsync(clientId, cancellationToken).ConfigureAwait(false);
        var materialCodes = knownMaterials.Select(m => m.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in slips.Select(s => s.Row.MaterialName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var match = knownMaterials.Where(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.IsAvailableAt(siteId)).FirstOrDefault();
            materials[name] = match?.Id
                ?? (await _materials.CreateMaterialAsync(new MaterialInput(UniqueCode(name, materialCodes), name, null, []), cancellationToken).ConfigureAwait(false)).Id;
        }

        var parties = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var knownParties = await _masters.ListPartiesAsync(clientId, cancellationToken).ConfigureAwait(false);
        var partyCodes = knownParties.Select(p => p.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in slips.Select(s => s.Row.PartyName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var match = knownParties.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.IsAvailableAt(siteId)).FirstOrDefault();
            parties[name] = match?.Id
                ?? (await _materials.CreatePartyAsync(new PartyInput(UniqueCode(name, partyCodes), name, PartyRoles.Supplier, null, null, null, []), cancellationToken).ConfigureAwait(false)).Id;
        }

        var vehicles = (await _masters.ListVehiclesAsync(clientId, cancellationToken).ConfigureAwait(false))
            .ToDictionary(v => v.Number.Value, v => (Guid?)v.Id, StringComparer.Ordinal);
        var types = (await _fleet.ListVehicleTypesAsync(false, cancellationToken).ConfigureAwait(false)).ToList();
        var typeCodes = types.Select(t => t.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in slips.Select(s => s.Row).DistinctBy(r => r.Vehicle.Value))
        {
            if (vehicles.ContainsKey(row.Vehicle.Value))
            {
                continue;
            }

            var typeName = row.VehicleTypeName.Length == 0 ? "General" : row.VehicleTypeName;
            var type = types.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase));
            if (type is null)
            {
                type = await _fleet.SaveVehicleTypeAsync(null, 0, UniqueCode(typeName, typeCodes), typeName, null, cancellationToken).ConfigureAwait(false);
                types.Add(type);
            }

            var saved = await _fleet.SaveVehicleAsync(null, 0, new VehicleInput(row.Vehicle.Value, type.Id, null, null, null, null), cancellationToken).ConfigureAwait(false);
            vehicles[row.Vehicle.Value] = saved.Id;
        }

        return new MasterIds(materials, parties, vehicles);
    }

    private static string UniqueCode(string name, HashSet<string> taken)
    {
        var baseCode = CodeSuggester.FromName(name, MasterRecord.CodeMaxLength - 3, allowDashes: true);
        if (baseCode.Length == 0)
        {
            baseCode = "ITEM";
        }

        var code = baseCode;
        for (var n = 2; !taken.Add(code); n++)
        {
            code = baseCode + n.ToString(CultureInfo.InvariantCulture);
        }

        return code;
    }

    // ---------------- safety copies ----------------
    private static readonly string[] BackupHeadings = ["Action", "Slip", "New slip", "Vehicle", "Gross kg", "Tare kg", "First (UTC)", "Id"];

    private static string Backup(List<WeighmentTransaction> removed, IReadOnlyList<(WeighmentTransaction Slip, string Number)> renumbered)
    {
        var rows = new List<IReadOnlyList<string>> { BackupHeadings };
        rows.AddRange(removed.Select(t => Line("Removed", t, string.Empty)));
        rows.AddRange(renumbered.Select(r => Line("Renumbered", r.Slip, r.Number)));
        return TabularFile.WriteCsv(rows);

        static IReadOnlyList<string> Line(string action, WeighmentTransaction t, string newNumber) =>
        [
            action,
            t.SlipNumber,
            newNumber,
            t.VehicleNumber.Value,
            t.GrossReading?.Weight.Kilograms.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            t.TareReading?.Weight.Kilograms.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            t.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            t.Id.ToString(),
        ];
    }

    private static string CleanupSql(Guid clientId, List<WeighmentTransaction> removed)
    {
        if (removed.Count == 0)
        {
            return string.Empty;
        }

        var sql = new StringBuilder();
        sql.AppendLine("-- Run in the Supabase SQL Editor after the import. Removes the cloud copies of the replaced slips.");
        sql.Append(CultureInfo.InvariantCulture, $"select w360.purge_weighment('{clientId}', id) from unnest(array[").AppendLine();
        sql.AppendJoin(",\n", removed.Select(t => string.Create(CultureInfo.InvariantCulture, $"    '{t.Id}'"))).AppendLine();
        sql.AppendLine("]::uuid[]) as id;");
        return sql.ToString();
    }

    private static string Snapshot(WeighmentTransaction t) =>
        ChangeRecorder.Snapshot(new
        {
            t.SlipNumber,
            Status = t.Status.ToString(),
            VehicleNumber = t.VehicleNumber.Value,
            t.MaterialId,
            t.PartyId,
            GrossKg = t.GrossReading?.Weight.Kilograms,
            TareKg = t.TareReading?.Weight.Kilograms,
            t.CreatedAtUtc,
            t.Revision,
        });

    [GeneratedRegex("[0-9]+$")]
    private static partial Regex TrailingDigits();

    private sealed record PlannedSlip(SheetSlip Row, string Number, DateTimeOffset FirstUtc, DateTimeOffset SecondUtc);

    private sealed record MasterIds(Dictionary<string, Guid> Materials, Dictionary<string, Guid> Parties, Dictionary<string, Guid?> Vehicles);

    private sealed record Plan(
        SlipImportPreview Preview,
        IReadOnlyList<PlannedSlip> Slips,
        IReadOnlyList<WeighmentTransaction> Removed,
        IReadOnlyList<(WeighmentTransaction Slip, string Number)> Renumbered,
        IReadOnlyDictionary<string, long> LastSequences,
        bool RenumberedLater);
}
