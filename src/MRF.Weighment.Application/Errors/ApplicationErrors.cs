using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Errors;

public sealed class AccessDeniedException : Exception
{
    public AccessDeniedException(Permission permission)
        : base($"You do not have permission to perform this action ({permission}).")
    {
        Permission = permission;
    }

    public AccessDeniedException()
        : base("You do not have permission to perform this action.")
    {
    }

    public AccessDeniedException(string message)
        : base(message)
    {
    }

    public AccessDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public Permission? Permission { get; }
}

/// <summary>Also used for records of another client or site, so their existence is not revealed.</summary>
public sealed class NotFoundException : Exception
{
    public NotFoundException(string entityType, Guid id)
        : base($"{entityType} {id} was not found.")
    {
    }

    public NotFoundException()
    {
    }

    public NotFoundException(string message)
        : base(message)
    {
    }

    public NotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The record changed since the caller loaded it.</summary>
public sealed class ConcurrencyException : Exception
{
    public ConcurrencyException(string entityType, Guid id, int expectedRevision, int actualRevision)
        : base($"{entityType} {id} was changed by someone else (expected revision {expectedRevision}, found {actualRevision}). Reload and try again.")
    {
    }

    public ConcurrencyException()
    {
    }

    public ConcurrencyException(string message)
        : base(message)
    {
    }

    public ConcurrencyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
