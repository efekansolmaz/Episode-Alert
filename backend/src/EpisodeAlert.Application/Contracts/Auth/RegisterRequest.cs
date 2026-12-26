namespace EpisodeAlert.Application.Contracts;

public sealed record RegisterRequest(string Email, string Password, string DisplayName, string? Language, string? TimeZone, string? CountryCode);
