using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Tenancy;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.LocalDatabase;

/// <summary>
/// The local SQLite database of one installation.
///
/// Storage conventions:
/// - Timestamps are stored as UTC ticks (INTEGER) so they sort and compare correctly in SQLite.
/// - Weights are stored as whole grams (INTEGER), never as floating point.
/// - Enums are stored by name, so reordering an enum can never reinterpret stored data.
/// - Table and column names are snake_case, matching the cloud PostgreSQL schema.
/// </summary>
public sealed class WeighmentDbContext : DbContext
{

    public WeighmentDbContext(DbContextOptions<WeighmentDbContext> options)
        : base(options)
    {
    }

    public DbSet<Client> Clients => Set<Client>();

    public DbSet<Site> Sites => Set<Site>();

    public DbSet<Installation> Installations => Set<Installation>();

    public DbSet<User> Users => Set<User>();

    public DbSet<WeighmentTransaction> WeighmentTransactions => Set<WeighmentTransaction>();

    public DbSet<Material> Materials => Set<Material>();

    public DbSet<Party> Parties => Set<Party>();

    public DbSet<VehicleType> VehicleTypes => Set<VehicleType>();

    public DbSet<Vehicle> Vehicles => Set<Vehicle>();

    public DbSet<Source> Sources => Set<Source>();

    public DbSet<Destination> Destinations => Set<Destination>();

    public DbSet<SlipCounter> SlipCounters => Set<SlipCounter>();

    public DbSet<SlipPrint> SlipPrints => Set<SlipPrint>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<SyncOutboxItem> SyncOutbox => Set<SyncOutboxItem>();

    public DbSet<ConfigurationProfileRecord> ConfigurationProfiles => Set<ConfigurationProfileRecord>();

    public DbSet<LocalInstallationRecord> LocalInstallation => Set<LocalInstallationRecord>();

    public DbSet<SyncStatusRecord> SyncStatus => Set<SyncStatusRecord>();

    public DbSet<SyncConflictRecord> SyncConflicts => Set<SyncConflictRecord>();

    public DbSet<SyncDeliveryRecord> SyncDeliveries => Set<SyncDeliveryRecord>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        GuardImmutableRecords();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        GuardImmutableRecords();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();
        configurationBuilder.Properties<Weight>().HaveConversion<WeightGramsConverter>();

