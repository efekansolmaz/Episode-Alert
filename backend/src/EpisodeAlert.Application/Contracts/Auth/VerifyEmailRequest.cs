namespace EpisodeAlert.Application.Contracts;

public sealed record VerifyEmailRequest(Guid UserId, string Token);
