using System.Collections.Immutable;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.ClientConfiguration;

/// <summary>
/// A role defined by the client. <see cref="Tier"/> (Operator or Supervisor) places it in the
/// hierarchy, so "cannot manage or assign a role above your own" keeps working.
/// </summary>
public sealed record CustomRole(Guid Id, string Name, UserRole Tier, ImmutableArray<Permission> Permissions);
