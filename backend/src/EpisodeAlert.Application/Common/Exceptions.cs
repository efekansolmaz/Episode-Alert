using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Common;

public abstract class AppException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class NotFoundException(string resource, object? key = null)
    : AppException("not_found", key is null ? $"{resource} was not found." : $"{resource} '{key}' was not found.");

public sealed class ConflictException(string message, string code = "conflict") : AppException(code, message);

public sealed class ForbiddenException(string message = "You do not have access to this resource.") : AppException("forbidden", message);

public sealed class BadRequestException(string message, string code = "bad_request") : AppException(code, message);

public sealed class UnauthorizedException(string message, string code = "unauthorized") : AppException(code, message);

public sealed class ServiceUnavailableException(string message, string code = "service_unavailable") : AppException(code, message);

public sealed class AppValidationException(IDictionary<string, string[]> errors)
    : AppException("validation_failed", "One or more validation errors occurred.")
{
    public IDictionary<string, string[]> Errors { get; } = errors;
}

public sealed class ProviderUnavailableException(ProviderKind provider, string message, Exception? inner = null, bool isNotFound = false)
    : Exception($"{provider}: {message}", inner)
{
    public ProviderKind Provider { get; } = provider;
    public bool IsNotFound { get; } = isNotFound;
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public record PageRequest(int Page = 1, int PageSize = 20)
{
    public const int MaxPageSize = 100;
    public int SafePage => Math.Max(1, Page);
    public int SafePageSize => Math.Clamp(PageSize, 1, MaxPageSize);
    public long SkipLong => (long)(SafePage - 1) * SafePageSize;
    public int Skip => (int)Math.Min(SkipLong, int.MaxValue);
}
