using System.Text;
using System.Text.RegularExpressions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using FluentValidation;

namespace EpisodeAlert.Application.Validation;

internal static class Rules
{
    public static readonly string[] Languages = ["en", "tr"];

    public static IRuleBuilderOptions<T, string> Password<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MinimumLength(8).MaximumLength(128)
            .Must(p => p.Any(char.IsLetter) && p.Any(char.IsDigit))
            .WithMessage("Password must contain at least one letter and one digit.");

    public static bool IsHhMm(string? value) =>
        value is not null && TimeOnly.TryParseExact(value, "HH:mm", out _);

    public static bool TryDecodeBase64OrBase64Url(string? value, out byte[] decoded)
    {
        decoded = [];
        if (string.IsNullOrEmpty(value) || value.Length > 512) return false;

        var hasStandard = false;
        var hasUrlSafe = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch)) return false;
            if (ch is '+' or '/') hasStandard = true;
            else if (ch is '-' or '_') hasUrlSafe = true;
        }
        if (hasStandard && hasUrlSafe) return false;

        var normalized = hasUrlSafe ? value.Replace('-', '+').Replace('_', '/') : value;
        var mod = normalized.Length % 4;
        if (mod == 1) return false;
        if (mod > 0) normalized = normalized + new string('=', 4 - mod);

        var buffer = new byte[(normalized.Length / 4) * 3];
        if (!Convert.TryFromBase64String(normalized, buffer, out var written))
            return false;

        decoded = buffer[..written];
        return true;
    }

    public static bool IsValidP256dhKey(string? value) =>
        TryDecodeBase64OrBase64Url(value, out var bytes) && bytes.Length == 65 && bytes[0] == 0x04;

    public static bool IsValidAuthSecret(string? value) =>
        TryDecodeBase64OrBase64Url(value, out var bytes) && bytes.Length == 16;
}

public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Password).Password();
        RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Language).Must(l => l is null || Rules.Languages.Contains(l)).WithMessage("Unsupported language.");
        RuleFor(x => x.TimeZone).Must(tz => tz is null || TimeZones.IsValid(tz)).WithMessage("Unknown IANA time zone.");
        RuleFor(x => x.CountryCode).Must(c => c is null || Countries.IsSupported(c)).WithMessage("Unsupported country.");
    }
}

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().MaximumLength(256);
        RuleFor(x => x.Password).NotEmpty().MaximumLength(128);
    }
}

public sealed class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator() => RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
}

public sealed class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Token).NotEmpty().MaximumLength(2048);
        RuleFor(x => x.NewPassword).Password();
    }
}

public sealed class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    public ChangePasswordRequestValidator()
    {
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(128);
        RuleFor(x => x.NewPassword).Password();
    }
}

public sealed class DeleteAccountRequestValidator : AbstractValidator<DeleteAccountRequest>
{
    public DeleteAccountRequestValidator() =>
        RuleFor(x => x.CurrentPassword).NotEmpty().MaximumLength(128);
}

public sealed class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest>
{
    public UpdateProfileRequestValidator() => RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(64);
}

public sealed class PreferencesDtoValidator : AbstractValidator<PreferencesDto>
{
    public PreferencesDtoValidator()
    {
        RuleFor(x => x.Language).Must(l => Rules.Languages.Contains(l)).WithMessage("Unsupported language.");
        RuleFor(x => x.TimeZone).Must(TimeZones.IsValid).WithMessage("Unknown IANA time zone.");
        RuleFor(x => x.DefaultCountryCode).Must(Countries.IsSupported).WithMessage("Unsupported country.");
        RuleFor(x => x.Theme).IsInEnum();
        RuleFor(x => x.QuietHoursStart).Must(Rules.IsHhMm).WithMessage("Expected HH:mm.");
        RuleFor(x => x.QuietHoursEnd).Must(Rules.IsHhMm).WithMessage("Expected HH:mm.");
    }
}

public sealed class UpdateRegionsRequestValidator : AbstractValidator<UpdateRegionsRequest>
{
    public UpdateRegionsRequestValidator()
    {
        RuleFor(x => x.Primary).Must(Countries.IsSupported).WithMessage("Unsupported country.");
        RuleFor(x => x.Additional).Must(a => a is null || a.Count <= 10).WithMessage("At most 10 additional regions.");
        RuleForEach(x => x.Additional).Must(Countries.IsSupported).WithMessage("Unsupported country.");
    }
}

