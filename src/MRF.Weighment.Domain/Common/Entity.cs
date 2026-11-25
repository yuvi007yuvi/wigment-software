namespace MRF.Weighment.Domain.Common;

/// <summary>
/// Base for all persisted entities. Ids are client-generated UUIDs (v7, time-ordered)
/// so records can be created offline without relying on a cloud-issued identifier.
/// </summary>
public abstract class Entity
{
    protected Entity(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new DomainException("entity.id_empty", "Entity id must not be empty.");
        }

        Id = id;
    }

    // Required by ORM materialization.
    protected Entity()
    {
    }

    public Guid Id { get; private set; }

    public static Guid NewId() => Guid.CreateVersion7();
}
