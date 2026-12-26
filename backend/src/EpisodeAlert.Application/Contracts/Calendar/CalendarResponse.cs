namespace EpisodeAlert.Application.Contracts;

public sealed record CalendarResponse(string Country, string TimeZone, DateOnly From, DateOnly To, IReadOnlyList<CalendarItemDto> Items);
