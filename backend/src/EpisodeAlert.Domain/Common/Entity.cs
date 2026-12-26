namespace EpisodeAlert.Domain.Common;

/// <summary>Base type for entities identified by a time-ordered UUID (v7).</summary>
public abstract class Entity
{
    public Guid Id { get; protected set; } = Guid.CreateVersion7();
}

/// <summary>Thrown when a domain invariant is violated.</summary>
public sealed class DomainException(string message) : Exception(message);

