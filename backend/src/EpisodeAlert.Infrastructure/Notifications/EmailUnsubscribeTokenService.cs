using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EpisodeAlert.Application.Features.Notifications;
using Microsoft.AspNetCore.DataProtection;

namespace EpisodeAlert.Infrastructure.Notifications;

/// <summary>
/// DataProtection-backed unsubscribe token service using the shared PostgreSQL key ring.
/// Purpose string is strictly isolated from email verification, password reset, and VAPID encryption.
/// </summary>
public sealed class DataProtectionEmailUnsubscribeTokenService(
    IDataProtectionProvider dataProtection,
    IEmailNotificationRuntimeOptions runtimeOptions,
    TimeProvider clock) : IEmailUnsubscribeTokenService
{
    public const string ProtectorPurpose = "EpisodeAlert.Notifications.EmailUnsubscribe.v1";
    private const int CurrentVersion = 1;
    private const int MaxTokenLength = 2048;

    private readonly IDataProtector _protector = dataProtection.CreateProtector(ProtectorPurpose);

    private sealed record WirePayload(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("u")] string UserId,
        [property: JsonPropertyName("i")] long IssuedAtUtcTicks,
        [property: JsonPropertyName("e")] long ExpiresAtUtcTicks);

    public string CreateToken(Guid userId, DateTimeOffset issuedAtUtc)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("UserId must not be empty.", nameof(userId));
        }

        var issuedUtc = issuedAtUtc.ToUniversalTime();
        var expiresUtc = issuedUtc.Add(runtimeOptions.UnsubscribeTokenLifetime);
        var wire = new WirePayload(CurrentVersion, userId.ToString("N"), issuedUtc.UtcTicks, expiresUtc.UtcTicks);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(wire);
        var protectedBytes = _protector.Protect(plaintext);
        return Base64UrlEncode(protectedBytes);
    }

    public bool TryValidateToken(string? token, out UnsubscribeTokenPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        if (!TryBase64UrlDecode(token.Trim(), out var protectedBytes))
        {
            return false;
        }

        byte[] plaintext;
        try
        {
            plaintext = _protector.Unprotect(protectedBytes);
        }
        catch (CryptographicException)
        {
            return false;
        }

        WirePayload? wire;
        try
        {
            wire = JsonSerializer.Deserialize<WirePayload>(plaintext);
        }
        catch (JsonException)
        {
            return false;
        }

        if (wire is null ||
            wire.Version != CurrentVersion ||
            !Guid.TryParseExact(wire.UserId, "N", out var userId) ||
            userId == Guid.Empty ||
            wire.IssuedAtUtcTicks < DateTimeOffset.MinValue.UtcTicks ||
            wire.IssuedAtUtcTicks > DateTimeOffset.MaxValue.UtcTicks ||
            wire.ExpiresAtUtcTicks < DateTimeOffset.MinValue.UtcTicks ||
            wire.ExpiresAtUtcTicks > DateTimeOffset.MaxValue.UtcTicks ||
            wire.ExpiresAtUtcTicks < wire.IssuedAtUtcTicks)
        {
            return false;
        }

        var issuedAtUtc = new DateTimeOffset(wire.IssuedAtUtcTicks, TimeSpan.Zero);
        var expiresAtUtc = new DateTimeOffset(wire.ExpiresAtUtcTicks, TimeSpan.Zero);
        if (clock.GetUtcNow() > expiresAtUtc)
        {
            return false;
        }

        payload = new UnsubscribeTokenPayload(userId, issuedAtUtc, expiresAtUtc);
        return true;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch) || ch is '+' or '/' or '=')
            {
                return false;
            }
        }

        var normalized = input.Replace('-', '+').Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod == 1)
        {
            return false;
        }

        if (mod > 0)
        {
            normalized += new string('=', 4 - mod);
        }

        var buffer = new byte[(normalized.Length / 4) * 3];
        if (!Convert.TryFromBase64String(normalized, buffer, out var written))
        {
            return false;
        }

        bytes = buffer[..written];
        return true;
    }
}
