using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Notifications;

/// <summary>
/// Dedicated isolated dispatcher for <see cref="NotificationChannel.Email"/> outbox messages.
/// Never holds PostgreSQL transactions or locks across SMTP network I/O, reads live breaker state
/// directly from PostgreSQL for every admission, and strictly isolates email delivery from InApp/WebPush.
/// </summary>
public sealed class EmailOutboxDispatcher(
    IEmailOutboxStore outboxStore,
    INotificationEmailTransport transport,
    ISmtpCircuitBreaker circuitBreaker,
    IEmailNotificationConfig emailConfig,
    IEmailNotificationRuntimeOptions runtimeOptions,
    NotificationEmailTemplateRenderer renderer,
    IAppPublicUrlProvider publicUrlProvider,
    IEmailUnsubscribeTokenService unsubscribeTokenService,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    EpisodeAlertMetrics metrics,
    ILogger<EmailOutboxDispatcher> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProbeReleaseTimeout = TimeSpan.FromSeconds(3);

    // Optional deterministic test hooks (never set in production).
    internal Action<Guid>? OnFinalizeTerminalEntered { get; set; }
    internal Func<Guid, Task>? BeforePreSendEvaluationAsync { get; set; }
    internal Func<Guid, Task>? AfterOutboxLockedInFinalizeAsync { get; set; }
    internal Func<Guid, Task>? BeforeLockPreferencesAsync { get; set; }
    internal Func<Guid, Task>? BeforeFinalizeTerminalSaveAsync { get; set; }

    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!emailConfig.Enabled || !emailConfig.IsConfigured)
        {
            await outboxStore.ExpireStalePendingEmailOutboxAsync(
                emailConfig.MaxUnavailableDeferralWindow,
                runtimeOptions.EmailWorkerBatchSize,
                ct);
            return 0;
        }

        var now = clock.GetUtcNow();
        var live = await circuitBreaker.GetLiveStateAsync(ct);

        if (live.State == SmtpCircuitBreakerStateKind.Open && !live.IsCooldownExpired(now))
        {
            await outboxStore.ExpireStalePendingEmailOutboxAsync(
                emailConfig.MaxUnavailableDeferralWindow,
                runtimeOptions.EmailWorkerBatchSize,
                ct);
            return 0;
        }

        if (live.State == SmtpCircuitBreakerStateKind.HalfOpen &&
            !live.IsHalfOpenProbeExpired(now, runtimeOptions.HalfOpenProbeLeaseDuration))
        {
            await outboxStore.ExpireStalePendingEmailOutboxAsync(
                emailConfig.MaxUnavailableDeferralWindow,
                runtimeOptions.EmailWorkerBatchSize,
                ct);
            return 0;
        }

        if (live.State is SmtpCircuitBreakerStateKind.Open or SmtpCircuitBreakerStateKind.HalfOpen)
        {
            return await DispatchHalfOpenProbeAsync(live, ct);
        }

        return await DispatchClosedBatchAsync(ct);
    }

    private async Task<int> DispatchHalfOpenProbeAsync(SmtpCircuitBreakerSnapshot eligibleSnapshot, CancellationToken ct)
    {
        if (!await outboxStore.HasDueEmailOutboxAsync(ct))
        {
            return 0;
        }

        var claimStartedAt = clock.GetUtcNow();
        var claimed = await outboxStore.ClaimEmailBatchAsync(1, Lease, ct);
        if (claimed.Count == 0)
        {
            return 0;
        }

        var item = claimed[0];
        var claimFinishedAt = clock.GetUtcNow();
        var expectedLeaseExpiry = claimFinishedAt.Add(Lease).AddSeconds(1);

        PreSendDecision preCheck;
        try
        {
            preCheck = await EvaluatePreSendAsync(item, claimStartedAt, ct);
            if (!preCheck.ShouldSend)
            {
                await HandlePreSendSkipAsync(item, preCheck, expectedLeaseExpiry, ct);
                return 1;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SafeReleaseClaimsAsync([item.Id], expectedLeaseExpiry);
            throw;
        }
        catch (Exception ex)
        {
            await RecordPreSendFailureSafelyAsync(item, expectedLeaseExpiry, ex, EmailPreSendStage.InfrastructureLookup);
            return 0;
        }

        var owner = $"email-probe:{Guid.NewGuid():N}";
        var lease = await circuitBreaker.TryAcquireHalfOpenProbeAsync(
            owner,
            eligibleSnapshot.ResetEpoch,
            eligibleSnapshot.StateGeneration,
            ct);
        if (lease is null)
        {
            await SafeReleaseClaimsAsync([item.Id], expectedLeaseExpiry);
            return 0;
        }

        var smtpAttempted = false;
        var probeResolved = false;
        var preSendStage = EmailPreSendStage.InfrastructureLookup;
        try
        {
            var payload = preCheck.ValidatedPayload!;
            var request = BuildEmailRequest(item, preCheck, payload, clock.GetUtcNow(), ref preSendStage);

            // Once SMTP I/O begins, the row must NEVER be immediately released back to Pending as unstarted.
            smtpAttempted = true;
            var result = await transport.SendAsync(request, ct);
            var breakerAfter = await RecordBreakerOutcomeAsync(result, closedAdmission: null, probeLease: lease);
            probeResolved = true;

            await FinalizeTransportResultAsync(item, expectedLeaseExpiry, result, breakerAfter, ct);
            return 1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!probeResolved)
            {
                await SafeReleaseProbeAsync(lease);
            }

            if (!smtpAttempted)
            {
                await SafeReleaseClaimsAsync([item.Id], expectedLeaseExpiry);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!probeResolved)
            {
                await SafeReleaseProbeAsync(lease);
            }

            if (!smtpAttempted)
            {
                await RecordPreSendFailureSafelyAsync(item, expectedLeaseExpiry, ex, preSendStage);
            }
            else
            {
                logger.LogError(ex, "Post-SMTP failure during half-open email probe (outboxId={OutboxId}); preserving processing lease for recovery.", item.Id);
            }

            return 0;
        }
    }

    private EmailMessageRequest BuildEmailRequest(
        ClaimedEmailOutboxItem item,
        PreSendDecision preCheck,
        NotificationPayload payload,
        DateTimeOffset now,
        ref EmailPreSendStage preSendStage)
    {
        preSendStage = EmailPreSendStage.InfrastructureLookup;
        var token = unsubscribeTokenService.CreateToken(item.UserId, now);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Unsubscribe token generation returned an empty value.");
        }

        preSendStage = EmailPreSendStage.PayloadValidation;
        var baseUrl = publicUrlProvider.GetPublicBaseUrl();
        var encodedToken = Uri.EscapeDataString(token);
        var unsubscribePageUrl = new Uri(baseUrl, $"/unsubscribe?token={encodedToken}").ToString();
        var oneClickUrl = new Uri(baseUrl, $"/api/notifications/email/unsubscribe/one-click?token={encodedToken}").ToString();

        var rendered = renderer.RenderNotification(
            item.NotificationType,
            payload,
            preCheck.Locale,
            baseUrl,
            unsubscribePageUrl);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Auto-Submitted"] = "auto-generated",
            ["List-Unsubscribe"] = $"<{oneClickUrl}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
        };

        return new EmailMessageRequest(
            preCheck.RecipientAddress!,
            preCheck.RecipientDisplayName,
            rendered.Subject,
            rendered.TextBody,
            rendered.HtmlBody,
            $"ea-{item.Id:N}@episodealert.local",
            headers);
    }

    private async Task<int> DispatchClosedBatchAsync(CancellationToken ct)
    {
        var claimStartedAt = clock.GetUtcNow();
        var claimed = await outboxStore.ClaimEmailBatchAsync(runtimeOptions.EmailWorkerBatchSize, Lease, ct);
        if (claimed.Count == 0)
        {
            return 0;
        }

        var claimFinishedAt = clock.GetUtcNow();
        var expectedLeaseExpiry = claimFinishedAt.Add(Lease).AddSeconds(1);
        var admissionDeadline = claimStartedAt.Add(runtimeOptions.EmailWorkerAdmissionBudget);

        var processed = 0;
        var firstUnstartedIndex = 0;
        try
        {
            for (var index = 0; index < claimed.Count; index++)
            {
                firstUnstartedIndex = index;
                ct.ThrowIfCancellationRequested();

                // Admission budget stops starting NEW SMTP sends; never cancels an already-started send.
                var loopNow = clock.GetUtcNow();
                if (loopNow >= admissionDeadline)
                {
                    break;
                }

                if (!emailConfig.Enabled || !emailConfig.IsConfigured)
                {
                    break;
                }

                var live = await circuitBreaker.GetLiveStateAsync(ct);
                if (live.State != SmtpCircuitBreakerStateKind.Closed)
                {
                    break;
                }

                var item = claimed[index];
                var smtpAttempted = false;
                var preSendStage = EmailPreSendStage.InfrastructureLookup;
                try
                {
                    var preCheck = await EvaluatePreSendAsync(item, loopNow, ct);
                    if (!preCheck.ShouldSend)
                    {
                        firstUnstartedIndex = index + 1;
                        await HandlePreSendSkipAsync(item, preCheck, expectedLeaseExpiry, ct);
                        processed++;
                        continue;
                    }

                    var payload = preCheck.ValidatedPayload!;
                    var request = BuildEmailRequest(item, preCheck, payload, loopNow, ref preSendStage);

                    var admission = live.CreateClosedAdmission();

                    // Advance unstarted boundary BEFORE initiating SMTP I/O so finally never releases a potentially sent message.
                    smtpAttempted = true;
                    firstUnstartedIndex = index + 1;

                    var result = await transport.SendAsync(request, ct);
                    var breakerAfter = await RecordBreakerOutcomeAsync(result, admission, probeLease: null);
                    await FinalizeTransportResultAsync(item, expectedLeaseExpiry, result, breakerAfter, ct);
                    processed++;

                    if (result.IsOperationalFailure || result.FailureKind == SmtpFailureKind.ConfigurationUnavailable)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    firstUnstartedIndex = index + 1;
                    if (!smtpAttempted)
                    {
                        await RecordPreSendFailureSafelyAsync(item, expectedLeaseExpiry, ex, preSendStage);
                    }
                    else
                    {
                        logger.LogError(ex, "Post-SMTP failure finalizing email outbox message (outboxId={OutboxId}); preserving processing lease for recovery.", item.Id);
                    }
                }
            }
        }
        finally
        {
            if (firstUnstartedIndex < claimed.Count)
            {
                var remainingIds = claimed.Skip(firstUnstartedIndex).Select(x => x.Id).ToArray();
                await SafeReleaseClaimsAsync(remainingIds, expectedLeaseExpiry);
            }
        }

        return processed;
    }

    private sealed record PreSendDecision(
        bool ShouldSend,
        string? RecipientAddress,
        string? RecipientDisplayName,
        string Locale,
        string? SkipReason,
        DeliveryStatus? ExistingHistoryStatus,
        string? ExistingHistoryError,
        NotificationPayload? ValidatedPayload)
    {
        public static PreSendDecision Send(string address, string? displayName, string locale, NotificationPayload validatedPayload) =>
            new(true, address, displayName, locale, null, null, null, validatedPayload);

        public static PreSendDecision ConvergeExisting(DeliveryStatus status, string? error) =>
            new(false, null, null, "en", null, status, error, null);

        public static PreSendDecision Suppress(string reason) =>
            new(false, null, null, "en", reason, null, null, null);
    }

    private async Task<PreSendDecision> EvaluatePreSendAsync(ClaimedEmailOutboxItem item, DateTimeOffset now, CancellationToken ct)
    {
        if (BeforePreSendEvaluationAsync is { } beforePreSendHook)
        {
            await beforePreSendHook(item.Id);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();

        // 1. Pre-SMTP check: if a terminal history row already exists (e.g., requeued outbox), skip SMTP and converge.
        var existingHistory = await db.NotificationHistory.AsNoTracking()
            .Where(h => h.OutboxId == item.Id && h.Channel == NotificationChannel.Email && h.DeviceId == null)
            .Select(h => new { h.DeliveryStatus, h.Error })
            .FirstOrDefaultAsync(ct);
        if (existingHistory is not null)
        {
            return PreSendDecision.ConvergeExisting(existingHistory.DeliveryStatus, existingHistory.Error);
        }

        // 2. Freshness checks.
        if (item.NotificationType is NotificationType.Aired or NotificationType.ReleaseChanged)
        {
            if (now - item.CreatedAt > emailConfig.MaxUnavailableDeferralWindow)
            {
                return PreSendDecision.Suppress("email_expired_while_unavailable");
            }
        }
        else if (item.NotificationType == NotificationType.UpcomingReminder && item.EpisodeReleaseId is { } relId)
        {
            var scheduledAt = await db.EpisodeReleases.AsNoTracking()
                .Where(r => r.Id == relId)
                .Select(r => (DateTimeOffset?)r.ScheduledAtUtc)
                .FirstOrDefaultAsync(ct);
            if (scheduledAt is { } at && at <= now)
            {
                return PreSendDecision.Suppress("release_passed");
            }
        }

        // 3. User existence, email address, and verification state.
        var user = await db.UserInfos.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == item.UserId, ct);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonUnfollowed);
        }

        if (emailConfig.RequireVerifiedEmail && !user.EmailConfirmed)
        {
            return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonEmailUnverified);
        }

        // 4. Preferences, unsubscribe, and delivery suppression.
        var prefs = await db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == item.UserId, ct);
        if (prefs is { Enabled: false })
        {
            return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonNotificationsDisabled);
        }

        if (prefs?.EmailUnsubscribedAt is not null)
        {
            return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonEmailUnsubscribed);
        }

        if (prefs?.EmailDeliverySuppressedAt is not null)
        {
            return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonEmailSuppressed);
        }

        // Re-check release-event preferences immediately before sending; UpcomingReminder stays rule-gated.
        if (item.NotificationType is NotificationType.Aired or NotificationType.ReleaseChanged)
        {
            if (prefs is null || !prefs.PreferredChannels.Contains(NotificationChannel.Email))
            {
                return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonEmailDisabled);
            }

            if (item.NotificationType == NotificationType.Aired && !prefs.AiredNotificationsEnabled)
            {
                return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonNotificationsDisabled);
            }

            if (item.NotificationType == NotificationType.ReleaseChanged && !prefs.ReleaseChangeNotificationsEnabled)
            {
                return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonNotificationsDisabled);
            }
        }

        // 5. Show-level eligibility (matches generic OutboxDispatcher).
        if (item.ShowId is { } showId)
        {
            var userShow = await db.UserShows.AsNoTracking()
                .Where(us => us.UserId == item.UserId && us.ShowId == showId)
                .Select(us => new { us.TrackingStatus, us.NotificationsMuted })
                .FirstOrDefaultAsync(ct);
            if (userShow is null)
            {
                return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonUnfollowed);
            }

            if (ShowNotificationPolicy.GetSuppressionReason(userShow.TrackingStatus, userShow.NotificationsMuted) is { } showSuppression)
            {
                return PreSendDecision.Suppress(showSuppression);
            }

            if (item.NotificationType is NotificationType.UpcomingReminder or NotificationType.Aired &&
                item.EpisodeReleaseId is { } releaseId)
            {
                var watched = await db.EpisodeReleases.AsNoTracking()
                    .Where(r => r.Id == releaseId)
                    .AnyAsync(r => db.UserEpisodeProgress.Any(p => p.UserId == item.UserId && p.IsWatched && p.EpisodeId == r.EpisodeId), ct);
                if (watched)
                {
                    return PreSendDecision.Suppress(ShowNotificationPolicy.ReasonAlreadyWatched);
                }
            }
        }

        var payload = EmailPreSendFailureClassifier.ValidateAndDeserializePayload(item.Payload, item.NotificationType);
        var locale = string.Equals(payload.Locale, "tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
        return PreSendDecision.Send(user.Email, user.DisplayName, locale, payload);
    }

    private async Task HandlePreSendSkipAsync(
        ClaimedEmailOutboxItem item,
        PreSendDecision preCheck,
        DateTimeOffset expectedLeaseExpiry,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var isRelational = db.Database.IsRelational();

        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        if (isRelational && !await db.AcquireUserRowLockAsync(item.UserId, exclusive: false, ct))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        if (isRelational)
        {
            await db.LockOutboxIdsByIdsAsync([item.Id], ct);
        }

        var tracked = await db.NotificationOutbox.FirstOrDefaultAsync(o => o.Id == item.Id, ct);
        if (tracked is null || !IsLeaseOwned(tracked, item, expectedLeaseExpiry))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        ScheduledNotification? sn = null;
        if (tracked.ScheduledNotificationId is { } snId)
        {
            if (isRelational)
            {
                await db.LockScheduledNotificationIdsByIdsAsync([snId], ct);
            }

            sn = await db.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == snId, ct);
        }

        if (preCheck.ExistingHistoryStatus is { } existingStatus)
        {
            EmailTerminalConvergence.ApplyConvergedState(
                tracked,
                sn,
                new TerminalHistoryConvergenceResult(false, existingStatus, preCheck.ExistingHistoryError),
                now);
        }
        else
        {
            var reason = preCheck.SkipReason ?? "suppressed";
            tracked.Status = OutboxStatus.Processed;
            tracked.ProcessedAt = now;
            tracked.LastError = NotificationOutboxMessage.SafeTruncate($"Suppressed ({reason})", 2000);

            if (sn is not null && sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
            {
                if (reason is ShowNotificationPolicy.ReasonAlreadyWatched or "release_passed" or "email_expired_while_unavailable")
                {
                    sn.Skip(reason, now);
                }
                else
                {
                    sn.Cancel(reason, now);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        metrics.RecordOutboxMessageOutcome("email", preCheck.ExistingHistoryStatus is not null ? "converged" : "suppressed");
    }

    private async Task<SmtpCircuitBreakerSnapshot?> RecordBreakerOutcomeAsync(
        SmtpSendResult result,
        SmtpClosedAdmission? closedAdmission,
        SmtpProbeLease? probeLease)
    {
        if (result.FailureKind == SmtpFailureKind.ConfigurationUnavailable)
        {
            if (probeLease is not null)
            {
                await SafeReleaseProbeAsync(probeLease);
            }

            return null;
        }

        if (probeLease is not null)
        {
            if (result.ProvesInfraHealth)
            {
                return (await circuitBreaker.RecordProbeSuccessAsync(probeLease, CancellationToken.None)).Snapshot;
            }

            if (result.IsOperationalFailure || result.IsTransientFailure)
            {
                return (await circuitBreaker.RecordProbeFailureAsync(
                    probeLease,
                    result.SafeErrorCode ?? "smtp_probe_failed",
                    result.IsOperationalFailure,
                    CancellationToken.None)).Snapshot;
            }

            await SafeReleaseProbeAsync(probeLease);
            return null;
        }

        if (closedAdmission is null)
        {
            return null;
        }

        if (result.Accepted)
        {
            return (await circuitBreaker.RecordClosedSuccessAsync(closedAdmission, CancellationToken.None)).Snapshot;
        }

        if (result.IsOperationalFailure)
        {
            return (await circuitBreaker.RecordClosedOperationalFailureAsync(
                closedAdmission,
                result.SafeErrorCode ?? "smtp_operational_failure",
                CancellationToken.None)).Snapshot;
        }

        if (result.IsTransientFailure)
        {
            return (await circuitBreaker.RecordClosedTransientFailureAsync(
                closedAdmission,
                result.SafeErrorCode ?? "smtp_transient_failure",
                CancellationToken.None)).Snapshot;
        }

        return null;
    }

    private async Task FinalizeTransportResultAsync(
        ClaimedEmailOutboxItem item,
        DateTimeOffset expectedLeaseExpiry,
        SmtpSendResult result,
        SmtpCircuitBreakerSnapshot? breakerAfter,
        CancellationToken ct)
    {
        // Configuration became unavailable mid-flight or operational failure: defer without burning RetryCount.
        if (result.FailureKind == SmtpFailureKind.ConfigurationUnavailable || result.IsOperationalFailure)
        {
            var deferUntil = breakerAfter?.CooldownUntil is { } cd && cd > clock.GetUtcNow()
                ? cd
                : clock.GetUtcNow().Add(emailConfig.ConfigFailureCooldown);
            await outboxStore.DeferClaimedEmailAsync(
                item.Id,
                expectedLeaseExpiry,
                deferUntil,
                result.SafeErrorCode ?? (result.FailureKind == SmtpFailureKind.ConfigurationUnavailable ? "smtp_not_configured" : "smtp_operational_failure"),
                CancellationToken.None);
            metrics.RecordOutboxMessageOutcome("email", "deferred");
            return;
        }

        // Transient failures: attempts 1..6 schedule retry; attempt #7 (RetryCount == 6 -> 7) terminates cleanly.
        if (result.IsTransientFailure)
        {
            var nextRetry = item.RetryCount + 1;
            if (nextRetry <= NotificationOutboxMessage.MaxRetries)
            {
                await ScheduleTransientRetryAsync(item, expectedLeaseExpiry, result.SafeErrorCode ?? "smtp_transient_failure", CancellationToken.None);
                metrics.RecordOutboxMessageOutcome("email", "retry_scheduled");
                return;
            }

            await FinalizeTerminalAsync(
                item,
                expectedLeaseExpiry,
                DeliveryStatus.Failed,
                result.SafeErrorCode ?? "smtp_transient_exhausted",
                updateRecipientHealth: false,
                isAcceptance: false,
                CancellationToken.None);
            metrics.RecordOutboxMessageOutcome("email", "dead_lettered");
            return;
        }

        // Terminal SMTP outcomes (Accepted, RecipientPermanentFailure, MessageOrAmbiguous5xx).
        if (result.Accepted)
        {
            await FinalizeTerminalAsync(
                item,
                expectedLeaseExpiry,
                DeliveryStatus.Delivered,
                safeError: null,
                updateRecipientHealth: true,
                isAcceptance: true,
                CancellationToken.None);
            metrics.RecordOutboxDeliveryOutcome("email", "delivered");
            metrics.RecordOutboxMessageOutcome("email", "processed");
            return;
        }

        if (result.FailureKind == SmtpFailureKind.RecipientPermanentFailure)
        {
            await FinalizeTerminalAsync(
                item,
                expectedLeaseExpiry,
                DeliveryStatus.Failed,
                result.SafeErrorCode ?? "smtp_recipient_permanent",
                updateRecipientHealth: true,
                isAcceptance: false,
                CancellationToken.None);
            metrics.RecordOutboxDeliveryOutcome("email", "failed");
            metrics.RecordOutboxMessageOutcome("email", "dead_lettered");
            return;
        }

        // MessageOrAmbiguous5xx: terminal failure WITHOUT touching EmailFailureCount or suppression.
        await FinalizeTerminalAsync(
            item,
            expectedLeaseExpiry,
            DeliveryStatus.Failed,
            result.SafeErrorCode ?? "smtp_ambiguous_5xx",
            updateRecipientHealth: false,
            isAcceptance: false,
            CancellationToken.None);
        metrics.RecordOutboxDeliveryOutcome("email", "failed");
        metrics.RecordOutboxMessageOutcome("email", "dead_lettered");
    }

    private async Task RecordPreSendFailureSafelyAsync(
        ClaimedEmailOutboxItem item,
        DateTimeOffset expectedLeaseExpiry,
        Exception ex,
        EmailPreSendStage stage)
    {
        var classification = EmailPreSendFailureClassifier.Classify(ex, stage);
        logger.LogError(
            "Pre-SMTP failure dispatching email outbox message (outboxId={OutboxId}, kind={FailureKind}, code={ErrorCode}, exceptionType={ExceptionType}); recording retry/failure.",
            item.Id,
            classification.Kind,
            classification.ErrorCode,
            ex.GetType().Name);

        try
        {
            var nextRetry = item.RetryCount + 1;
            var safeError = NotificationOutboxMessage.SafeTruncate(classification.ErrorCode, 2000);
            if (nextRetry <= NotificationOutboxMessage.MaxRetries)
            {
                await ScheduleTransientRetryAsync(item, expectedLeaseExpiry, safeError, CancellationToken.None);
                metrics.RecordOutboxMessageOutcome("email", "retry_scheduled");
                return;
            }

            await FinalizeTerminalAsync(
                item,
                expectedLeaseExpiry,
                DeliveryStatus.Failed,
                safeError,
                updateRecipientHealth: false,
                isAcceptance: false,
                CancellationToken.None);
            metrics.RecordOutboxMessageOutcome("email", "dead_lettered");
        }
        catch (Exception persistEx)
        {
            logger.LogWarning(
                "Failed to record pre-send failure for email outbox message (outboxId={OutboxId}, code={ErrorCode}, persistErrorType={PersistErrorType}).",
                item.Id,
                classification.ErrorCode,
                persistEx.GetType().Name);
        }
    }

    private async Task ScheduleTransientRetryAsync(
        ClaimedEmailOutboxItem item,
        DateTimeOffset expectedLeaseExpiry,
        string safeError,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var isRelational = db.Database.IsRelational();

        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        if (isRelational && !await db.AcquireUserRowLockAsync(item.UserId, exclusive: false, ct))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        if (isRelational)
        {
            await db.LockOutboxIdsByIdsAsync([item.Id], ct);
        }

        var tracked = await db.NotificationOutbox.FirstOrDefaultAsync(o => o.Id == item.Id, ct);
        if (tracked is null || !IsLeaseOwned(tracked, item, expectedLeaseExpiry))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        tracked.ScheduleRetry(safeError, now);
        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>
    /// Atomic convergence following the global lock hierarchy:
    /// Tier 1 (users FOR SHARE) -> Tier 3a (notification_outbox) -> Tier 3b (notification_history savepoint)
    /// -> Tier 3c (notification_preferences, only if 3b inserted) -> Tier 3d (scheduled_notifications).
    /// </summary>
    private async Task FinalizeTerminalAsync(
        ClaimedEmailOutboxItem item,
        DateTimeOffset expectedLeaseExpiry,
        DeliveryStatus desiredStatus,
        string? safeError,
        bool updateRecipientHealth,
        bool isAcceptance,
        CancellationToken ct)
    {
        OnFinalizeTerminalEntered?.Invoke(item.Id);

        var now = clock.GetUtcNow();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var isRelational = db.Database.IsRelational();

        await using var tx = isRelational ? await db.Database.BeginTransactionAsync(ct) : null;
        if (isRelational && !await db.AcquireUserRowLockAsync(item.UserId, exclusive: false, ct))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        if (isRelational)
        {
            await db.LockOutboxIdsByIdsAsync([item.Id], ct);
        }

        var tracked = await db.NotificationOutbox.FirstOrDefaultAsync(o => o.Id == item.Id, ct);
        if (tracked is null || !IsLeaseOwned(tracked, item, expectedLeaseExpiry))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            return;
        }

        if (AfterOutboxLockedInFinalizeAsync is { } afterOutboxHook)
        {
            await afterOutboxHook(item.Id);
        }

        // Tier 3b: keep tracked outbox/prefs/sn completely Unchanged until EnsureTerminalHistoryAsync commits its savepoint.
        var convergence = await EmailTerminalConvergence.EnsureTerminalHistoryAsync(db, tracked, desiredStatus, safeError, now, ct);

        // Tier 3c: serialize recipient-health updates under an atomic ensure-and-FOR-UPDATE row lock
        // so concurrent finalizations for the same user cannot lose increments, regress watermarks, or collide on insert.
        if (convergence.Inserted && updateRecipientHealth)
        {
            if (BeforeLockPreferencesAsync is { } beforePrefsHook)
            {
                await beforePrefsHook(item.Id);
            }

            NotificationPreferences prefs;
            var lockedPrefsId = await db.EnsureAndLockNotificationPreferencesAsync(item.UserId, ct);
            if (lockedPrefsId is { } prefsId)
            {
                prefs = await db.NotificationPreferences.SingleAsync(p => p.Id == prefsId, ct);
            }
            else
            {
                prefs = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == item.UserId, ct)
                    ?? db.NotificationPreferences.Add(new NotificationPreferences { UserId = item.UserId }).Entity;
            }

            if (isAcceptance && convergence.AuthoritativeStatus == DeliveryStatus.Delivered)
            {
                prefs.RecordEmailAccepted(tracked.CreatedAt, now);
            }
            else if (!isAcceptance && convergence.AuthoritativeStatus == DeliveryStatus.Failed)
            {
                prefs.RecordRecipientPermanentBounce(tracked.CreatedAt, emailConfig.MaxConsecutivePermanentFailures, now);
            }
        }

        // Tier 3d: lock and converge linked scheduled notification.
        ScheduledNotification? sn = null;
        if (tracked.ScheduledNotificationId is { } snId)
        {
            if (isRelational)
            {
                await db.LockScheduledNotificationIdsByIdsAsync([snId], ct);
            }

            sn = await db.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == snId, ct);
        }

        EmailTerminalConvergence.ApplyConvergedState(tracked, sn, convergence, now);
        if (BeforeFinalizeTerminalSaveAsync is { } beforeSaveHook)
        {
            await beforeSaveHook(item.Id);
        }

        await db.SaveChangesAsync(ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    private static bool IsLeaseOwned(NotificationOutboxMessage tracked, ClaimedEmailOutboxItem claimed, DateTimeOffset expectedLeaseExpiry) =>
        tracked.Status == OutboxStatus.Processing &&
        tracked.RetryCount == claimed.RetryCount &&
        tracked.NextAttemptAt <= expectedLeaseExpiry;

    private async Task SafeReleaseClaimsAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry)
    {
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            using var releaseCts = new CancellationTokenSource(ProbeReleaseTimeout);
            await outboxStore.ReleaseClaimedEmailAsync(ids, maxExpectedLeaseExpiry, releaseCts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release {Count} email outbox claims.", ids.Count);
        }
    }

    private async Task SafeReleaseProbeAsync(SmtpProbeLease lease)
    {
        try
        {
            using var releaseCts = new CancellationTokenSource(ProbeReleaseTimeout);
            await circuitBreaker.ReleaseHalfOpenProbeAsync(lease, releaseCts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release half-open email SMTP probe lease.");
        }
    }
}
