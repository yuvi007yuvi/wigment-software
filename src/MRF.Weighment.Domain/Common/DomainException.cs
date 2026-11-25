namespace MRF.Weighment.Domain.Common;

/// <summary>
/// Raised when a business invariant is violated. <see cref="Code"/> is a stable,
/// machine-readable identifier the UI and cloud API can map to localized messages.
/// </summary>
public sealed class DomainException : Exception
{
    public DomainException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public DomainException()
        : this("domain.error", "A business rule was violated.")
    {
    }

    public DomainException(string message)
        : this("domain.error", message)
    {
    }

    public DomainException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = "domain.error";
    }

    public string Code { get; }
}
