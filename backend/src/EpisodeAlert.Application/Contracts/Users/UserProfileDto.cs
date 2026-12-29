namespace EpisodeAlert.Application.Contracts;

public sealed record UserProfileDto(
    Guid Id, string Email, string DisplayName, DateTimeOffset CreatedAt,
    PreferencesDto Preferences, IReadOnlyList<UserRegionDto> Regions, bool EmailConfirmed = false);