public sealed class UpdateUserStreamingServicesRequestValidator : AbstractValidator<UpdateUserStreamingServicesRequest>
{
    public UpdateUserStreamingServicesRequestValidator()
    {
        RuleFor(x => x.PlatformKeys)
            .Custom((keys, context) =>
            {
                if (!DiscoveryInputValidation.TryParsePlatformKeyList(
                        keys,
                        UserStreamingService.MaxPerUser,
                        out _,
                        out var error))
                {
                    context.AddFailure(error ?? "Invalid platformKeys.");
                }
            });

        RuleFor(x => x.CountryCode)
            .Must(c => c is null || Countries.TryNormalize(c, out _))
            .WithMessage("Unsupported country.");
    }
}

public sealed class ImportShowRequestValidator : AbstractValidator<ImportShowRequest>
{
    public ImportShowRequestValidator() =>
        RuleFor(x => x.SourceKey).Must(k => SourceKeys.TryParse(k, out _, out _)).WithMessage("Invalid source key.");
}

public sealed class UpdateUserShowRequestValidator : AbstractValidator<UpdateUserShowRequest>
{
    public UpdateUserShowRequestValidator() => RuleFor(x => x.TrackingStatus).IsInEnum().When(x => x.TrackingStatus.HasValue);
}

public sealed class MarkWatchedUpToRequestValidator : AbstractValidator<MarkWatchedUpToRequest>
{
    public MarkWatchedUpToRequestValidator() => RuleFor(x => x.EpisodeId).NotEmpty();
}

public sealed class ReminderRuleRequestValidator : AbstractValidator<ReminderRuleRequest>
{
    public ReminderRuleRequestValidator()
    {
        RuleFor(x => x.OffsetMinutes).InclusiveBetween(ReminderRule.MinOffsetMinutes, ReminderRule.MaxOffsetMinutes);
        RuleFor(x => x.Channel).IsInEnum();
    }
}

public sealed class NotificationPreferencesDtoValidator : AbstractValidator<NotificationPreferencesDto>
{
    public NotificationPreferencesDtoValidator()
    {
        RuleFor(x => x.Channels).NotNull();
        RuleForEach(x => x.Channels).IsInEnum();
        RuleFor(x => x.QuietHoursStart).Must(Rules.IsHhMm).WithMessage("Expected HH:mm.");
        RuleFor(x => x.QuietHoursEnd).Must(Rules.IsHhMm).WithMessage("Expected HH:mm.");
    }
}

public sealed class VerifyEmailRequestValidator : AbstractValidator<VerifyEmailRequest>
{
    public VerifyEmailRequestValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Token).NotEmpty().MaximumLength(2048);
    }
}

public sealed class UnsubscribeEmailRequestValidator : AbstractValidator<UnsubscribeEmailRequest>
{
    public UnsubscribeEmailRequestValidator() =>
        RuleFor(x => x.Token).NotEmpty().MaximumLength(2048);
}

public sealed class RegisterDeviceRequestValidator : AbstractValidator<RegisterDeviceRequest>
{
    public RegisterDeviceRequestValidator()
    {
        RuleFor(x => x.DeviceType).IsInEnum();
        RuleFor(x => x.Endpoint)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(2048)
            .Must(e => e is not null && Encoding.UTF8.GetByteCount(e) <= 2048)
            .WithMessage("Push endpoint must not exceed 2048 UTF-8 bytes.")
            .Must(PushEndpointSecurity.IsSafeEndpointSyntax)
            .WithMessage("Push endpoint must be a public https URL.");
        RuleFor(x => x.Keys).NotNull();
        RuleFor(x => x.Keys.P256dh)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(512)
            .Must(Rules.IsValidP256dhKey)
            .WithMessage("Push P256dh key must be a valid base64/base64url 65-byte uncompressed P-256 point.")
            .When(x => x.Keys is not null);
        RuleFor(x => x.Keys.Auth)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .MaximumLength(256)
            .Must(Rules.IsValidAuthSecret)
            .WithMessage("Push auth secret must be a valid base64/base64url 16-byte key.")
            .When(x => x.Keys is not null);
        RuleFor(x => x.UserAgent).MaximumLength(512);
    }
}

public sealed class UserImportRequestValidator : AbstractValidator<UserImportRequest>
{
    public const int MaxWatchlistItems = 2000;
    public const int MaxWatchedEpisodes = 20000;
    public const int MaxExternalIdsPerShow = 10;

