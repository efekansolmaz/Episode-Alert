using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EpisodeAlert.API.Controllers;

[ApiController]
[Authorize]
[Route("api/notifications")]
public sealed class NotificationsController(NotificationSettingsService notifications) : ControllerBase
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
        CancellationToken ct = default) =>
        notifications.GetHistoryAsync(type, new PageRequest(page, pageSize), unreadOnly, ct);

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
}
