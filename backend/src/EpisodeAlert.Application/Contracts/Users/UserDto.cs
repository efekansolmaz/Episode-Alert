namespace EpisodeAlert.Application.Contracts;

public sealed record UserDto(Guid Id, string Email, string DisplayName, DateTimeOffset CreatedAt, bool EmailConfirmed = false);
