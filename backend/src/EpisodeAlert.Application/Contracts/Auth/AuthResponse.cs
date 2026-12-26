namespace EpisodeAlert.Application.Contracts;

public sealed record AuthResponse(string AccessToken, DateTimeOffset ExpiresAt, UserDto User);