    public UserImportRequestValidator()
    {
        RuleFor(x => x.SchemaVersion)
            .Equal(UserExportService.CurrentSchemaVersion)
            .WithMessage($"Unsupported schemaVersion. Expected {UserExportService.CurrentSchemaVersion}.");

        RuleFor(x => x.Watchlist)
            .NotNull()
            .Must(w => w is null || w.Count <= MaxWatchlistItems)
            .WithMessage($"Watchlist cannot exceed {MaxWatchlistItems} items.");

        RuleForEach(x => x.Watchlist)
            .NotNull()
            .ChildRules(item =>
            {
                item.RuleFor(i => i.TrackingStatus).IsInEnum();
                item.RuleFor(i => i.Title).MaximumLength(300).When(i => i.Title is not null);
                item.RuleFor(i => i.ExternalIds)
                    .Must(ids => ids is null || ids.Count <= MaxExternalIdsPerShow)
                    .WithMessage($"A show cannot have more than {MaxExternalIdsPerShow} external IDs.");
                item.RuleForEach(i => i.ExternalIds)
                    .NotNull()
                    .ChildRules(ext =>
                    {
                        ext.RuleFor(e => e.Provider).NotEmpty().MaximumLength(32);
                        ext.RuleFor(e => e.ExternalId).NotEmpty().MaximumLength(128);
                    }).When(i => i.ExternalIds is not null);
                item.RuleFor(i => i)
                    .Must(i => (i.ShowId.HasValue && i.ShowId.Value != Guid.Empty) ||
                               (i.ExternalIds is { Count: > 0 } && i.ExternalIds.Any(e => e is not null && !string.IsNullOrWhiteSpace(e.Provider) && !string.IsNullOrWhiteSpace(e.ExternalId))))
                    .WithMessage("Each watchlist item must include a showId or at least one externalId.");
            });

        RuleFor(x => x.WatchedEpisodes)
            .NotNull()
            .Must(e => e is null || e.Count <= MaxWatchedEpisodes)
            .WithMessage($"WatchedEpisodes cannot exceed {MaxWatchedEpisodes} items.");

        RuleForEach(x => x.WatchedEpisodes)
            .NotNull()
            .ChildRules(ep =>
            {
                ep.RuleFor(e => e.SeasonNumber).GreaterThanOrEqualTo(0);
                ep.RuleFor(e => e.EpisodeNumber).GreaterThanOrEqualTo(0);
                ep.RuleFor(e => e)
                    .Must(e => (e.EpisodeId.HasValue && e.EpisodeId.Value != Guid.Empty) ||
                               (e.ShowId.HasValue && e.ShowId.Value != Guid.Empty))
                    .WithMessage("Each watched episode must include an episodeId or a showId.");
            });
    }
}

public static partial class DiscoveryInputValidation
{
    public const int MaxGenreLength = 64;
    public const int MaxPlatformKeyLength = 64;
    public const int MaxDiscoverPlatforms = 10;
    public const int MaxDiscoverPlatformsQueryLength = 512;
    public const int MaxDiscoverAvailabilityTypes = 5;
    public const int MaxDiscoverAvailabilityQueryLength = 128;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9 &-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex GenrePattern();

    [GeneratedRegex("^[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant)]
    private static partial Regex PositiveIntPattern();

    public static bool TryNormalizeGenre(string? raw, out string? normalized)
    {
        if (raw is null)
        {
            normalized = null;
            return true;
        }

        if (raw.Length > MaxGenreLength)
        {
            normalized = null;
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxGenreLength || !GenrePattern().IsMatch(trimmed))
        {
            normalized = null;
            return false;
        }

        normalized = trimmed;
        return true;
    }

    public static bool TryParsePlatformKey(
        string? raw,
        out DiscoverPlatformFilterKey key,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            key = default!;
            error = "Platform key must not be empty.";
            return false;
        }

        var token = raw.Trim();
        if (token.Length > MaxPlatformKeyLength)
        {
            key = default!;
            error = $"Platform key must not exceed {MaxPlatformKeyLength} characters.";
            return false;
        }

        var colonIdx = token.IndexOf(':');
        if (colonIdx <= 0 || colonIdx == token.Length - 1 || token.IndexOf(':', colonIdx + 1) >= 0)
        {
            key = default!;
            error = $"Invalid platform key '{token}'. Expected 'tmdb:<id>' or 'local:<guid>'.";
            return false;
        }

        var prefix = token[..colonIdx];
        var value = token[(colonIdx + 1)..];

        if (string.Equals(prefix, "tmdb", StringComparison.OrdinalIgnoreCase))
        {
            if (!PositiveIntPattern().IsMatch(value) ||
                !int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tmdbId) ||
                tmdbId <= 0)
            {
                key = default!;
                error = $"Invalid TMDB platform key '{token}'.";
                return false;
            }

            key = new DiscoverPlatformFilterKey($"tmdb:{tmdbId}", tmdbId, null);
            error = null;
            return true;
        }

        if (string.Equals(prefix, "local", StringComparison.OrdinalIgnoreCase))
        {
            if (!Guid.TryParseExact(value, "D", out var localId) || localId == Guid.Empty)
            {
                key = default!;
                error = $"Invalid local platform key '{token}'.";
                return false;
            }

            key = new DiscoverPlatformFilterKey($"local:{localId:D}", null, localId);
            error = null;
            return true;
        }

        key = default!;
        error = $"Unsupported platform key prefix in '{token}'. Expected 'tmdb:<id>' or 'local:<guid>'.";
        return false;
    }

