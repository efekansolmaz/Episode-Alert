namespace EpisodeAlert.Application.Contracts;

public sealed record UnsubscribeEmailRequest(string Token);

public sealed record EmailUnsubscribeResultDto(bool Unsubscribed, bool AlreadyUnsubscribed);

public sealed record EmailVerificationSendResponseDto(string Status);
