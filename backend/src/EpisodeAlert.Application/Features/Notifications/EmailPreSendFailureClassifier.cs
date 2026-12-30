using System.Data.Common;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Notifications;

public enum EmailPreSendFailureKind
{
    TransientInfrastructure,
    PermanentOrPoison,
    Unknown,
}

public enum EmailPreSendStage
{
    InfrastructureLookup,
    PayloadValidation,
}

public sealed record EmailPreSendFailureClassification(
    EmailPreSendFailureKind Kind,
    string ErrorCode);

/// <summary>
/// Signals a deterministic outbox payload or message-data defect caught before SMTP delivery.
/// Carries a bounded machine-readable error code; never contains raw payload data or PII.
/// </summary>
public sealed class EmailPayloadValidationException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

/// <summary>
/// Pure, fail-closed classifier separating transient pre-send infrastructure failures
/// (eligible for operational requeue via an explicit closed allowlist) from permanent/poison
/// payload failures and unknown exceptions (which remain non-requeueable).
/// Never copies raw exception messages, connection strings, tokens, or PII into persisted error codes.
/// </summary>
public static class EmailPreSendFailureClassifier
{
    private const int MaxGraphDepth = 8;

    // Closed allowlist of transient pre-send error codes eligible for operator requeue.
    // Distinct from historical "pre_send_error:" records so legacy ambiguous entries remain fail-closed.
    public const string CodeTransientDb = "pre_send_transient:db_transient";
    public const string CodeTransientDbTimeout = "pre_send_transient:db_timeout";
    public const string CodeTransientNetwork = "pre_send_transient:network_error";

    // Permanent/poison and unknown codes retain the "pre_send_error:" prefix for backward compatibility.
    public const string CodeInvalidPayloadJson = "pre_send_error:invalid_payload_json";
    public const string CodeInvalidPayloadFields = "pre_send_error:invalid_payload_fields";
    public const string CodeInvalidMessageData = "pre_send_error:invalid_message_data";
    public const string CodeUnknown = "pre_send_error:unknown";

    private static readonly string[] TransientRequeueableCodes =
    [
        CodeTransientDb,
        CodeTransientDbTimeout,
        CodeTransientNetwork,
    ];

    /// <summary>
    /// Returns <c>true</c> only for exact matches against the closed allowlist of transient pre-send codes.
    /// Historical <c>pre_send_error:*</c> entries and unrecognized <c>pre_send_transient:*</c> codes return <c>false</c>.
    /// </summary>
    public static bool IsTransientRequeueableCode(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        var trimmed = error.Trim();
        foreach (var allowed in TransientRequeueableCodes)
        {
            if (string.Equals(trimmed, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Validates notification type and outbox JSON payload structure before SMTP I/O.
    /// Throws <see cref="EmailPayloadValidationException"/> or <see cref="JsonException"/> on poison data.
    /// </summary>
    public static NotificationPayload ValidateAndDeserializePayload(string? rawPayload, NotificationType notificationType)
    {
        if (!Enum.IsDefined(notificationType))
        {
            throw new EmailPayloadValidationException(CodeInvalidMessageData, "Unsupported notification type.");
        }

        if (string.IsNullOrWhiteSpace(rawPayload))
        {
            throw new EmailPayloadValidationException(CodeInvalidPayloadFields, "Outbox payload is empty.");
        }

        using (var doc = JsonDocument.Parse(rawPayload))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new EmailPayloadValidationException(CodeInvalidPayloadFields, "Outbox payload must be a JSON object.");
            }
        }

        var payload = NotificationPayload.Deserialize(rawPayload);
        if (string.IsNullOrWhiteSpace(payload.Title))
        {
            throw new EmailPayloadValidationException(CodeInvalidPayloadFields, "Outbox payload requires a non-empty title.");
        }

        return payload;
    }

    public static EmailPreSendFailureClassification Classify(Exception exception, EmailPreSendStage stage)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Pass 1: permanent/poison indicators always take precedence over any transient sibling/wrapper.
        var permanentCode = FindPermanentOrPoisonCode(exception, depth: 0, new HashSet<Exception>(ReferenceEqualityComparer.Instance));
        if (permanentCode is not null)
        {
            return new EmailPreSendFailureClassification(EmailPreSendFailureKind.PermanentOrPoison, permanentCode);
        }

        // Pass 2: any driver-confirmed non-transient DbException fails closed as unknown/non-requeueable.
        if (ContainsNonTransientDbException(exception, depth: 0, new HashSet<Exception>(ReferenceEqualityComparer.Instance)))
        {
            return new EmailPreSendFailureClassification(EmailPreSendFailureKind.Unknown, CodeUnknown);
        }

        // Pass 3: failures during pure payload/template rendering cannot be transient infrastructure errors.
        if (stage != EmailPreSendStage.InfrastructureLookup)
        {
            return new EmailPreSendFailureClassification(EmailPreSendFailureKind.Unknown, CodeUnknown);
        }

        // Pass 4: explicit allowlist of transient infrastructure exceptions and safe wrappers.
        var transientCode = TryClassifyTransientInfrastructure(
            exception,
            depth: 0,
            new HashSet<Exception>(ReferenceEqualityComparer.Instance));
        if (transientCode is not null)
        {
            return new EmailPreSendFailureClassification(EmailPreSendFailureKind.TransientInfrastructure, transientCode);
        }

        return new EmailPreSendFailureClassification(EmailPreSendFailureKind.Unknown, CodeUnknown);
    }

    private static string? FindPermanentOrPoisonCode(Exception ex, int depth, HashSet<Exception> visited)
    {
        if (depth > MaxGraphDepth || !visited.Add(ex))
        {
            return null;
        }

        var direct = ex switch
        {
            EmailPayloadValidationException pve => NormalizePermanentCode(pve.ErrorCode),
            JsonException => CodeInvalidPayloadJson,
            ArgumentException or FormatException or NotSupportedException => CodeInvalidPayloadFields,
            _ => null,
        };
        if (direct is not null)
        {
            return direct;
        }

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                if (inner is null) continue;
                var code = FindPermanentOrPoisonCode(inner, depth + 1, visited);
                if (code is not null) return code;
            }
        }
        else if (ex.InnerException is not null)
        {
            return FindPermanentOrPoisonCode(ex.InnerException, depth + 1, visited);
        }

