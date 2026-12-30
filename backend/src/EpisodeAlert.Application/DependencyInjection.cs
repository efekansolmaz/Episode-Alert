using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly, includeInternalTypes: true);
        services.AddSingleton<EpisodeAlertMetrics>();
        services.AddScoped<UserContextLoader>();
        services.AddScoped<UserProfileService>();
        services.AddScoped<UserStreamingServicesService>();
        services.AddScoped<UserStreamingPlatformMatcher>();
        services.AddScoped<UserStatisticsService>();
        services.AddScoped<UserExportService>();
        services.AddScoped<UserImportService>();
        services.AddScoped<ProviderRegistry>();
        services.AddSingleton<TmdbSeasonSyncCoordinator>();
        services.AddSingleton<TmdbSeasonSyncService>();
        services.AddSingleton<AvailabilitySyncQueue>();
        services.AddSingleton<IAvailabilitySyncQueue>(sp => sp.GetRequiredService<AvailabilitySyncQueue>());
        services.AddScoped<ShowCatalogService>();
        services.AddScoped<ShowSyncService>();
        services.AddScoped<ShowQueries>();
        services.AddScoped<ShowRecommendationsService>();
        services.AddScoped<PersonalizedRecommendationsService>();
        services.AddScoped<WatchlistService>();
        services.AddScoped<ProgressService>();
        services.AddScoped<ReleaseQueries>();
        services.AddScoped<CalendarService>();
        services.AddScoped<CalendarFeedService>();
        services.AddScoped<PlatformService>();
        services.AddScoped<NotificationSettingsService>();
        services.AddScoped<ReminderScheduler>();
        services.AddScoped<ReleaseEventNotifier>();
        services.AddScoped<DueNotificationProcessor>();
        services.AddScoped<OutboxDispatcher>();
        services.AddSingleton<NotificationEmailTemplateRenderer>();
        services.AddScoped<EmailOutboxDispatcher>();
        services.AddScoped<EmailNotificationApiService>();
        services.AddScoped<AvailabilitySyncService>();
        services.AddScoped<ScheduleSyncService>();
        services.AddScoped<FollowedShowsSyncService>();
        services.AddScoped<ReleaseVerificationService>();
        services.AddScoped<CleanupService>();
        return services;
    }
}