    public static bool TryParsePlatformKeyList(
        IReadOnlyList<string>? rawKeys,
        int maxCount,
        out IReadOnlyList<DiscoverPlatformFilterKey> parsed,
        out string? error)
    {
        if (rawKeys is null)
        {
            parsed = [];
            error = "platformKeys is required.";
            return false;
        }

        if (rawKeys.Count > maxCount)
        {
            parsed = [];
            error = $"At most {maxCount} streaming services may be saved.";
            return false;
        }

        if (rawKeys.Count == 0)
        {
            parsed = [];
            error = null;
            return true;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<DiscoverPlatformFilterKey>(rawKeys.Count);

        foreach (var raw in rawKeys)
        {
            if (!TryParsePlatformKey(raw, out var key, out var keyError))
            {
                parsed = [];
                error = keyError;
                return false;
            }

            if (!seen.Add(key.CanonicalKey))
            {
                parsed = [];
                error = $"Duplicate platform key '{key.CanonicalKey}'.";
                return false;
            }

            list.Add(key);
        }

        list.Sort((a, b) => string.CompareOrdinal(a.CanonicalKey, b.CanonicalKey));
        parsed = list;
        error = null;
        return true;
    }

    public static bool TryParseDiscoverPlatforms(
        string? raw,
        out IReadOnlyList<DiscoverPlatformFilterKey> parsed,
        out string? error)
    {
        if (raw is null)
        {
            parsed = [];
            error = null;
            return true;
        }

        if (raw.Length > MaxDiscoverPlatformsQueryLength)
        {
            parsed = [];
            error = $"Platforms parameter must not exceed {MaxDiscoverPlatformsQueryLength} characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            parsed = [];
            error = "Platforms parameter must contain at least one valid provider key.";
            return false;
        }

        var segments = raw.Split(',');
        if (segments.Length > MaxDiscoverPlatforms)
        {
            parsed = [];
            error = $"At most {MaxDiscoverPlatforms} platforms may be requested at once.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<DiscoverPlatformFilterKey>(segments.Length);

        foreach (var segment in segments)
        {
            var token = segment.Trim();
            if (token.Length == 0)
            {
                parsed = [];
                error = "Platforms parameter must not contain empty entries.";
                return false;
            }

            if (!TryParsePlatformKey(token, out var key, out var keyError))
            {
                parsed = [];
                error = keyError;
                return false;
            }

            if (!seen.Add(key.CanonicalKey))
            {
                parsed = [];
                error = $"Duplicate platform key '{key.CanonicalKey}'.";
                return false;
            }

            list.Add(key);
        }

        list.Sort((a, b) => string.CompareOrdinal(a.CanonicalKey, b.CanonicalKey));
        parsed = list;
        error = null;
        return true;
    }

    public static bool TryParseDiscoverAvailability(
        string? raw,
        out IReadOnlyList<AvailabilityType> parsed,
        out string? error)
    {
        if (raw is null)
        {
            parsed = [];
            error = null;
            return true;
        }

        if (raw.Length > MaxDiscoverAvailabilityQueryLength)
        {
            parsed = [];
            error = $"Availability parameter must not exceed {MaxDiscoverAvailabilityQueryLength} characters.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            parsed = [];
            error = "Availability parameter must contain at least one valid value.";
            return false;
        }

        var segments = raw.Split(',');
        if (segments.Length > MaxDiscoverAvailabilityTypes)
        {
            parsed = [];
            error = $"At most {MaxDiscoverAvailabilityTypes} availability values may be requested at once.";
            return false;
        }

        var seen = new HashSet<AvailabilityType>();
        var list = new List<AvailabilityType>(segments.Length);

        foreach (var segment in segments)
        {
            var token = segment.Trim().ToLowerInvariant();
            AvailabilityType type;
            switch (token)
            {
                case "flatrate":
                    type = AvailabilityType.Flatrate;
                    break;
                case "free":
                    type = AvailabilityType.Free;
                    break;
                case "ads":
                    type = AvailabilityType.Ads;
                    break;
                case "rent":
                    type = AvailabilityType.Rent;
                    break;
                case "buy":
                    type = AvailabilityType.Buy;
                    break;
                default:
                    parsed = [];
                    error = $"Invalid availability value '{segment.Trim()}'. Allowed values: flatrate, free, ads, rent, buy.";
                    return false;
            }

            if (!seen.Add(type))
            {
                parsed = [];
                error = $"Duplicate availability value '{token}'.";
                return false;
            }

            list.Add(type);
        }

        list.Sort();
        parsed = list;
        error = null;
        return true;
    }
}