        return null;
    }

    private static string NormalizePermanentCode(string? errorCode) =>
        errorCode switch
        {
            CodeInvalidPayloadJson => CodeInvalidPayloadJson,
            CodeInvalidPayloadFields => CodeInvalidPayloadFields,
            CodeInvalidMessageData => CodeInvalidMessageData,
            _ => CodeInvalidPayloadFields,
        };

    private static bool ContainsNonTransientDbException(Exception ex, int depth, HashSet<Exception> visited)
    {
        if (depth > MaxGraphDepth || !visited.Add(ex))
        {
            return false;
        }

        if (ex is DbException dbEx && !dbEx.IsTransient)
        {
            return true;
        }

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                if (inner is not null && ContainsNonTransientDbException(inner, depth + 1, visited))
                {
                    return true;
                }
            }
        }
        else if (ex.InnerException is not null)
        {
            return ContainsNonTransientDbException(ex.InnerException, depth + 1, visited);
        }

        return false;
    }

    private static string? TryClassifyTransientInfrastructure(Exception ex, int depth, HashSet<Exception> visited)
    {
        if (depth > MaxGraphDepth || !visited.Add(ex))
        {
            return null;
        }

        switch (ex)
        {
            case DbException dbEx when dbEx.IsTransient:
                return ContainsTimeoutException(dbEx, 0, new HashSet<Exception>(ReferenceEqualityComparer.Instance))
                    ? CodeTransientDbTimeout
                    : CodeTransientDb;

            case SocketException:
                return CodeTransientNetwork;

            case TimeoutException:
                return CodeTransientDbTimeout;

            case IOException ioEx when ioEx.InnerException is SocketException:
                return CodeTransientNetwork;

            case OperationCanceledException oce when oce.InnerException is TimeoutException or DbException { IsTransient: true }:
                return CodeTransientDbTimeout;

            case DbUpdateException or InvalidOperationException or CryptographicException when ex.InnerException is not null:
                return TryClassifyTransientInfrastructure(ex.InnerException, depth + 1, visited);

            case AggregateException agg when agg.InnerExceptions.Count > 0:
                {
                    string? first = null;
                    foreach (var inner in agg.InnerExceptions)
                    {
                        if (inner is null) return null;
                        var innerCode = TryClassifyTransientInfrastructure(inner, depth + 1, visited);
                        if (innerCode is null) return null;
                        first ??= innerCode;
                    }

                    return first;
                }

            default:
                return null;
        }
    }

    private static bool ContainsTimeoutException(Exception ex, int depth, HashSet<Exception> visited)
    {
        if (depth > MaxGraphDepth || !visited.Add(ex))
        {
            return false;
        }

        if (ex is TimeoutException)
        {
            return true;
        }

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                if (inner is not null && ContainsTimeoutException(inner, depth + 1, visited))
                {
                    return true;
                }
            }
        }
        else if (ex.InnerException is not null)
        {
            return ContainsTimeoutException(ex.InnerException, depth + 1, visited);
        }

        return false;
    }
}