        configurationBuilder.Properties<ClientStatus>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<LicenseStatus>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<InstallationStatus>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<UserRole>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<WeighmentDirection>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<WeighmentSequence>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<WeighmentStatus>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<WeightCaptureMode>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<AuditAction>().HaveConversion<string>().HaveMaxLength(64);
        configurationBuilder.Properties<SyncOperation>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<WeighmentMethod>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureClient(modelBuilder);
        ConfigureSite(modelBuilder);
        ConfigureInstallation(modelBuilder);
        ConfigureUser(modelBuilder);
        ConfigureMasters(modelBuilder);
        ConfigureWeighment(modelBuilder);
        ConfigureSupportTables(modelBuilder);
        ApplySnakeCaseNames(modelBuilder);
    }

    private static void ConfigureClient(ModelBuilder modelBuilder)
    {
        var b = modelBuilder.Entity<Client>();
        b.ToTable("clients");
        b.HasKey(c => c.Id);
        b.Ignore(c => c.ClientId);
        b.Property(c => c.Code).HasMaxLength(Client.CodeMaxLength).IsRequired();
        b.HasIndex(c => c.Code).IsUnique();
        b.Property(c => c.Name).HasMaxLength(200).IsRequired();
        b.Property(c => c.Revision).IsConcurrencyToken();
        b.Property(c => c.Logo).HasConversion(
            new ValueConverter<ClientLogo?, byte[]?>(
                logo => logo == null ? null : logo.Content.ToArray(),
                bytes => bytes == null ? null : ClientLogo.FromBytes(bytes)));
        b.OwnsOne(c => c.Address, OwnAddress);
        b.OwnsOne(c => c.Contact, o =>
        {
            o.Property(x => x.ContactPerson).HasMaxLength(100);
            o.Property(x => x.Phone).HasMaxLength(40);
            o.Property(x => x.Email).HasMaxLength(200);
        });
        b.OwnsOne(c => c.License);
        b.Navigation(c => c.Address).IsRequired();
        b.Navigation(c => c.Contact).IsRequired();
        b.Navigation(c => c.License).IsRequired();
    }

    private static void ConfigureSite(ModelBuilder modelBuilder)
    {
        var b = modelBuilder.Entity<Site>();
        b.ToTable("sites");
        b.HasKey(s => s.Id);
        b.Ignore(s => s.SiteId);
        b.Ignore(s => s.TimeZone);
        b.Property(s => s.Code).HasMaxLength(Site.CodeMaxLength).IsRequired();
        b.Property(s => s.Name).HasMaxLength(200).IsRequired();
        b.Property(s => s.TimeZoneId).HasMaxLength(100).IsRequired();
        b.Property(s => s.Revision).IsConcurrencyToken();
        b.HasIndex(s => new { s.ClientId, s.Code }).IsUnique();
        b.HasOne<Client>().WithMany().HasForeignKey(s => s.ClientId).OnDelete(DeleteBehavior.Restrict);
        b.OwnsOne(s => s.Address, OwnAddress);
        b.Navigation(s => s.Address).IsRequired();
    }

    private static void ConfigureInstallation(ModelBuilder modelBuilder)
    {
        var b = modelBuilder.Entity<Installation>();
        b.ToTable("installations");
        b.HasKey(i => i.Id);
        b.Property(i => i.Code).HasMaxLength(Installation.CodeMaxLength).IsRequired();
        b.Property(i => i.MachineName).HasMaxLength(100).IsRequired();
        b.Property(i => i.Revision).IsConcurrencyToken();
        b.HasIndex(i => new { i.SiteId, i.Code }).IsUnique();
        b.HasOne<Site>().WithMany().HasForeignKey(i => i.SiteId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureUser(ModelBuilder modelBuilder)
    {
        var b = modelBuilder.Entity<User>();
        b.ToTable("users");
        b.HasKey(u => u.Id);
        b.Property(u => u.Username).HasMaxLength(User.UsernameMaxLength).IsRequired();
        b.Property(u => u.DisplayName).HasMaxLength(100).IsRequired();
        b.Property(u => u.PasswordHash).HasMaxLength(200).IsRequired();
        b.Property(u => u.Revision).IsConcurrencyToken();
        b.Property(u => u.CustomRoleId).HasColumnName("custom_role_id");
        b.HasIndex(u => new { u.ClientId, u.Username }).IsUnique();
        b.HasOne<Client>().WithMany().HasForeignKey(u => u.ClientId).OnDelete(DeleteBehavior.Restrict);
        b.Property(u => u.SiteIds)
            .HasConversion(GuidListConverter, GuidListComparer)
            .HasColumnName("site_ids")
            .IsRequired();
    }

    /// <summary>Site restriction lists are stored as comma-separated UUIDs (empty = all sites).</summary>
    private static readonly ValueConverter<IReadOnlyList<Guid>, string> GuidListConverter = new(
        ids => string.Join(',', ids),
        text => ParseGuids(text));

    private static readonly ValueComparer<IReadOnlyList<Guid>> GuidListComparer = new(
        (a, c) => a!.SequenceEqual(c!),
        v => v.Aggregate(0, (h, g) => HashCode.Combine(h, g)),
        v => v.ToArray());

    private static void ConfigureMasters(ModelBuilder modelBuilder)
    {
        var material = modelBuilder.Entity<Material>();
        material.ToTable("materials");
        material.HasKey(m => m.Id);
        material.Property(m => m.Code).HasMaxLength(MasterRecord.CodeMaxLength).IsRequired();
        material.Property(m => m.Name).HasMaxLength(200).IsRequired();
        material.Property(m => m.Category).HasMaxLength(100);
        material.Property(m => m.Revision).IsConcurrencyToken();
        material.Property(m => m.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        material.HasIndex(m => new { m.ClientId, m.Code }).IsUnique();
        material.HasOne<Client>().WithMany().HasForeignKey(m => m.ClientId).OnDelete(DeleteBehavior.Restrict);

        var party = modelBuilder.Entity<Party>();
        party.ToTable("parties");
        party.HasKey(p => p.Id);
        party.Property(p => p.Code).HasMaxLength(MasterRecord.CodeMaxLength).IsRequired();
        party.Property(p => p.Name).HasMaxLength(200).IsRequired();
        party.Property(p => p.Roles).HasConversion<string>().HasMaxLength(32);
        party.Property(p => p.Phone).HasMaxLength(40);
        party.Property(p => p.Address).HasMaxLength(500);
        party.Property(p => p.TaxId).HasMaxLength(50);
        party.Property(p => p.Revision).IsConcurrencyToken();
        party.Property(p => p.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        party.HasIndex(p => new { p.ClientId, p.Code }).IsUnique();
        party.HasOne<Client>().WithMany().HasForeignKey(p => p.ClientId).OnDelete(DeleteBehavior.Restrict);

        var type = modelBuilder.Entity<VehicleType>();
        type.ToTable("vehicle_types");
        type.HasKey(t => t.Id);
        type.Property(t => t.Code).HasMaxLength(MasterRecord.CodeMaxLength).IsRequired();
        type.Property(t => t.Name).HasMaxLength(200).IsRequired();
        type.Property(t => t.Revision).IsConcurrencyToken();
        type.Property(t => t.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        type.HasIndex(t => new { t.ClientId, t.Code }).IsUnique();
        type.HasOne<Client>().WithMany().HasForeignKey(t => t.ClientId).OnDelete(DeleteBehavior.Restrict);

        var vehicle = modelBuilder.Entity<Vehicle>();
        vehicle.ToTable("vehicles");
        vehicle.HasKey(v => v.Id);
        vehicle.Property(v => v.Number)
            .HasConversion(v => v.Value, s => VehicleNumber.Parse(s))
            .HasMaxLength(VehicleNumber.MaxLength)
            .HasColumnName("vehicle_number")
            .IsRequired();
        vehicle.Property(v => v.DriverName).HasMaxLength(100);
        vehicle.Property(v => v.DriverMobile).HasMaxLength(40);
        vehicle.Property(v => v.Owner).HasMaxLength(200);
        vehicle.Property(v => v.Revision).IsConcurrencyToken();
        vehicle.Property(v => v.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        vehicle.HasIndex(v => new { v.ClientId, v.Number }).IsUnique();
        vehicle.HasOne<Client>().WithMany().HasForeignKey(v => v.ClientId).OnDelete(DeleteBehavior.Restrict);
        vehicle.HasOne<VehicleType>().WithMany().HasForeignKey(v => v.VehicleTypeId).OnDelete(DeleteBehavior.Restrict);
        vehicle.HasOne<Material>().WithMany().HasForeignKey(v => v.DefaultMaterialId).OnDelete(DeleteBehavior.SetNull);

        var source = modelBuilder.Entity<Source>();
        source.ToTable("sources");
        source.HasKey(s => s.Id);
        source.Property(s => s.Code).HasMaxLength(MasterRecord.CodeMaxLength).IsRequired();
        source.Property(s => s.Name).HasMaxLength(200).IsRequired();
        source.Property(s => s.Location).HasMaxLength(200);
        source.Property(s => s.Revision).IsConcurrencyToken();
        source.Property(s => s.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        source.HasIndex(s => new { s.ClientId, s.Code }).IsUnique();
        source.HasOne<Client>().WithMany().HasForeignKey(s => s.ClientId).OnDelete(DeleteBehavior.Restrict);

        var destination = modelBuilder.Entity<Destination>();
        destination.ToTable("destinations");
        destination.HasKey(d => d.Id);
        destination.Property(d => d.Code).HasMaxLength(MasterRecord.CodeMaxLength).IsRequired();
        destination.Property(d => d.Name).HasMaxLength(200).IsRequired();
        destination.Property(d => d.Location).HasMaxLength(200);
        destination.Property(d => d.Revision).IsConcurrencyToken();
        destination.Property(d => d.SiteIds).HasConversion(GuidListConverter, GuidListComparer).IsRequired();
        destination.HasIndex(d => new { d.ClientId, d.Code }).IsUnique();
        destination.HasOne<Client>().WithMany().HasForeignKey(d => d.ClientId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureWeighment(ModelBuilder modelBuilder)
    {
        var b = modelBuilder.Entity<WeighmentTransaction>();
        b.ToTable("weighment_transactions");
        b.HasKey(t => t.Id);
        b.Ignore(t => t.GrossReading);
        b.Ignore(t => t.TareReading);
        b.Ignore(t => t.NetWeight);
        b.Property(t => t.SlipNumber).HasMaxLength(64).IsRequired();
        b.Property(t => t.VehicleNumber)
            .HasConversion(v => v.Value, s => VehicleNumber.Parse(s))
            .HasMaxLength(VehicleNumber.MaxLength)
            .IsRequired();
        b.Property(t => t.DriverName).HasMaxLength(100);
        b.Property(t => t.DriverMobile).HasMaxLength(40);
        b.Property(t => t.Remarks).HasMaxLength(500);
        b.Property(t => t.CancellationReason).HasMaxLength(500);
        b.Property(t => t.Revision).IsConcurrencyToken();

        b.OwnsOne(t => t.FirstReading, r => OwnReading(r, "first"));
        b.Navigation(t => t.FirstReading).IsRequired();
        b.OwnsOne(t => t.SecondReading, r => OwnReading(r, "second"));

        b.HasIndex(t => new { t.ClientId, t.SiteId, t.SlipNumber }).IsUnique();
        b.HasIndex(t => new { t.ClientId, t.SiteId, t.Status, t.VehicleNumber });
        b.HasIndex(t => new { t.ClientId, t.SiteId, t.CreatedAtUtc });
        b.Property(t => t.Method).HasDefaultValue(WeighmentMethod.TwoPass).HasSentinel(WeighmentMethod.TwoPass);

        // vehicle_id / source_id / destination_id deliberately have no database FK: adding an FK
        // to this table forces a SQLite table rebuild (which drops its protective triggers).
        // The service validates the references instead.
        b.HasIndex(t => t.VehicleId);
        b.HasOne<Site>().WithMany().HasForeignKey(t => t.SiteId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Material>().WithMany().HasForeignKey(t => t.MaterialId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Party>().WithMany().HasForeignKey(t => t.PartyId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void ConfigureSupportTables(ModelBuilder modelBuilder)
    {
        var counter = modelBuilder.Entity<SlipCounter>();
        counter.ToTable("slip_counters");
        counter.HasKey(c => c.Id);
        counter.Property(c => c.PeriodKey).HasMaxLength(16).IsRequired();
        counter.Property(c => c.LastValue).IsConcurrencyToken();
        counter.HasIndex(c => new { c.SiteId, c.InstallationId, c.PeriodKey }).IsUnique();

        var print = modelBuilder.Entity<SlipPrint>();
        print.ToTable("slip_prints");
        print.HasKey(p => p.Id);
        print.Ignore(p => p.IsDuplicate);
        print.Property(p => p.Output).HasConversion<string>().HasMaxLength(16);
        print.Property(p => p.PrinterName).HasMaxLength(200);
        print.HasIndex(p => new { p.WeighmentId, p.PrintNumber }).IsUnique();
        print.HasOne<WeighmentTransaction>().WithMany().HasForeignKey(p => p.WeighmentId).OnDelete(DeleteBehavior.Restrict);

        var audit = modelBuilder.Entity<AuditEntry>();
        audit.ToTable("audit_entries");
        audit.HasKey(a => a.Id);
        audit.Property(a => a.EntityType).HasMaxLength(64).IsRequired();
        audit.Property(a => a.Reason).HasMaxLength(500);
        audit.HasIndex(a => new { a.ClientId, a.OccurredAtUtc });
        audit.HasIndex(a => new { a.EntityType, a.EntityId });

        var outbox = modelBuilder.Entity<SyncOutboxItem>();
        outbox.ToTable("sync_outbox");
        outbox.HasKey(o => o.Id);
        outbox.Property(o => o.EntityType).HasMaxLength(64).IsRequired();
        outbox.HasIndex(o => o.EnqueuedAtUtc);
        outbox.HasIndex(o => new { o.EntityType, o.EntityId });

        // Delivery state lives beside the outbox, which stays an unchanged, immutable record.
        var deliveries = modelBuilder.Entity<SyncDeliveryRecord>();
        deliveries.ToTable("sync_deliveries");
        deliveries.HasKey(d => d.OutboxId);
        deliveries.Property(d => d.OutboxId).ValueGeneratedNever();
        deliveries.Property(d => d.LastError).HasMaxLength(500);
        deliveries.HasIndex(d => d.NextAttemptAtUtc);
        deliveries.HasOne<SyncOutboxItem>().WithOne().HasForeignKey<SyncDeliveryRecord>(d => d.OutboxId).OnDelete(DeleteBehavior.Cascade);

        var syncStatus = modelBuilder.Entity<SyncStatusRecord>();
        syncStatus.ToTable("sync_status", t => t.HasCheckConstraint("ck_sync_status_singleton", "id = 1"));
        syncStatus.HasKey(s => s.Id);
        syncStatus.Property(s => s.Id).ValueGeneratedNever();
        syncStatus.Property(s => s.LastError).HasMaxLength(500);

        var conflicts = modelBuilder.Entity<SyncConflictRecord>();
        conflicts.ToTable("sync_conflicts");
        conflicts.HasKey(c => c.Id);
        conflicts.Property(c => c.EntityType).HasMaxLength(64).IsRequired();
        conflicts.Property(c => c.Detail).HasMaxLength(500);

        var config = modelBuilder.Entity<ConfigurationProfileRecord>();
        config.ToTable("configuration_profiles");
        config.HasKey(c => c.ClientId);
        config.Property(c => c.Json).IsRequired();
        config.Property(c => c.Revision).IsConcurrencyToken();
        config.HasOne<Client>().WithMany().HasForeignKey(c => c.ClientId).OnDelete(DeleteBehavior.Restrict);

        var local = modelBuilder.Entity<LocalInstallationRecord>();
        local.ToTable("local_installation", t => t.HasCheckConstraint("ck_local_installation_singleton", "id = 1"));
        local.HasKey(l => l.Id);
        local.Property(l => l.Id).ValueGeneratedNever();
    }

    private static void OwnAddress<TOwner>(OwnedNavigationBuilder<TOwner, PostalAddress> o)
        where TOwner : class
    {
        o.Property(x => x.Line1).HasMaxLength(200).IsRequired();
        o.Property(x => x.Line2).HasMaxLength(200);
        o.Property(x => x.City).HasMaxLength(100).IsRequired();
        o.Property(x => x.State).HasMaxLength(100);
        o.Property(x => x.PostalCode).HasMaxLength(20);
        o.Property(x => x.Country).HasMaxLength(100).IsRequired();
    }

    private static void OwnReading(OwnedNavigationBuilder<WeighmentTransaction, WeightReading> r, string prefix)
    {
        r.Property(x => x.Weight).HasColumnName($"{prefix}_weight_g");
        r.Property(x => x.CapturedAtUtc).HasColumnName($"{prefix}_captured_at_utc");
        r.Property(x => x.Mode).HasColumnName($"{prefix}_capture_mode");
        r.Property(x => x.CapturedByUserId).HasColumnName($"{prefix}_captured_by_user_id");
        r.Property(x => x.WasStable).HasColumnName($"{prefix}_was_stable");
    }

    private static Guid[] ParseGuids(string text) =>
        string.IsNullOrEmpty(text) ? [] : text.Split(',').Select(Guid.Parse).ToArray();

    private static void ApplySnakeCaseNames(ModelBuilder modelBuilder)
    {
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            if (entity.IsOwned())
            {
                // Owned types share the owner's row: rename their own columns, but leave the shared
                // key (mapped onto the owner's "id" column) and constraint names to the owner.
                // Prefix with the navigation name ("address_line1", "license_status") so owned
                // columns can never collide with the owner's columns.
                var prefix = ToSnakeCase(entity.FindOwnership()!.PrincipalToDependent!.Name);
                foreach (var property in entity.GetProperties().Where(p => !p.IsPrimaryKey()))
                {
                    if (property.FindAnnotation(Microsoft.EntityFrameworkCore.Metadata.RelationalAnnotationNames.ColumnName) is null)
                    {
                        property.SetColumnName(prefix + "_" + ToSnakeCase(property.Name));
                    }
                }

                continue;
            }

            foreach (var property in entity.GetProperties())
            {
                // Keep explicit names (e.g. reading columns); convert defaults such as "Address_Line1".
                if (property.FindAnnotation(Microsoft.EntityFrameworkCore.Metadata.RelationalAnnotationNames.ColumnName) is null)
                {
                    property.SetColumnName(ToSnakeCase(property.GetColumnName()));
                }
            }

            foreach (var key in entity.GetKeys())
            {
                key.SetName(ToSnakeCase(key.GetName()!));
            }

            foreach (var fk in entity.GetForeignKeys())
            {
                fk.SetConstraintName(ToSnakeCase(fk.GetConstraintName()!));
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName()!));
            }
        }
    }

    internal static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var previous = i > 0 ? name[i - 1] : '_';
                var next = i + 1 < name.Length ? name[i + 1] : '_';
                if (i > 0 && previous != '_' && (char.IsLower(previous) || char.IsDigit(previous) || char.IsLower(next)))
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private void GuardImmutableRecords()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case AuditEntry when entry.State is EntityState.Modified or EntityState.Deleted:
                    throw new InvalidOperationException("Audit entries are append-only and cannot be modified or deleted.");
                case WeighmentTransaction when entry.State == EntityState.Deleted:
                    throw new InvalidOperationException("Weighment transactions cannot be deleted; cancel them instead.");
                case SlipPrint when entry.State is EntityState.Modified or EntityState.Deleted:
                    throw new InvalidOperationException("Slip print records are append-only.");
            }
        }
    }

    private sealed class UtcTicksConverter : ValueConverter<DateTimeOffset, long>
    {
        public UtcTicksConverter()
            : base(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero))
        {
        }
    }

    private sealed class WeightGramsConverter : ValueConverter<Weight, long>
    {
        public WeightGramsConverter()
            : base(v => v.Grams, v => Weight.FromGrams(v))
        {
        }
    }
}

/// <summary>A client's configuration profile, stored as its canonical JSON document.</summary>
public sealed class ConfigurationProfileRecord
{
    public Guid ClientId { get; set; }

    public int Revision { get; set; }

    public string Json { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>Single row (id = 1) holding which client/site/installation this database belongs to.</summary>
public sealed class LocalInstallationRecord
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public Guid ClientId { get; set; }

    public Guid SiteId { get; set; }

    public Guid InstallationId { get; set; }

    public DateTimeOffset ProvisionedAtUtc { get; set; }
}
