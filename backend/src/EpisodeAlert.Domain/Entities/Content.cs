using EpisodeAlert.Domain.Common;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Entities;

public class Show : Entity
{
    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public string? Overview { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public ShowType ShowType { get; set; }
    public string? Status { get; set; }
    public DateOnly? FirstAirDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? OriginalLanguage { get; set; }
    public string? OriginCountry { get; set; }
    public string? Network { get; set; }
    public List<string> Genres { get; set; } = [];
    public double? Popularity { get; set; }
    public DataOrigin DataOrigin { get; set; } = DataOrigin.Provider;
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<ShowExternalId> ExternalIds { get; set; } = [];
    public List<Season> Seasons { get; set; } = [];
    public List<Episode> Episodes { get; set; } = [];

    public string? GetExternalId(ProviderKind provider) =>
        ExternalIds.FirstOrDefault(e => e.Provider == provider)?.ExternalId;

    /// <summary>Attaches an external id if it is not already present. Returns true when added.</summary>
    public bool AddExternalId(ProviderKind provider, string externalId)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return false;
        if (ExternalIds.Any(e => e.Provider == provider)) return false;
        ExternalIds.Add(new ShowExternalId { ShowId = Id, Provider = provider, ExternalId = externalId.Trim() });
        return true;
    }
}

public class ShowExternalId : Entity
{
    public Guid ShowId { get; set; }
    public ProviderKind Provider { get; set; }
    public string ExternalId { get; set; } = string.Empty;
    public Show? Show { get; set; }
}

public class Season : Entity
{
    public Guid ShowId { get; set; }
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public DateOnly? AirDate { get; set; }
    public Show? Show { get; set; }
    public List<Episode> Episodes { get; set; } = [];
}

public class Episode : Entity
{
    public Guid ShowId { get; set; }
    public Guid SeasonId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public int? Runtime { get; set; }
    public DateOnly? AirDate { get; set; }
    public Show? Show { get; set; }
    public Season? Season { get; set; }
    public List<EpisodeRelease> Releases { get; set; } = [];
    public List<EpisodeSourceObservation> Observations { get; set; } = [];
}

/// <summary>Provenance record: what a provider said about an episode's release at a point in time.</summary>
public class EpisodeSourceObservation : Entity
{
    public Guid EpisodeId { get; set; }
    public ProviderKind Provider { get; set; }
    public DateTimeOffset? SourceReleaseAt { get; set; }
    public DateOnly? SourceReleaseDate { get; set; }
    public string? SourceStatus { get; set; }
    public string? RawDataReference { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
}

public class StreamingPlatform : Entity
{
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string? LogoPath { get; set; }
    public string? WebsiteUrl { get; set; }
    public int? TmdbProviderId { get; set; }

    public static string Normalize(string name) =>
        new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray())
            .Replace("plus", "+", StringComparison.Ordinal);
}

/// <summary>Regional streaming availability of a show. Independent of release schedules.</summary>
public class PlatformAvailability : Entity
{
    public Guid ShowId { get; set; }
    public Guid StreamingPlatformId { get; set; }
    public string CountryCode { get; set; } = string.Empty;
    public AvailabilityType AvailabilityType { get; set; }
    public DateTimeOffset LastCheckedAt { get; set; }
    public StreamingPlatform? StreamingPlatform { get; set; }
    public Show? Show { get; set; }
}

