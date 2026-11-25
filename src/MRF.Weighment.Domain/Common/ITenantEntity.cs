namespace MRF.Weighment.Domain.Common;

/// <summary>Every record owned by a client carries its ClientId (tenant key).</summary>
public interface ITenantEntity
{
    Guid ClientId { get; }
}

/// <summary>Records that belong to a specific MRF site of a client.</summary>
public interface ISiteEntity : ITenantEntity
{
    Guid SiteId { get; }
}
