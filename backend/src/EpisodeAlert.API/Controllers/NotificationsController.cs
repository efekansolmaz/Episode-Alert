using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/notifications")]
public sealed class NotificationsController(
    NotificationSettingsService notifications,
    EmailNotificationApiService emailNotifications) : ControllerBase
{
    [HttpGet("preferences")]
    public Task<NotificationPreferencesDto> GetPreferences(CancellationToken ct) => notifications.GetPreferencesAsync(ct);

    [HttpPut("preferences")]
    public Task<NotificationPreferencesDto> UpdatePreferences(NotificationPreferencesDto request, CancellationToken ct) =>
        notifications.UpdatePreferencesAsync(request, ct);

    [HttpGet("rules")]
    public Task<IReadOnlyList<ReminderRuleDto>> GetRules(CancellationToken ct) => notifications.GetRulesAsync(ct);

    [HttpPost("rules")]
    public async Task<ActionResult<ReminderRuleDto>> CreateRule(ReminderRuleRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await notifications.CreateRuleAsync(request, ct));

    [HttpPut("rules/{id:guid}")]
    public Task<ReminderRuleDto> UpdateRule(Guid id, ReminderRuleRequest request, CancellationToken ct) =>
        notifications.UpdateRuleAsync(id, request, ct);

    [HttpDelete("rules/{id:guid}")]
    public async Task<IActionResult> DeleteRule(Guid id, CancellationToken ct)
    {
        await notifications.DeleteRuleAsync(id, ct);
        return NoContent();
    }

    [HttpGet("devices")]
    public Task<IReadOnlyList<DeviceDto>> GetDevices(CancellationToken ct) => notifications.GetDevicesAsync(ct);

    [HttpPost("devices")]
    [EnableRateLimiting("notifications_devices")]
    public async Task<ActionResult<DeviceDto>> RegisterDevice(RegisterDeviceRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await notifications.RegisterDeviceAsync(request, ct));

    [HttpDelete("devices/{id:guid}")]
    public async Task<IActionResult> DeleteDevice(Guid id, CancellationToken ct)
    {
        await notifications.DeleteDeviceAsync(id, ct);
        return NoContent();
    }

    [HttpGet("push/config")]
    public Task<PushConfigDto> GetPushConfig(CancellationToken ct) => notifications.GetPushConfigAsync(ct);

    [HttpGet("email/config")]
    public Task<EmailConfigDto> GetEmailConfig(CancellationToken ct) => emailNotifications.GetConfigAsync(ct);

    [HttpPost("email/test")]
    [EnableRateLimiting("notifications_email_test")]
    public async Task<IActionResult> SendTestEmail(CancellationToken ct)
    {
        await emailNotifications.SendTestEmailAsync(ct);
        return Accepted();
    }

    [HttpPost("email/verification/send")]
    [EnableRateLimiting("email_verification_send")]
    public async Task<ActionResult<EmailVerificationSendResponseDto>> SendVerificationEmail(CancellationToken ct)
    {
        var result = await emailNotifications.SendVerificationEmailAsync(ct);
        return result.Status == "already_verified"
            ? Ok(result)
            : StatusCode(StatusCodes.Status202Accepted, result);
    }

    [HttpPost("email/unsubscribe")]
    [AllowAnonymous]
    [NoStoreCache]
    [EnableRateLimiting("email_unsubscribe")]
    public Task<EmailUnsubscribeResultDto> UnsubscribeEmail(UnsubscribeEmailRequest request, CancellationToken ct) =>
        emailNotifications.UnsubscribeByTokenAsync(request.Token, ct);

    [HttpPost("email/unsubscribe/one-click")]
    [AllowAnonymous]
    [NoStoreCache]
    [DisableFormValueModelBinding]
    [EnableRateLimiting("email_unsubscribe")]
    public async Task<ActionResult<EmailUnsubscribeResultDto>> UnsubscribeEmailOneClick(CancellationToken ct)
    {
        if (Request.Query.Count != 1)
        {
            throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
        }

        // Inspect the actual query key with ordinal comparison; IQueryCollection uses OrdinalIgnoreCase.
        var queryEntry = Request.Query.First();
        if (!string.Equals(queryEntry.Key, "token", StringComparison.Ordinal) ||
            queryEntry.Value.Count != 1)
        {
            throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
        }

        var token = queryEntry.Value[0];
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048)
        {
            throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
        }

        if (!Request.HasFormContentType ||
            !string.Equals(Request.ContentType?.Split(';', 2)[0].Trim(), "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            throw new BadRequestException("RFC 8058 one-click unsubscribe requires application/x-www-form-urlencoded.", "invalid_one_click_request");
        }

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or InvalidOperationException)
        {
            throw new BadRequestException("RFC 8058 one-click unsubscribe requires a valid application/x-www-form-urlencoded body.", "invalid_one_click_request");
        }

        if (form.Count != 1)
        {
            throw new BadRequestException("RFC 8058 one-click unsubscribe requires List-Unsubscribe=One-Click.", "invalid_one_click_request");
        }

        // Inspect the actual form field name with ordinal comparison; IFormCollection uses OrdinalIgnoreCase.
        var formEntry = form.First();
        if (!string.Equals(formEntry.Key, "List-Unsubscribe", StringComparison.Ordinal) ||
            formEntry.Value.Count != 1 ||
            !string.Equals(formEntry.Value[0], "One-Click", StringComparison.Ordinal))
        {
            throw new BadRequestException("RFC 8058 one-click unsubscribe requires List-Unsubscribe=One-Click.", "invalid_one_click_request");
        }

        return Ok(await emailNotifications.UnsubscribeByTokenAsync(token, ct));
    }

    [HttpPost("email/resubscribe")]
    [EnableRateLimiting("notifications_email_consent")]
    public Task<EmailConfigDto> ResubscribeEmail(CancellationToken ct) => emailNotifications.ResubscribeAsync(ct);

    [HttpPost("email/suppression/clear")]
    [EnableRateLimiting("notifications_email_consent")]
    public Task<EmailConfigDto> ClearEmailDeliverySuppression(CancellationToken ct) =>
        emailNotifications.ClearDeliverySuppressionAsync(ct);

    [HttpPost("test")]
    [EnableRateLimiting("notifications_test")]
    public async Task<IActionResult> SendTest(CancellationToken ct)
    {
        await notifications.SendTestAsync(ct);
        return Accepted();
    }

    [HttpGet("upcoming")]
    public Task<PagedResult<ScheduledNotificationDto>> GetUpcoming([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        notifications.GetUpcomingAsync(new PageRequest(page, pageSize), ct);

    [HttpGet("history")]
    public Task<PagedResult<NotificationHistoryDto>> GetHistory(
        [FromQuery] NotificationType? type,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] bool unreadOnly = false,
        [FromQuery] NotificationChannel? channel = null,
        CancellationToken ct = default) =>
        notifications.GetHistoryAsync(type, new PageRequest(page, pageSize), unreadOnly, channel, ct);

    [HttpGet("unread-count")]
    public Task<CountDto> GetUnreadCount(CancellationToken ct) => notifications.GetUnreadCountAsync(ct);

    [HttpPost("history/{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct)
    {
        await notifications.MarkReadAsync(id, ct);
        return NoContent();
    }

    [HttpPost("history/read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct)
    {
        await notifications.MarkAllReadAsync(ct);
        return NoContent();
    }

    /// <summary>
    /// Prevents MVC model binding from eagerly reading raw RFC 8058 form bodies so the action handles
    /// malformed/oversized form data directly and returns a consistent <c>invalid_one_click_request</c> error.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
    {
        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
            context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
            context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
        }

        public void OnResourceExecuted(ResourceExecutedContext context)
        {
        }
    }
}
