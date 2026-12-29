using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EpisodeAlert.Infrastructure.Persistence.Configurations;

public sealed class UserPreferencesConfiguration : IEntityTypeConfiguration<UserPreferences>
{
    public void Configure(EntityTypeBuilder<UserPreferences> b)
    {
        b.ToTable("user_preferences");
        b.HasKey(x => x.UserId);
        b.Property(x => x.Language).HasMaxLength(8).IsRequired();
        b.Property(x => x.TimeZone).HasMaxLength(64).IsRequired();
        b.Property(x => x.DefaultCountryCode).HasMaxLength(2).IsFixedLength().IsRequired();
        b.HasOne<ApplicationUser>().WithOne().HasForeignKey<UserPreferences>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserRegionConfiguration : IEntityTypeConfiguration<UserRegion>
{
    public void Configure(EntityTypeBuilder<UserRegion> b)
    {
        b.ToTable("user_regions");
        b.Property(x => x.CountryCode).HasMaxLength(2).IsFixedLength().IsRequired();
        b.HasIndex(x => new { x.UserId, x.CountryCode }).IsUnique();
        b.HasIndex(x => x.UserId).IsUnique().HasFilter("is_primary").HasDatabaseName("ix_user_regions_user_id_primary");
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserShowConfiguration : IEntityTypeConfiguration<UserShow>
{
    public void Configure(EntityTypeBuilder<UserShow> b)
    {
        b.ToTable("user_shows");
        b.Property(x => x.NotificationsMuted).HasDefaultValue(false);
        b.HasIndex(x => new { x.UserId, x.ShowId }).IsUnique();
        b.HasIndex(x => x.ShowId);
        b.HasOne(x => x.Show).WithMany().HasForeignKey(x => x.ShowId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserEpisodeProgressConfiguration : IEntityTypeConfiguration<UserEpisodeProgress>
{
    public void Configure(EntityTypeBuilder<UserEpisodeProgress> b)
    {
        b.ToTable("user_episode_progress");
        b.HasIndex(x => new { x.UserId, x.EpisodeId }).IsUnique();
        b.HasIndex(x => new { x.UserId, x.WatchedAt })
            .HasDatabaseName("ix_user_episode_progress_user_watched_at")
            .IsDescending(false, true)
            .HasFilter("is_watched");
        b.HasOne(x => x.Episode).WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> b)
    {
        b.ToTable("refresh_tokens");
        b.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
        b.Property(x => x.SecurityStamp).HasMaxLength(128);
        b.Property(x => x.CreatedByIp).HasMaxLength(64);
        b.Property(x => x.UserAgent).HasMaxLength(512);
        b.Property(x => x.RevokedAt).IsConcurrencyToken();
        b.HasIndex(x => x.TokenHash).IsUnique();
        b.HasIndex(x => x.UserId);
        b.HasIndex(x => x.FamilyId);
        b.HasIndex(x => x.ExpiresAt);
        b.HasIndex(x => new { x.UserId, x.FamilyId, x.ExpiresAt })
            .HasDatabaseName("ix_refresh_tokens_active_user_family_expires")
            .HasFilter("revoked_at IS NULL");
        b.HasIndex(x => x.RevokedAt)
            .HasDatabaseName("ix_refresh_tokens_revoked_at")
            .HasFilter("revoked_at IS NOT NULL");
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserCalendarFeedConfiguration : IEntityTypeConfiguration<UserCalendarFeed>
{
    public void Configure(EntityTypeBuilder<UserCalendarFeed> b)
    {
        b.ToTable("user_calendar_feeds");
        b.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
        b.HasIndex(x => x.UserId).IsUnique();
        b.HasIndex(x => x.TokenHash).IsUnique();
        b.HasOne<ApplicationUser>().WithOne().HasForeignKey<UserCalendarFeed>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class UserStreamingServiceConfiguration : IEntityTypeConfiguration<UserStreamingService>
{
    public void Configure(EntityTypeBuilder<UserStreamingService> b)
    {
        b.ToTable("user_streaming_services", t =>
        {
            t.HasCheckConstraint("ck_user_streaming_services_platform_key", "char_length(btrim(platform_key)) > 0");
            t.HasCheckConstraint("ck_user_streaming_services_display_name", "char_length(btrim(display_name)) > 0");
        });
        b.Property(x => x.PlatformKey).HasMaxLength(64).IsRequired();
        b.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
        b.Property(x => x.LogoPath).HasMaxLength(1000);
        b.HasIndex(x => new { x.UserId, x.PlatformKey }).IsUnique();
        b.HasIndex(x => x.StreamingPlatformId)
            .HasDatabaseName("ix_user_streaming_services_streaming_platform_id")
            .HasFilter("streaming_platform_id IS NOT NULL");
        b.HasOne(x => x.StreamingPlatform).WithMany().HasForeignKey(x => x.StreamingPlatformId).OnDelete(DeleteBehavior.SetNull);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class AppSecretConfiguration : IEntityTypeConfiguration<AppSecret>
{
    public void Configure(EntityTypeBuilder<AppSecret> b)
    {
        b.ToTable("app_secrets");
        b.HasKey(x => x.Key);
        b.Property(x => x.Key).HasMaxLength(64);
        b.Property(x => x.Value).HasMaxLength(4000).IsRequired();
    }
}

public sealed class NotificationPreferencesConfiguration : IEntityTypeConfiguration<NotificationPreferences>
{
    public void Configure(EntityTypeBuilder<NotificationPreferences> b)
    {
        b.ToTable("notification_preferences", t =>
            t.HasCheckConstraint("ck_notification_preferences_email_failure_count", "email_failure_count >= 0"));
        b.HasIndex(x => x.UserId).IsUnique();
        b.PrimitiveCollection(x => x.PreferredChannels).HasColumnType("text[]")
            .ElementType().HasConversion(typeof(SnakeCaseEnumConverter<NotificationChannel>));
        b.Property(x => x.EmailFailureCount).HasDefaultValue(0);
        b.Property(x => x.EmailDeliverySuppressionReason).HasMaxLength(64);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ReminderRuleConfiguration : IEntityTypeConfiguration<ReminderRule>
{
    public void Configure(EntityTypeBuilder<ReminderRule> b)
    {
        b.ToTable("reminder_rules", t => t.HasCheckConstraint("ck_reminder_rules_offset",
            $"offset_minutes BETWEEN {ReminderRule.MinOffsetMinutes} AND {ReminderRule.MaxOffsetMinutes}"));
        b.HasIndex(x => new { x.UserId, x.OffsetMinutes, x.NotificationChannel }).IsUnique();
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NotificationDeviceConfiguration : IEntityTypeConfiguration<NotificationDevice>
{
    public void Configure(EntityTypeBuilder<NotificationDevice> b)
    {
        b.ToTable("notification_devices");
        b.Property(x => x.PushEndpoint).HasMaxLength(2048).IsRequired();
        b.Property(x => x.PublicKey).HasMaxLength(512);
        b.Property(x => x.AuthKey).HasMaxLength(256);
        b.Property(x => x.UserAgent).HasMaxLength(512);
        b.HasIndex(x => x.PushEndpoint).IsUnique();
        b.HasIndex(x => new { x.UserId, x.IsActive });
        b.HasIndex(x => new { x.LastUsedAt, x.CreatedAt })
            .HasDatabaseName("ix_notification_devices_inactive_activity")
            .HasFilter("NOT is_active");
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ScheduledNotificationConfiguration : IEntityTypeConfiguration<ScheduledNotification>
{
    public void Configure(EntityTypeBuilder<ScheduledNotification> b)
    {
        b.ToTable("scheduled_notifications");
        b.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
        b.Property(x => x.CancelReason).HasMaxLength(64);
        b.Property(x => x.AttemptCount).HasDefaultValue(0);
        b.Property(x => x.LastError).HasMaxLength(2000);
        b.HasIndex(x => x.IdempotencyKey).IsUnique();
        b.HasIndex(x => new { x.Status, x.DueAtUtc });
        b.HasIndex(x => new { x.UserId, x.Status });
        b.HasIndex(x => x.ReminderRuleId);
        b.HasIndex(x => x.DueAtUtc)
            .HasDatabaseName("ix_scheduled_notifications_claimable_due_at")
            .HasFilter("status IN ('pending', 'enqueued')");
        b.HasIndex(x => new { x.UserId, x.DueAtUtc })
            .HasDatabaseName("ix_scheduled_notifications_pending_user_due")
            .HasFilter("status = 'pending'");
        b.HasIndex(x => x.UpdatedAt)
            .HasDatabaseName("ix_scheduled_notifications_terminal_updated_at")
            .HasFilter("status NOT IN ('pending', 'enqueued')");
        b.HasOne(x => x.EpisodeRelease).WithMany().HasForeignKey(x => x.EpisodeReleaseId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<ReminderRule>().WithMany().HasForeignKey(x => x.ReminderRuleId).OnDelete(DeleteBehavior.SetNull);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NotificationOutboxConfiguration : IEntityTypeConfiguration<NotificationOutboxMessage>
{
    public void Configure(EntityTypeBuilder<NotificationOutboxMessage> b)
    {
        b.ToTable("notification_outbox");
        b.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
        b.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
        b.Property(x => x.LastError).HasMaxLength(2000);
        b.HasIndex(x => x.IdempotencyKey).IsUnique();
        b.HasIndex(x => x.ScheduledNotificationId);
        b.HasIndex(x => x.UserId);
        b.HasIndex(x => new { x.Status, x.NextAttemptAt });
        b.HasIndex(x => x.NextAttemptAt)
            .HasDatabaseName("ix_notification_outbox_active_next_attempt")
            .HasFilter("status IN ('pending', 'processing')");
        b.HasIndex(x => new { x.UserId, x.ShowId })
            .HasDatabaseName("ix_notification_outbox_pending_user_show")
            .HasFilter("status = 'pending'");
        b.HasIndex(x => x.CreatedAt)
            .HasDatabaseName("ix_notification_outbox_terminal_created_at")
            .HasFilter("status IN ('processed', 'failed')");
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NotificationHistoryConfiguration : IEntityTypeConfiguration<NotificationHistoryEntry>
{
    public void Configure(EntityTypeBuilder<NotificationHistoryEntry> b)
    {
        b.ToTable("notification_history");
        b.Property(x => x.Title).HasMaxLength(500).IsRequired();
        b.Property(x => x.Body).HasMaxLength(2000).IsRequired();
        b.Property(x => x.Url).HasMaxLength(1000);
        b.Property(x => x.Error).HasMaxLength(2000);
        b.HasIndex(x => new { x.OutboxId, x.Channel, x.DeviceId }).IsUnique().AreNullsDistinct(false);
        b.HasIndex(x => new { x.UserId, x.SentAt }).IsDescending(false, true);
        b.HasIndex(x => new { x.UserId, x.SentAt }, "ix_notification_history_unread_in_app")
            .HasDatabaseName("ix_notification_history_unread_in_app")
            .IsDescending(false, true)
            .HasFilter("channel = 'in_app' AND read_at IS NULL");
        b.HasIndex(x => x.SentAt)
            .HasDatabaseName("ix_notification_history_sent_at");
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ReleaseEventConfiguration : IEntityTypeConfiguration<ReleaseEvent>
{
    public void Configure(EntityTypeBuilder<ReleaseEvent> b)
    {
        b.ToTable("release_events");
        b.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
        b.Property(x => x.AttemptCount).HasDefaultValue(0);
        b.Property(x => x.LastError).HasMaxLength(2000);
        b.HasIndex(x => x.IdempotencyKey).IsUnique();
        b.HasIndex(x => x.EpisodeReleaseId);
        b.HasIndex(x => x.NextAttemptAt)
            .HasDatabaseName("ix_release_events_active_next_attempt")
            .HasFilter("status IN ('pending', 'processing')");
        b.HasIndex(x => x.CreatedAt)
            .HasDatabaseName("ix_release_events_terminal_created_at")
            .HasFilter("status IN ('processed', 'failed')");
        b.HasOne(x => x.EpisodeRelease).WithMany().HasForeignKey(x => x.EpisodeReleaseId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SmtpCircuitBreakerStateConfiguration : IEntityTypeConfiguration<SmtpCircuitBreakerState>
{
    public void Configure(EntityTypeBuilder<SmtpCircuitBreakerState> b)
    {
        b.ToTable("smtp_circuit_breaker_states", t =>
        {
            t.HasCheckConstraint("ck_smtp_circuit_breaker_states_state", "state IN ('closed', 'open', 'half_open')");
            t.HasCheckConstraint("ck_smtp_circuit_breaker_states_consecutive_failures", "consecutive_failures >= 0");
            t.HasCheckConstraint("ck_smtp_circuit_breaker_states_reset_epoch", "reset_epoch >= 0");
            t.HasCheckConstraint("ck_smtp_circuit_breaker_states_state_generation", "state_generation >= 0");
            t.HasCheckConstraint("ck_smtp_circuit_breaker_states_version", "version >= 0");
        });
        b.HasKey(x => x.Name);
        b.Property(x => x.Name).HasMaxLength(64).IsRequired();
        b.Property(x => x.State).HasMaxLength(16).IsRequired();
        b.Property(x => x.ConsecutiveFailures).HasDefaultValue(0);
        b.Property(x => x.LastFailureCategory).HasMaxLength(64);
        b.Property(x => x.HalfOpenProbeOwner).HasMaxLength(128);
        b.Property(x => x.ResetEpoch).HasDefaultValue(0L);
        b.Property(x => x.StateGeneration).HasDefaultValue(0L);
        b.Property(x => x.Version).HasDefaultValue(0L);
    }
}
